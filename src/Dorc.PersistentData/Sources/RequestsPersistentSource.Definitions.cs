using System.Text.Json;
using System.Xml.Linq;
using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Microsoft.EntityFrameworkCore;

namespace Dorc.PersistentData.Sources;

public partial class RequestsPersistentSource
{
    public void EnsureRequestBackendNotRetired(int requestId)
    {
        using var context = _contextFactory.GetContext();
        if (context.DeploymentRequests.Any(r => r.Id == requestId && r.TerraformBackendRetiredByChangeId != null))
            throw new TerraformBackendRetiredException();
    }

    public void SavePowerShellEvidence(PowerShellEvidence evidence)
    {
        using var context = _contextFactory.GetContext();
        var snapshot = context.DeploymentRequestDefinitions.Single(d =>
            d.DeploymentRequestId == evidence.RequestId && d.DefinitionRevision == evidence.DefinitionRevision);
        if (!context.DeploymentResults.Any(r => r.Id == evidence.ResultId &&
            r.DeploymentRequest.Id == evidence.RequestId && r.Component.Id == snapshot.ComponentId))
            throw new InvalidOperationException("Execution evidence does not belong to the expected result and definition.");
        var existing = context.PowerShellExecutionReceipts.SingleOrDefault(r =>
            r.DeploymentResultId == evidence.ResultId && r.ScriptOrdinal == evidence.ScriptOrdinal);
        if (existing != null)
        {
            if (existing.DeploymentRequestId != evidence.RequestId || existing.DefinitionRevision != evidence.DefinitionRevision ||
                existing.TextSha256 != (evidence.TextSha256 ?? "") || existing.Phase != evidence.Phase)
                throw new InvalidOperationException("Durable execution evidence cannot be replaced.");
            return;
        }
        context.PowerShellExecutionReceipts.Add(new PowerShellExecutionReceipt
        {
            DeploymentResultId = evidence.ResultId, ScriptOrdinal = evidence.ScriptOrdinal,
            DeploymentRequestId = evidence.RequestId, ProjectId = snapshot.ProjectId, ComponentId = snapshot.ComponentId,
            DefinitionRevision = evidence.DefinitionRevision, TextSha256 = evidence.TextSha256 ?? "",
            RequestedRuntime = evidence.RequestedRuntime ?? "", RuntimeVersion = evidence.RuntimeVersion ?? "",
            SourcePath = evidence.SourcePath, BuildIdentity = evidence.BuildIdentity,
            Phase = evidence.Phase, PreparedAt = evidence.PreparedAt,
            ObservedAt = DateTimeOffset.UtcNow,
            InvocationObservedAt = evidence.InvocationObservedAt, CompletedAt = evidence.CompletedAt
        });
        context.SaveChanges();
    }
    private const int ComponentQueryBatchSize = 500;
    private const int MaxUnboundedHistoricalDefinitionRows = 1000;

    internal static List<DeploymentRequestDefinition> CaptureDefinitions(IDeploymentContext context, DeploymentRequest request)
    {
        EnsureEphemeralEnvironmentAcceptsSubmission(context, request);
        var isDestroy = IsDestroyRequestXml(request.RequestDetails);
        var xml = XElement.Parse(request.RequestDetails ?? "<root/>");
        var explicitDestroyIds = ParseExplicitDestroyComponentIds(xml, isDestroy);
        var selected = (request.Components ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var priorByComponentId = isDestroy
            ? LoadPriorTerraformDefinitions(context, request, selected, explicitDestroyIds)
            : new Dictionary<int, DeploymentRequestDefinition>();

        var project = context.Projects.FromSqlRaw("SELECT * FROM [deploy].[Project] WITH (UPDLOCK,HOLDLOCK)")
            .SingleOrDefault(p => p.Name == request.Project)
            ?? throw new InvalidOperationException("The request project no longer exists.");
        var current = DeploymentDefinitions.Read(context, project.Id);
        var graph = DeploymentDefinitions.Flatten(current.Components)
            .Where(c => !isDestroy || c.ComponentType == ComponentType.Terraform || c.ComponentType == ComponentType.PowerShell)
            .ToList();
        if (selected.Count == 0 || selected.Any(name =>
                !graph.Any(c => c.ComponentName.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
                !priorByComponentId.Values.Any(d => d.ComponentName.Equals(name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Every selected component must belong to the request project.");

        DeploymentDefinitions.ValidateNonSecret(current.Project.TerraformGitRepoUrl);
        DeploymentDefinitions.ValidateNonSecret(current.Project.ArtefactsUrl);
        var skipped = xml.Descendants("ComponentsToSkip").Descendants()
            .Select(x => x.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<DeploymentRequestDefinition>();
        foreach (var component in graph.Where(c =>
            selected.Contains(c.ComponentName) &&
            (explicitDestroyIds.Count == 0 || explicitDestroyIds.Contains(c.ComponentId!.Value))))
        {
            result.Add(BuildCurrentComponentDefinition(
                context, request, project.Id, current.Project, component, skipped, isDestroy, result.Count));
        }

        var historicalDefinitions = priorByComponentId.Values
            .Where(d => (explicitDestroyIds.Count > 0
                ? explicitDestroyIds.Contains(d.ComponentId)
                : selected.Contains(d.ComponentName)) &&
                result.All(r => r.ComponentId != d.ComponentId));
        foreach (var priorDef in historicalDefinitions)
        {
            result.Add(BuildHistoricalComponentDefinition(priorDef, request, skipped, result.Count));
        }

        return result;
    }

    private static HashSet<int> ParseExplicitDestroyComponentIds(XElement xml, bool isDestroy)
    {
        if (!isDestroy)
            return new HashSet<int>();

        return xml.Descendants("PropertyPair")
            .Where(p => string.Equals(
                (string?)p.Element("Name"),
                TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName,
                StringComparison.OrdinalIgnoreCase))
            .SelectMany(p => p.Element("Value")!.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet();
    }

    internal static Dictionary<int, DeploymentRequestDefinition> LoadPriorTerraformDefinitions(
        IDeploymentContext context,
        DeploymentRequest request,
        HashSet<string> selected,
        HashSet<int> explicitDestroyIds)
    {
        var baseQuery = from d in context.DeploymentRequestDefinitions.AsNoTracking()
                        join r in context.DeploymentRequests.AsNoTracking() on d.DeploymentRequestId equals r.Id
                        where r.Environment == request.Environment
                              && r.Project == request.Project
                              && !d.IsSkipped
                              && d.DefinitionJson != null
                              && d.DefinitionJson != ""
                              && (r.Status == null
                                  || r.Status != "Cancelled"
                                  || context.TerraformDeploymentReceipts.Any(rec =>
                                      rec.DeploymentRequestId == d.DeploymentRequestId
                                      && rec.ComponentId == d.ComponentId
                                      && rec.Operation != "Destroy")
                                  || context.DeploymentResults.Any(res =>
                                      res.DeploymentRequest.Id == d.DeploymentRequestId
                                      && res.Component.Id == d.ComponentId))
                        select new PriorDefinitionCandidate(d.ComponentId, d.ComponentName, d.DeploymentRequestId, r.RequestDetails);

        var hasExplicitFilter = explicitDestroyIds.Count > 0 || selected.Count > 0;
        var rawCandidates = hasExplicitFilter
            ? LoadExplicitPriorCandidates(baseQuery, explicitDestroyIds, selected)
            : baseQuery
                .OrderByDescending(x => x.DeploymentRequestId)
                .Take(MaxUnboundedHistoricalDefinitionRows + 1)
                .ToList();

        if (context is DbContext && context.Database != null && context.Database.IsSqlServer())
        {
            var archivedCandidates = context.Database.SqlQuery<ArchivedPriorDefinitionRow>(
                $"""
                SELECT d.[ComponentId],
                       d.[ComponentName],
                       d.[DeploymentRequestId],
                       CAST(r.[RequestDetails] AS NVARCHAR(MAX)) AS [RequestDetails]
                FROM [deploy].[DeploymentRequestDefinition] d
                INNER JOIN [archive].[DeploymentRequest] r ON r.[Id] = d.[DeploymentRequestId]
                WHERE r.[Environment] = {request.Environment}
                  AND r.[Project] = {request.Project}
                  AND d.[IsSkipped] = 0
                  AND d.[DefinitionJson] IS NOT NULL
                  AND d.[DefinitionJson] <> ''
                  AND (r.[Status] IS NULL
                       OR r.[Status] <> 'Cancelled'
                       OR EXISTS (SELECT 1 FROM [deploy].[TerraformDeploymentReceipt] rec
                                  WHERE rec.[DeploymentRequestId] = d.[DeploymentRequestId]
                                    AND rec.[ComponentId] = d.[ComponentId]
                                    AND rec.[Operation] <> 'Destroy')
                       OR EXISTS (SELECT 1 FROM [deploy].[DeploymentResult] res
                                  WHERE res.[DeploymentRequestId] = d.[DeploymentRequestId]
                                    AND res.[ComponentId] = d.[ComponentId]))
                """)
                .ToList()
                .Select(a => new PriorDefinitionCandidate(a.ComponentId, a.ComponentName, a.DeploymentRequestId, a.RequestDetails));

            if (hasExplicitFilter)
            {
                archivedCandidates = archivedCandidates.Where(c =>
                    (explicitDestroyIds.Count > 0 && explicitDestroyIds.Contains(c.ComponentId)) ||
                    (selected.Count > 0 && selected.Contains(c.ComponentName)));
            }

            rawCandidates = rawCandidates
                .Concat(archivedCandidates)
                .OrderByDescending(x => x.DeploymentRequestId)
                .ToList();
            if (!hasExplicitFilter && rawCandidates.Count > MaxUnboundedHistoricalDefinitionRows + 1)
            {
                rawCandidates = rawCandidates.Take(MaxUnboundedHistoricalDefinitionRows + 1).ToList();
            }
        }

        var destroyByRequestId = new Dictionary<int, bool>();
        bool IsDestroyCandidate(PriorDefinitionCandidate candidate)
        {
            if (!destroyByRequestId.TryGetValue(candidate.DeploymentRequestId, out var isDestroy))
            {
                isDestroy = TerraformRequestXmlInspector.IsDestroyRequestXml(candidate.RequestDetails ?? string.Empty);
                destroyByRequestId[candidate.DeploymentRequestId] = isDestroy;
            }

            return isDestroy;
        }

        var latestPerComponent = rawCandidates
            .Where(x => !IsDestroyCandidate(x))
            .GroupBy(x => x.ComponentId)
            .Select(g => new { ComponentId = g.Key, LatestRequestId = g.Max(x => x.DeploymentRequestId) })
            .OrderByDescending(x => x.LatestRequestId)
            .ToList();

        if (!hasExplicitFilter && latestPerComponent.Count > MaxUnboundedHistoricalDefinitionRows)
        {
            latestPerComponent = latestPerComponent.Take(MaxUnboundedHistoricalDefinitionRows).ToList();
        }

        if (latestPerComponent.Count == 0)
        {
            return new Dictionary<int, DeploymentRequestDefinition>();
        }

        var result = new Dictionary<int, DeploymentRequestDefinition>();
        foreach (var chunk in latestPerComponent.Chunk(ComponentQueryBatchSize))
        {
            var chunkRequestIds = chunk.Select(x => x.LatestRequestId).Distinct().ToList();
            var chunkComponentIds = chunk.Select(x => x.ComponentId).ToList();
            var chunkLookup = chunk.ToDictionary(x => x.ComponentId, x => x.LatestRequestId);

            var chunkRows = (
                from d in context.DeploymentRequestDefinitions.AsNoTracking()
                where chunkRequestIds.Contains(d.DeploymentRequestId)
                      && chunkComponentIds.Contains(d.ComponentId)
                      && !d.IsSkipped
                select d)
                .ToList();

            foreach (var definition in chunkRows)
            {
                if (!chunkLookup.TryGetValue(definition.ComponentId, out var expectedRequestId)
                    || definition.DeploymentRequestId != expectedRequestId)
                {
                    continue;
                }

                var component = JsonSerializer.Deserialize<ComponentApiModel>(definition.DefinitionJson);
                if (component?.ComponentType == ComponentType.Terraform || component?.ComponentType == ComponentType.PowerShell)
                {
                    result[definition.ComponentId] = definition;
                }
            }
        }

        return result;
    }

    private sealed record PriorDefinitionCandidate(int ComponentId, string ComponentName, int DeploymentRequestId, string? RequestDetails);

    private sealed class ArchivedPriorDefinitionRow
    {
        public int ComponentId { get; set; }
        public string ComponentName { get; set; } = string.Empty;
        public int DeploymentRequestId { get; set; }
        public string? RequestDetails { get; set; }
    }

    private static List<PriorDefinitionCandidate> LoadExplicitPriorCandidates(
        IQueryable<PriorDefinitionCandidate> baseQuery,
        HashSet<int> explicitDestroyIds,
        HashSet<string> selected)
    {
        var collected = new List<PriorDefinitionCandidate>();
        var seen = new HashSet<(int ComponentId, int DeploymentRequestId)>();

        void AddRange(IEnumerable<PriorDefinitionCandidate> rows)
        {
            foreach (var row in rows)
            {
                if (seen.Add((row.ComponentId, row.DeploymentRequestId)))
                {
                    collected.Add(row);
                }
            }
        }

        if (explicitDestroyIds.Count > 0)
        {
            foreach (var idBatch in explicitDestroyIds.Chunk(ComponentQueryBatchSize))
            {
                var ids = idBatch.ToList();
                AddRange(baseQuery.Where(x => ids.Contains(x.ComponentId)).ToList());
            }
        }

        if (selected.Count > 0)
        {
            foreach (var nameBatch in selected.Chunk(ComponentQueryBatchSize))
            {
                var names = nameBatch.ToList();
                AddRange(baseQuery.Where(x => names.Contains(x.ComponentName)).ToList());
            }
        }

        return collected;
    }

    private static DeploymentRequestDefinition BuildCurrentComponentDefinition(
        IDeploymentContext context,
        DeploymentRequest request,
        int projectId,
        ProjectApiModel currentProject,
        ComponentApiModel component,
        HashSet<string> skipped,
        bool isDestroy,
        int ordinal)
    {
        DeploymentDefinitions.ValidateNonSecret(component.ScriptPath);
        DeploymentDefinitions.ValidateKnownSensitiveArguments(context, component.ScriptPath);
        component.Children = new List<ComponentApiModel>();
        var revision = DeploymentDefinitions.Observe(context, currentProject, component);
        var script = context.Components.Where(c => c.Id == component.ComponentId).Select(c => c.Script).SingleOrDefault();
        var isSkipped = skipped.Contains(component.ComponentName);
        var submittedProject = BuildSubmittedProject(context, request, projectId, currentProject, component, isSkipped, isDestroy);

        return new DeploymentRequestDefinition
        {
            Ordinal = ordinal,
            ProjectId = projectId,
            ComponentId = component.ComponentId!.Value,
            ComponentName = component.ComponentName,
            DefinitionRevisionId = revision.Id,
            DefinitionRevision = revision.Revision,
            DefinitionJson = JsonSerializer.Serialize(component),
            ProjectJson = JsonSerializer.Serialize(submittedProject),
            IsSkipped = isSkipped,
            ScriptJson = script == null ? null : JsonSerializer.Serialize(new ScriptApiModel
            {
                Id = script.Id,
                Name = script.Name,
                Path = script.Path,
                IsPathJSON = script.IsPathJSON,
                NonProdOnly = script.NonProdOnly,
                PowerShellVersionNumber = script.PowerShellVersionNumber,
                IsEnabled = component.IsEnabled,
                Revision = revision.Revision
            }),
            SubmittedAt = request.RequestedTime ?? DateTimeOffset.UtcNow,
            SubmittedBy = request.UserName ?? ""
        };
    }

    private static ProjectApiModel BuildSubmittedProject(
        IDeploymentContext context,
        DeploymentRequest request,
        int projectId,
        ProjectApiModel currentProject,
        ComponentApiModel component,
        bool isSkipped,
        bool isDestroy)
    {
        var submittedProject = JsonSerializer.Deserialize<ProjectApiModel>(JsonSerializer.Serialize(currentProject))!;
        if (component.ComponentType != ComponentType.Terraform ||
            component.TerraformSourceType != TerraformSourceType.Catalog)
        {
            return submittedProject;
        }

        if (isSkipped)
        {
            submittedProject.TerraformStateBackends = [];
            return submittedProject;
        }

        var environmentId = context.Environments.Where(e => e.Name == request.Environment &&
            (isDestroy || e.Projects.Any(p => p.Id == projectId))).Select(e => (int?)e.Id).SingleOrDefault()
            ?? throw new InvalidOperationException("The Catalog request environment must be mapped to its project.");
        var backend = TerraformStateBackends.Require(currentProject.TerraformStateBackends, environmentId);
        // Only the effective backend travels with this request. It must not be
        // reselected from live mappings or overridden by request properties.
        submittedProject.TerraformStateBackends =
        [
            new TerraformStateBackendApiModel
            {
                EnvironmentId = environmentId,
                StorageAccount = backend.StorageAccount,
                ContainerName = backend.ContainerName,
                SubscriptionId = backend.SubscriptionId,
                ResourceGroup = backend.ResourceGroup
            }
        ];
        return submittedProject;
    }

    private static DeploymentRequestDefinition BuildHistoricalComponentDefinition(
        DeploymentRequestDefinition priorDef,
        DeploymentRequest request,
        HashSet<string> skipped,
        int ordinal)
    {
        return new DeploymentRequestDefinition
        {
            Ordinal = ordinal,
            ProjectId = priorDef.ProjectId,
            ComponentId = priorDef.ComponentId,
            ComponentName = priorDef.ComponentName,
            DefinitionRevisionId = priorDef.DefinitionRevisionId,
            DefinitionRevision = priorDef.DefinitionRevision,
            DefinitionJson = priorDef.DefinitionJson,
            ProjectJson = priorDef.ProjectJson,
            IsSkipped = skipped.Contains(priorDef.ComponentName),
            ScriptJson = priorDef.ScriptJson,
            SubmittedAt = request.RequestedTime ?? DateTimeOffset.UtcNow,
            SubmittedBy = request.UserName ?? ""
        };
    }

    internal static List<CatalogRequestInputs> CaptureDestroyCatalogInputs(
        IDeploymentContext context,
        DeploymentRequest request,
        List<DeploymentRequestDefinition> definitions)
    {
        var environmentId = context.Environments.Where(environment => environment.Name == request.Environment)
            .Select(environment => (int?)environment.Id).SingleOrDefault();
        var targetComponentIds = definitions.Select(d => d.ComponentId).ToHashSet();
        var pinnedReceiptsByComponent = SelectPinnedReceiptsByComponent(context, request, environmentId, targetComponentIds);

        var snapshots = new List<CatalogRequestInputs>();
        foreach (var definition in definitions)
        {
            pinnedReceiptsByComponent.TryGetValue(definition.ComponentId, out var pinnedReceipt);
            var snapshot = BuildDestroyCatalogSnapshot(context, definition, environmentId, pinnedReceipt);
            if (snapshot is not null)
            {
                snapshots.Add(snapshot);
            }
        }
        return snapshots;
    }

    private static Dictionary<int, TerraformDeploymentReceipt> SelectPinnedReceiptsByComponent(
        IDeploymentContext context,
        DeploymentRequest request,
        int? environmentId,
        HashSet<int> targetComponentIds)
    {
        var candidateReceipts = context.TerraformDeploymentReceipts
            .Where(r => r.EnvironmentName == request.Environment &&
                        targetComponentIds.Contains(r.ComponentId) &&
                        (environmentId == null || r.EnvironmentId == null || r.EnvironmentId == environmentId) &&
                        (request.Project == null || request.Project == "" || r.ProjectName == null || r.ProjectName == "" || r.ProjectName == request.Project) &&
                        r.Operation != "Destroy")
            .ToList();
        var candidateResultIds = candidateReceipts.Select(r => r.DeploymentResultId).ToHashSet();
        var outcomesByResultId = candidateResultIds.Count > 0
            ? context.TerraformDeploymentOutcomes
                .Where(o => candidateResultIds.Contains(o.DeploymentResultId))
                .Select(o => new { o.DeploymentResultId, o.ApplyOutcome })
                .ToDictionary(o => o.DeploymentResultId, o => o.ApplyOutcome)
            : new Dictionary<int, string>();

        var pinnedReceiptsByComponent = new Dictionary<int, TerraformDeploymentReceipt>();
        foreach (var group in candidateReceipts.GroupBy(r => r.ComponentId))
        {
            var selected = TerraformApplyReceiptSelection.SelectStateMutatingReceipt(
                group.Select(r => (r, outcomesByResultId.GetValueOrDefault(r.DeploymentResultId))));
            if (selected is not null)
            {
                pinnedReceiptsByComponent[group.Key] = selected;
            }
        }
        return pinnedReceiptsByComponent;
    }

    private static CatalogRequestInputs? BuildDestroyCatalogSnapshot(
        IDeploymentContext context,
        DeploymentRequestDefinition definition,
        int? environmentId,
        TerraformDeploymentReceipt? pinnedReceipt)
    {
        var component = JsonSerializer.Deserialize<ComponentApiModel>(definition.DefinitionJson)!;
        var priorSnapshot = pinnedReceipt is not null
            ? context.CatalogRequestInputs.SingleOrDefault(row =>
                row.DeploymentRequestId == pinnedReceipt.DeploymentRequestId &&
                row.ComponentId == definition.ComponentId)
            : null;
        var configuration = environmentId.HasValue
            ? context.CatalogEnvironmentInputs.SingleOrDefault(row =>
                row.ComponentId == definition.ComponentId && row.EnvironmentId == environmentId)
            : null;
        if (component.TerraformSourceType != TerraformSourceType.Catalog &&
            priorSnapshot is null &&
            configuration is null)
            return null;

        var inputsJson = priorSnapshot?.InputsJson ?? configuration?.InputsJson ?? "{}";
        var values = JsonSerializer.Deserialize<Dictionary<string, object?>>(inputsJson)
            ?? new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(pinnedReceipt?.EffectiveInputsJson))
        {
            MergeEffectiveReceiptInputs(context, values, pinnedReceipt.EffectiveInputsJson);
        }
        RejectSecureCatalogInputs(context, values.Keys);

        return new CatalogRequestInputs
        {
            ComponentId = definition.ComponentId,
            TemplateName = priorSnapshot?.TemplateName ?? component.TerraformTemplateName ?? component.ComponentName,
            TemplateVersion = priorSnapshot?.TemplateVersion
                ?? (!string.IsNullOrWhiteSpace(configuration?.TemplateVersion)
                    ? configuration.TemplateVersion
                    : component.TerraformTemplateVersion!),
            ConfigurationRevision = priorSnapshot?.ConfigurationRevision ?? configuration?.Revision ?? 0,
            InputsJson = JsonSerializer.Serialize(values)
        };
    }

    private static void MergeEffectiveReceiptInputs(
        IDeploymentContext context,
        Dictionary<string, object?> values,
        string effectiveInputsJson)
    {
        var secureNames = context.Properties.Where(property => property.Secure).Select(property => property.Name)
            .Concat(context.ConfigValues.Where(value => value.Secure).Select(value => value.Key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var effectiveInputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(effectiveInputsJson);
        if (effectiveInputs is null)
            return;

        foreach (var kvp in effectiveInputs)
        {
            if (IsSensitiveOrReservedInputKey(kvp.Key, secureNames))
                continue;

            if (kvp.Value.ValueKind == JsonValueKind.String)
            {
                values[kvp.Key] = kvp.Value.GetString() ?? string.Empty;
            }
            else if (kvp.Value.ValueKind == JsonValueKind.Array)
            {
                values[kvp.Key] = kvp.Value.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String
                        ? e.GetString() ?? string.Empty
                        : e.GetRawText())
                    .ToArray();
            }
        }
    }

    private static bool IsSensitiveOrReservedInputKey(string key, HashSet<string> secureNames)
    {
        return string.IsNullOrWhiteSpace(key) ||
               TerraformDestroyOperationConstants.IsReservedLifecycleProperty(key) ||
               secureNames.Contains(key) ||
               key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               key.EndsWith("_key", StringComparison.OrdinalIgnoreCase);
    }

    public IList<DeploymentRequestDefinition> GetRequestDefinitions(int requestId)
    {
        using var context = _contextFactory.GetContext();
        var snapshots = context.DeploymentRequestDefinitions.AsNoTracking()
            .Where(x => x.DeploymentRequestId == requestId).OrderBy(x => x.Ordinal).ToList();
        if (snapshots.Count == 0)
            throw new InvalidOperationException("This legacy request has no pinned definitions. Explicitly resubmit it as a new request; live-definition fallback is disabled.");
        if (snapshots.Where((x, index) => x.Ordinal != index || string.IsNullOrEmpty(x.DefinitionRevision)).Any())
            throw new InvalidOperationException("The submitted definition graph is incomplete.");
        return snapshots;
    }

    public IList<ComponentApiModel> GetSubmittedComponents(int requestId)
    {
        EnsureRequestBackendNotRetired(requestId);
        return GetRequestDefinitions(requestId).Where(x => !x.IsSkipped).Select(row =>
        {
            var component = JsonSerializer.Deserialize<ComponentApiModel>(row.DefinitionJson)
                ?? throw new InvalidOperationException("The submitted definition is invalid.");
            if (component.ComponentId != row.ComponentId || component.ComponentName != row.ComponentName)
                throw new InvalidOperationException("The submitted definition identity does not match.");
            return component;
        }).ToList();
    }

    public ScriptApiModel GetSubmittedScript(int requestId, int componentId)
    {
        var row = GetRequestDefinitions(requestId).Single(x => x.ComponentId == componentId);
        if (row.ScriptJson == null) throw new InvalidOperationException("This submitted component has no executable PowerShell definition.");
        var script = JsonSerializer.Deserialize<ScriptApiModel>(row.ScriptJson)!;
        if (script.Revision != row.DefinitionRevision) throw new InvalidOperationException("The submitted script revision is invalid.");
        return script;
    }

    public ProjectApiModel GetSubmittedProject(int requestId, int componentId)
    {
        EnsureRequestBackendNotRetired(requestId);
        return JsonSerializer.Deserialize<ProjectApiModel>(GetRequestDefinitions(requestId)
            .Single(x => x.ComponentId == componentId).ProjectJson)!;
    }
}
