using System.Data;
using System.Xml.Linq;
using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Model;
using Microsoft.EntityFrameworkCore;

namespace Dorc.PersistentData.Sources;

public partial class RequestsPersistentSource
{
    public TerraformDeploymentOutcome? GetTerraformDeploymentOutcome(int deploymentResultId)
    {
        using var context = _contextFactory.GetContext();
        return context.TerraformDeploymentOutcomes.AsNoTracking().SingleOrDefault(row => row.DeploymentResultId == deploymentResultId);
    }

    public void SaveTerraformDeploymentOutcome(TerraformDeploymentOutcome outcome)
    {
        using var context = _contextFactory.GetContext();
        var current = context.TerraformDeploymentOutcomes.SingleOrDefault(row => row.DeploymentResultId == outcome.DeploymentResultId);
        if (current == null) context.TerraformDeploymentOutcomes.Add(outcome);
        else
        {
            if (current.Revision != outcome.Revision) throw new InvalidOperationException("Terraform outcome changed.");
            if (current.ApplyOutcome == "Succeeded" && outcome.ApplyOutcome != "Succeeded")
                throw new InvalidOperationException("A successful apply outcome cannot be replaced.");
            current.ApplyOutcome = outcome.ApplyOutcome;
            current.InventoryOutcome = outcome.InventoryOutcome;
            current.ArchiveOutcome = outcome.ArchiveOutcome;
            current.RegisteredCount = outcome.RegisteredCount;
            current.FailedCount = outcome.FailedCount;
            current.AppliedAt = outcome.AppliedAt;
            current.InventoryArtifactSha256 = outcome.InventoryArtifactSha256;
            current.InventoryWarningsJson = outcome.InventoryWarningsJson;
            current.Revision++;
            outcome.Revision = current.Revision;
        }
        context.SaveChanges();
    }

    public TerraformDeploymentOutcome RecoverTerraformPostApply(int deploymentResultId, long expectedRevision,
        Action<TerraformDeploymentOutcome> recover, bool touchesInventory = true)
    {
        using var strategyContext = _contextFactory.GetContext();
        return strategyContext.Database.CreateExecutionStrategy().Execute(() =>
        {
            using var context = _contextFactory.GetContext();
            // A database-held lock, not an expiring claim: a crashed worker releases it.
            // Recovery operations are idempotent and never execute Terraform apply.
            using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
            var outcome = context.TerraformDeploymentOutcomes
                .FromSqlRaw("SELECT * FROM [deploy].[TerraformDeploymentOutcome] WITH (UPDLOCK,HOLDLOCK)")
                .Single(row => row.DeploymentResultId == deploymentResultId);
            if (outcome.Revision != expectedRevision || outcome.ApplyOutcome != "Succeeded")
                throw new InvalidOperationException("Reload the receipt. Recovery requires an unchanged successful apply outcome.");
            var receipt = context.TerraformDeploymentReceipts.Single(row => row.DeploymentResultId == deploymentResultId);
            if (touchesInventory && (from other in context.TerraformDeploymentOutcomes
                 join planned in context.TerraformDeploymentReceipts on other.DeploymentResultId equals planned.DeploymentResultId
                 where planned.ComponentId == receipt.ComponentId && planned.EnvironmentName == receipt.EnvironmentName &&
                       other.ApplyOutcome == "Succeeded" && other.AppliedAt > outcome.AppliedAt
                 select other.DeploymentResultId).Any())
                throw new InvalidOperationException("A newer apply supersedes this inventory. Recover the latest successful apply or review historical metadata manually.");
            recover(outcome);
            outcome.Revision++;
            context.SaveChanges();
            transaction.Commit();
            return outcome;
        });
    }

    public void RecordTerraformInventory(int componentId, int environmentId, int resultId, DateTimeOffset appliedAt,
        IReadOnlyList<TerraformInventoryObservation> observed, bool complete)
    {
        using var strategyContext = _contextFactory.GetContext();
        strategyContext.Database.CreateExecutionStrategy().Execute(() =>
        {
            using var context = _contextFactory.GetContext();
            using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
            var rows = context.TerraformInventoryProvenance
                .FromSqlRaw("SELECT * FROM [deploy].[TerraformInventoryProvenance] WITH (UPDLOCK,HOLDLOCK)")
                .Where(row => row.ComponentId == componentId && row.EnvironmentId == environmentId).ToList();
            var environmentName = context.Environments.Where(row => row.Id == environmentId).Select(row => row.Name).SingleOrDefault();
            if ((from other in context.TerraformDeploymentOutcomes
                 join planned in context.TerraformDeploymentReceipts on other.DeploymentResultId equals planned.DeploymentResultId
                 where planned.ComponentId == componentId && planned.EnvironmentName == environmentName &&
                       other.ApplyOutcome == "Succeeded" && other.AppliedAt > appliedAt
                 select other.DeploymentResultId).Any()) return;
            // Retrying an old registration must never stale a newer successful inventory.
            if (rows.Any(row => row.LastSeenAt > appliedAt)) return;
            foreach (var observation in observed)
            {
                var row = rows.SingleOrDefault(item => item.CloudResourceId == observation.CloudResourceId);
                if (row == null)
                {
                    row = new TerraformInventoryProvenance
                    {
                        ComponentId = componentId, EnvironmentId = environmentId,
                        CloudResourceId = observation.CloudResourceId, FirstSeenResultId = resultId
                    };
                    rows.Add(row);
                    context.TerraformInventoryProvenance.Add(row);
                }
                row.DatabaseId = observation.DatabaseId;
                row.ResourceIdentifier = observation.ResourceIdentifier;
                row.LastSeenResultId = resultId;
                row.LastSeenAt = appliedAt;
                row.ReconciliationState = "Observed";
                row.Revision++;
            }
            if (complete)
            {
                var seen = observed.Select(row => row.CloudResourceId).ToHashSet();
                foreach (var row in rows.Where(row => !seen.Contains(row.CloudResourceId)))
                {
                    row.ReconciliationState = "MissingFromLatestState";
                    row.Revision++;
                }
            }
            context.SaveChanges();
            transaction.Commit();
        });
    }

    public IReadOnlyList<TerraformInventoryProvenanceApiModel> GetTerraformInventory(int componentId, int environmentId)
    {
        using var context = _contextFactory.GetContext();
        return context.TerraformInventoryProvenance.Where(row => row.ComponentId == componentId && row.EnvironmentId == environmentId)
            .Select(row => new TerraformInventoryProvenanceApiModel
            {
                ComponentId = row.ComponentId, EnvironmentId = row.EnvironmentId, CloudResourceId = row.CloudResourceId,
                DatabaseId = row.DatabaseId, FirstSeenResultId = row.FirstSeenResultId, LastSeenResultId = row.LastSeenResultId,
                LastSeenAt = row.LastSeenAt, ResourceIdentifier = row.ResourceIdentifier,
                ReconciliationState = row.ReconciliationState, Revision = row.Revision
            }).ToList();
    }

    public IReadOnlyList<TerraformInventoryProvenanceApiModel> GetTerraformInventoryForEnvironment(int environmentId, int? deploymentResultId = null)
    {
        using var context = _contextFactory.GetContext();
        var query = context.TerraformInventoryProvenance.AsNoTracking()
            .Where(row => row.EnvironmentId == environmentId);
        if (deploymentResultId.HasValue)
        {
            query = FilterInventoryByDeploymentResult(context, query, deploymentResultId.Value);
        }
        return query.Select(row => new TerraformInventoryProvenanceApiModel
        {
            ComponentId = row.ComponentId,
            EnvironmentId = row.EnvironmentId,
            CloudResourceId = row.CloudResourceId,
            DatabaseId = row.DatabaseId,
            FirstSeenResultId = row.FirstSeenResultId,
            LastSeenResultId = row.LastSeenResultId,
            LastSeenAt = row.LastSeenAt,
            ResourceIdentifier = row.ResourceIdentifier,
            ReconciliationState = row.ReconciliationState,
            Revision = row.Revision
        }).ToList();
    }

    public void DeleteTerraformInventoryProvenance(int environmentId, int? deploymentResultId = null)
    {
        using var context = _contextFactory.GetContext();
        var query = context.TerraformInventoryProvenance
            .Where(row => row.EnvironmentId == environmentId);
        if (deploymentResultId.HasValue)
        {
            query = FilterInventoryByDeploymentResult(context, query, deploymentResultId.Value);
        }
        var rows = query.ToList();
        if (rows.Count > 0)
        {
            context.TerraformInventoryProvenance.RemoveRange(rows);
            context.SaveChanges();
        }
    }

    public IReadOnlyList<TerraformInventoryProvenanceApiModel> GetTerraformInventoryProvenanceForComponent(
        int environmentId,
        int componentId,
        string? projectName = null)
    {
        if (environmentId <= 0 || componentId <= 0)
        {
            return Array.Empty<TerraformInventoryProvenanceApiModel>();
        }

        using var context = _contextFactory.GetContext();
        var query = FilterInventoryByComponentAndProject(
            context,
            context.TerraformInventoryProvenance.AsNoTracking().Where(row => row.EnvironmentId == environmentId),
            componentId,
            projectName);
        return query.Select(row => new TerraformInventoryProvenanceApiModel
        {
            ComponentId = row.ComponentId,
            EnvironmentId = row.EnvironmentId,
            CloudResourceId = row.CloudResourceId,
            DatabaseId = row.DatabaseId,
            FirstSeenResultId = row.FirstSeenResultId,
            LastSeenResultId = row.LastSeenResultId,
            LastSeenAt = row.LastSeenAt,
            ResourceIdentifier = row.ResourceIdentifier,
            ReconciliationState = row.ReconciliationState,
            Revision = row.Revision
        }).ToList();
    }

    public void DeleteTerraformInventoryProvenanceForComponent(
        int environmentId,
        int componentId,
        string? projectName = null)
    {
        if (environmentId <= 0 || componentId <= 0)
        {
            return;
        }

        using var context = _contextFactory.GetContext();
        var rows = FilterInventoryByComponentAndProject(
                context,
                context.TerraformInventoryProvenance.Where(row => row.EnvironmentId == environmentId),
                componentId,
                projectName)
            .ToList();
        if (rows.Count > 0)
        {
            context.TerraformInventoryProvenance.RemoveRange(rows);
            context.SaveChanges();
        }
    }

    private static (IQueryable<int> TargetProjectResultIds, IQueryable<int> OtherProjectResultIds) BuildComponentProjectResultIdQueries(
        IDeploymentContext context,
        int componentId,
        string normalizedProject)
    {
        var targetProjectResultIds = context.DeploymentResults
            .Where(r => r.Component.Id == componentId &&
                        r.DeploymentRequest != null &&
                        r.DeploymentRequest.Project == normalizedProject)
            .Select(r => r.Id)
            .Union(context.TerraformDeploymentReceipts
                .Where(rec => rec.ComponentId == componentId &&
                              rec.ProjectName == normalizedProject)
                .Select(rec => rec.DeploymentResultId));

        var otherProjectResultIds = context.DeploymentResults
            .Where(r => r.Component.Id == componentId &&
                        r.DeploymentRequest != null &&
                        r.DeploymentRequest.Project != null &&
                        r.DeploymentRequest.Project != "" &&
                        r.DeploymentRequest.Project != normalizedProject)
            .Select(r => r.Id)
            .Union(context.TerraformDeploymentReceipts
                .Where(rec => rec.ComponentId == componentId &&
                              rec.ProjectName != "" &&
                              rec.ProjectName != normalizedProject)
                .Select(rec => rec.DeploymentResultId));

        return (targetProjectResultIds, otherProjectResultIds);
    }

    private static IQueryable<TerraformInventoryProvenance> FilterInventoryByComponentAndProject(
        IDeploymentContext context,
        IQueryable<TerraformInventoryProvenance> query,
        int componentId,
        string? projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            return Enumerable.Empty<TerraformInventoryProvenance>().AsQueryable();
        }

        var (targetProjectResultIds, otherProjectResultIds) =
            BuildComponentProjectResultIdQueries(context, componentId, projectName.Trim());

        return query.Where(row =>
            row.ComponentId == componentId &&
            (targetProjectResultIds.Contains(row.LastSeenResultId) ||
             targetProjectResultIds.Contains(row.FirstSeenResultId)) &&
            !otherProjectResultIds.Contains(row.LastSeenResultId) &&
            !otherProjectResultIds.Contains(row.FirstSeenResultId));
    }

    public bool ReviewTerraformInventory(int componentId, int environmentId, int cloudResourceId, long expectedRevision)
    {
        using var context = _contextFactory.GetContext();
        return context.TerraformInventoryProvenance.Where(row => row.ComponentId == componentId &&
            row.EnvironmentId == environmentId && row.CloudResourceId == cloudResourceId && row.Revision == expectedRevision &&
            row.ReconciliationState == "MissingFromLatestState")
            .ExecuteUpdate(set => set.SetProperty(row => row.ReconciliationState, "ReviewedMissing")
                .SetProperty(row => row.Revision, row => row.Revision + 1)) == 1;
    }

    public IReadOnlyList<TerraformDeploymentReceipt> GetTerraformReceiptsForEnvironment(string environmentName)
    {
        using var context = _contextFactory.GetContext();
        return context.TerraformDeploymentReceipts
            .AsNoTracking()
            .Where(r => r.EnvironmentName == environmentName)
            .ToList();
    }

    private static readonly string[] NonExecutedRequestStatuses =
    {
        DeploymentRequestStatus.Pending.ToString(),
        DeploymentRequestStatus.Cancelled.ToString(),
        DeploymentRequestStatus.Cancelling.ToString()
    };

    private sealed record ProvisionedDefinitionRow(
        int DeploymentRequestId,
        int Ordinal,
        int ProjectId,
        int ComponentId,
        string? RequestProject,
        string? RequestDetails,
        string? ProjectJson,
        string? DefinitionJson);

    private static List<ProvisionedDefinitionRow> QueryProvisionedDefinitions(
        IDeploymentContext context,
        int environmentId,
        int? componentIdFilter = null,
        bool newestFirst = false)
    {
        if (!HasQueryableSet(context.Environments)
            || !HasQueryableSet(context.DeploymentRequestDefinitions)
            || !HasQueryableSet(context.DeploymentRequests))
        {
            return new List<ProvisionedDefinitionRow>();
        }

        var envName = context.Environments.AsNoTracking()
            .Where(e => e.Id == environmentId)
            .Select(e => e.Name)
            .SingleOrDefault();
        if (string.IsNullOrWhiteSpace(envName))
            return new List<ProvisionedDefinitionRow>();

        var receiptBackedKeys = HasQueryableSet(context.TerraformDeploymentReceipts)
            ? context.TerraformDeploymentReceipts.AsNoTracking()
                .Where(rec => rec.EnvironmentId == environmentId
                              && rec.Operation != "Destroy"
                              && (!componentIdFilter.HasValue || rec.ComponentId == componentIdFilter.Value))
                .Select(rec => new { rec.DeploymentRequestId, rec.ComponentId })
                .ToList()
                .Select(rec => (rec.DeploymentRequestId, rec.ComponentId))
                .ToHashSet()
            : new HashSet<(int DeploymentRequestId, int ComponentId)>();

        var receiptBackedRequestIds = receiptBackedKeys
            .Select(k => k.DeploymentRequestId)
            .ToHashSet();

        var query =
            from d in context.DeploymentRequestDefinitions.AsNoTracking()
            join r in context.DeploymentRequests.AsNoTracking() on d.DeploymentRequestId equals r.Id
            where r.Environment == envName
                  && !d.IsSkipped
                  && (!NonExecutedRequestStatuses.Contains(r.Status)
                      || receiptBackedRequestIds.Contains(d.DeploymentRequestId))
                  && (!componentIdFilter.HasValue || d.ComponentId == componentIdFilter.Value)
            select new
            {
                Row = new ProvisionedDefinitionRow(
                    d.DeploymentRequestId,
                    d.Ordinal,
                    d.ProjectId,
                    d.ComponentId,
                    r.Project,
                    r.RequestDetails,
                    d.ProjectJson,
                    d.DefinitionJson),
                r.Status
            };

        var activeRows = query.ToList();
        var combinedRows = activeRows;

        if (context is DbContext && context.Database != null && context.Database.IsSqlServer())
        {
            var archivedQuery = context.Database.SqlQuery<ArchivedProvisionedDefinitionRow>(
                $"""
                SELECT d.[DeploymentRequestId],
                       d.[Ordinal],
                       d.[ProjectId],
                       d.[ComponentId],
                       r.[Project],
                       CAST(r.[RequestDetails] AS NVARCHAR(MAX)) AS [RequestDetails],
                       d.[ProjectJson],
                       d.[DefinitionJson],
                       r.[Status]
                FROM [deploy].[DeploymentRequestDefinition] d
                INNER JOIN [archive].[DeploymentRequest] r ON r.[Id] = d.[DeploymentRequestId]
                WHERE r.[Environment] = {envName}
                  AND d.[IsSkipped] = 0
                """).ToList();

            var archivedRows = archivedQuery
                .Where(x => (!NonExecutedRequestStatuses.Contains(x.Status)
                             || receiptBackedRequestIds.Contains(x.DeploymentRequestId))
                            && (!componentIdFilter.HasValue || x.ComponentId == componentIdFilter.Value))
                .Select(x => new
                {
                    Row = new ProvisionedDefinitionRow(
                        x.DeploymentRequestId,
                        x.Ordinal,
                        x.ProjectId,
                        x.ComponentId,
                        x.Project,
                        x.RequestDetails,
                        x.ProjectJson,
                        x.DefinitionJson),
                    x.Status
                })
                .ToList();

            if (archivedRows.Count > 0)
            {
                combinedRows = activeRows.Concat(archivedRows).ToList();
            }
        }

        var ordered = newestFirst
            ? combinedRows.OrderByDescending(x => x.Row.DeploymentRequestId).ThenBy(x => x.Row.Ordinal)
            : combinedRows.OrderBy(x => x.Row.DeploymentRequestId).ThenBy(x => x.Row.Ordinal);

        return ordered
            .Where(item =>
                (!NonExecutedRequestStatuses.Contains(item.Status)
                    || (receiptBackedKeys.Contains((item.Row.DeploymentRequestId, item.Row.ComponentId))
                        && TryDeserializeJson<ComponentApiModel>(item.Row.DefinitionJson)?.ComponentType == ComponentType.Terraform))
                && IsProvisionRequestForEnvironment(item.Row.RequestDetails, environmentId))
            .Select(item => item.Row)
            .ToList();
    }

    private sealed class ArchivedProvisionedDefinitionRow
    {
        public int DeploymentRequestId { get; set; }
        public int Ordinal { get; set; }
        public int ProjectId { get; set; }
        public int ComponentId { get; set; }
        public string? Project { get; set; }
        public string? RequestDetails { get; set; }
        public string? ProjectJson { get; set; }
        public string? DefinitionJson { get; set; }
        public string? Status { get; set; }
    }

    private static bool IsProvisionRequestForEnvironment(string? requestDetails, int environmentId)
    {
        var expectedEnvId = TryGetExpectedEphemeralEnvironmentId(requestDetails);
        if (expectedEnvId.HasValue && expectedEnvId.Value != environmentId)
            return false;

        return !IsDestroyRequestXml(requestDetails)
            && !IsValidationOnlyRequestXml(requestDetails);
    }

    private static T? TryDeserializeJson<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<int> GetProvisionedComponentIdsForEnvironment(int environmentId)
    {
        if (environmentId <= 0)
            return Array.Empty<int>();

        using var context = _contextFactory.GetContext();
        var seenIds = new HashSet<int>();
        var seenProjectsByComponent = new Dictionary<int, HashSet<string>>();
        var orderedIds = new List<int>();

        void AddOccurrence(int componentId, string? project)
        {
            if (componentId <= 0)
                return;

            if (!string.IsNullOrWhiteSpace(project))
            {
                if (!seenProjectsByComponent.TryGetValue(componentId, out var projects))
                {
                    projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    seenProjectsByComponent[componentId] = projects;
                }

                if (projects.Add(project) && (seenIds.Add(componentId) || projects.Count > 1))
                {
                    orderedIds.Add(componentId);
                }
            }
            else if (seenIds.Add(componentId))
            {
                orderedIds.Add(componentId);
            }
        }

        var receiptRows = (
            from r in context.TerraformDeploymentReceipts.AsNoTracking()
            where r.EnvironmentId == environmentId && r.Operation != "Destroy"
            join req in context.DeploymentRequests.AsNoTracking() on r.DeploymentRequestId equals req.Id into reqGroup
            from req in reqGroup.DefaultIfEmpty()
            orderby r.DeploymentResultId
            select new
            {
                r.DeploymentRequestId,
                r.DeploymentResultId,
                r.ComponentId,
                r.ProjectName,
                RequestProject = req != null ? req.Project : null
            })
            .ToList();

        var provenanceRows = (
            from p in context.TerraformInventoryProvenance.AsNoTracking()
            where p.EnvironmentId == environmentId
            join res in context.DeploymentResults.AsNoTracking() on p.LastSeenResultId equals res.Id into resGroup
            from res in resGroup.DefaultIfEmpty()
            join rec in context.TerraformDeploymentReceipts.AsNoTracking() on p.LastSeenResultId equals rec.DeploymentResultId into recGroup
            from rec in recGroup.DefaultIfEmpty()
            orderby p.FirstSeenResultId
            select new
            {
                p.ComponentId,
                p.FirstSeenResultId,
                ResultRequestId = res != null && res.DeploymentRequest != null ? (int?)res.DeploymentRequest.Id : null,
                ReceiptRequestId = rec != null ? (int?)rec.DeploymentRequestId : null,
                ResultProject = res != null && res.DeploymentRequest != null ? res.DeploymentRequest.Project : null,
                ReceiptProject = rec != null ? rec.ProjectName : null
            })
            .ToList();

        var definitionRows = QueryProvisionedDefinitions(context, environmentId);
        var powerShellRows = definitionRows
            .Where(row => TryDeserializeJson<ComponentApiModel>(row.DefinitionJson)?.ComponentType == ComponentType.PowerShell)
            .ToList();

        if (powerShellRows.Count == 0)
        {
            foreach (var item in receiptRows)
                AddOccurrence(item.ComponentId, !string.IsNullOrWhiteSpace(item.ProjectName) ? item.ProjectName : item.RequestProject);
            foreach (var item in provenanceRows)
                AddOccurrence(item.ComponentId, !string.IsNullOrWhiteSpace(item.ResultProject) ? item.ResultProject : item.ReceiptProject);
            return orderedIds;
        }

        var ordinalLookup = definitionRows
            .GroupBy(d => (d.DeploymentRequestId, d.ComponentId))
            .ToDictionary(g => g.Key, g => g.Min(x => x.Ordinal));

        var chronological = new List<(int RequestId, int SecondaryOrder, int ComponentId, string? Project)>();
        foreach (var item in receiptRows)
        {
            var project = !string.IsNullOrWhiteSpace(item.ProjectName) ? item.ProjectName : item.RequestProject;
            var secondary = ordinalLookup.TryGetValue((item.DeploymentRequestId, item.ComponentId), out var ord)
                ? ord
                : item.DeploymentResultId;
            chronological.Add((item.DeploymentRequestId, secondary, item.ComponentId, project));
        }
        foreach (var item in powerShellRows)
        {
            chronological.Add((item.DeploymentRequestId, item.Ordinal, item.ComponentId, item.RequestProject));
        }
        foreach (var item in provenanceRows)
        {
            var project = !string.IsNullOrWhiteSpace(item.ResultProject) ? item.ResultProject : item.ReceiptProject;
            var reqId = item.ResultRequestId ?? item.ReceiptRequestId ?? int.MaxValue;
            chronological.Add((reqId, item.FirstSeenResultId, item.ComponentId, project));
        }

        foreach (var entry in chronological.OrderBy(e => e.RequestId).ThenBy(e => e.SecondaryOrder))
        {
            AddOccurrence(entry.ComponentId, entry.Project);
        }

        return orderedIds;
    }

    public IReadOnlyList<string> GetProvisionedProjectsForComponent(int environmentId, int componentId)
    {
        if (environmentId <= 0 || componentId <= 0)
            return Array.Empty<string>();

        using var context = _contextFactory.GetContext();
        var projects = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in (
            from r in context.TerraformDeploymentReceipts.AsNoTracking()
            where r.EnvironmentId == environmentId && r.ComponentId == componentId && r.Operation != "Destroy"
            join req in context.DeploymentRequests.AsNoTracking() on r.DeploymentRequestId equals req.Id into reqGroup
            from req in reqGroup.DefaultIfEmpty()
            orderby r.DeploymentResultId
            select new { r.ProjectName, RequestProject = req != null ? req.Project : null }))
        {
            var proj = !string.IsNullOrWhiteSpace(item.ProjectName) ? item.ProjectName : item.RequestProject;
            if (!string.IsNullOrWhiteSpace(proj) && seen.Add(proj))
                projects.Add(proj);
        }

        foreach (var item in (
            from p in context.TerraformInventoryProvenance.AsNoTracking()
            where p.EnvironmentId == environmentId && p.ComponentId == componentId
            join res in context.DeploymentResults.AsNoTracking() on p.LastSeenResultId equals res.Id into resGroup
            from res in resGroup.DefaultIfEmpty()
            join rec in context.TerraformDeploymentReceipts.AsNoTracking() on p.LastSeenResultId equals rec.DeploymentResultId into recGroup
            from rec in recGroup.DefaultIfEmpty()
            orderby p.FirstSeenResultId
            select new
            {
                ResultProject = res != null ? res.DeploymentRequest.Project : null,
                ReceiptProject = rec != null ? rec.ProjectName : null
            }))
        {
            var proj = !string.IsNullOrWhiteSpace(item.ResultProject) ? item.ResultProject : item.ReceiptProject;
            if (!string.IsNullOrWhiteSpace(proj) && seen.Add(proj))
                projects.Add(proj);
        }

        foreach (var row in QueryProvisionedDefinitions(context, environmentId, componentIdFilter: componentId))
        {
            var component = TryDeserializeJson<ComponentApiModel>(row.DefinitionJson);
            if (component?.ComponentType == ComponentType.PowerShell
                && !string.IsNullOrWhiteSpace(row.RequestProject)
                && seen.Add(row.RequestProject))
            {
                projects.Add(row.RequestProject);
            }
        }

        return projects;
    }

    public IReadOnlyList<(ProjectApiModel Project, ComponentApiModel Component)> GetProvisionedComponentDefinitionsForEnvironment(int environmentId)
    {
        if (environmentId <= 0)
            return Array.Empty<(ProjectApiModel, ComponentApiModel)>();

        using var context = _contextFactory.GetContext();
        var results = new List<(ProjectApiModel Project, ComponentApiModel Component)>();
        var seen = new HashSet<(int ProjectId, int ComponentId)>();

        foreach (var row in QueryProvisionedDefinitions(context, environmentId, newestFirst: true))
        {
            var component = TryDeserializeJson<ComponentApiModel>(row.DefinitionJson);
            if (component is null
                || (component.ComponentType != ComponentType.Terraform && component.ComponentType != ComponentType.PowerShell)
                || !seen.Add((row.ProjectId, row.ComponentId)))
            {
                continue;
            }

            var project = TryDeserializeJson<ProjectApiModel>(row.ProjectJson);
            if (project is not null)
            {
                results.Add((project, component));
            }
        }

        return results;
    }

    public IReadOnlyList<RequestProperty> GetProvisionedRequestPropertiesForEnvironment(
        int environmentId,
        string? projectName = null)
    {
        using var context = _contextFactory.GetContext();
        var env = context.Environments.AsNoTracking()
            .FirstOrDefault(e => e.Id == environmentId);
        if (env is null)
            return Array.Empty<RequestProperty>();

        var currentNamesById = context.Components.AsNoTracking()
            .Where(c => c.Name != null && c.Name != "")
            .ToDictionary(c => c.Id, c => c.Name!);

        var candidateReceipts = context.TerraformDeploymentReceipts.AsNoTracking()
            .Where(r => r.EnvironmentId == environmentId &&
                        r.Operation != "Destroy" &&
                        (projectName == null || r.ProjectName == projectName))
            .ToList();
        var candidateResultIds = candidateReceipts.Select(r => r.DeploymentResultId).ToHashSet();
        var outcomesByResultId = candidateResultIds.Count > 0
            ? context.TerraformDeploymentOutcomes.AsNoTracking()
                .Where(o => candidateResultIds.Contains(o.DeploymentResultId))
                .Select(o => new { o.DeploymentResultId, o.ApplyOutcome })
                .ToDictionary(o => o.DeploymentResultId, o => o.ApplyOutcome)
            : new Dictionary<int, string>();

        var selectedReceipts = candidateReceipts
            .GroupBy(r => (r.ProjectName, r.ComponentId))
            .Select(g => TerraformApplyReceiptSelection.SelectStateMutatingReceipt(
                g.Select(r => (r, outcomesByResultId.GetValueOrDefault(r.DeploymentResultId))),
                allowNeverRanFallback: true)!)
            .ToList();
        var receiptComponentMapByRequestId = new Dictionary<int, Dictionary<string, HashSet<string>>>();
        foreach (var r in selectedReceipts)
        {
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(r.ComponentName))
            {
                targets.Add(r.ComponentName);
            }
            if (r.ComponentId is int cid &&
                currentNamesById.TryGetValue(cid, out var cn) &&
                !cn.EndsWith($" (deleted-{cid})", StringComparison.Ordinal))
            {
                targets.Add(cn);
            }
            if (targets.Count == 0)
                continue;

            if (!receiptComponentMapByRequestId.TryGetValue(r.DeploymentRequestId, out var map))
            {
                map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                receiptComponentMapByRequestId[r.DeploymentRequestId] = map;
            }
            foreach (var t in targets)
            {
                map[t] = targets;
            }
        }

        var otherIncarnationRequestIds = context.TerraformDeploymentReceipts.AsNoTracking()
            .Where(r => r.EnvironmentName == env.Name &&
                        r.EnvironmentId != null &&
                        r.EnvironmentId != environmentId)
            .Select(r => r.DeploymentRequestId)
            .ToHashSet();

        var powerShellRequestIds = QueryProvisionedDefinitions(context, environmentId)
            .Where(row => (projectName == null || string.Equals(row.RequestProject, projectName, StringComparison.OrdinalIgnoreCase))
                && TryDeserializeJson<ComponentApiModel>(row.DefinitionJson)?.ComponentType == ComponentType.PowerShell)
            .Select(row => row.DeploymentRequestId)
            .ToHashSet();

        var explicitRequestIds = receiptComponentMapByRequestId.Keys
            .Concat(powerShellRequestIds)
            .ToHashSet();

        var candidateRequests = context.DeploymentRequests.AsNoTracking()
            .Where(r => r.Environment == env.Name &&
                        r.RequestDetails != null &&
                        r.RequestDetails != "" &&
                        (projectName == null || r.Project == projectName) &&
                        (explicitRequestIds.Count > 0
                            ? explicitRequestIds.Contains(r.Id)
                            : (!NonExecutedRequestStatuses.Contains(r.Status) && !otherIncarnationRequestIds.Contains(r.Id))))
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.RequestDetails, Components = r.Components ?? "" })
            .ToList();

        var merged = new Dictionary<string, RequestProperty>(StringComparer.OrdinalIgnoreCase);
        foreach (var req in candidateRequests)
        {
            if (!IsProvisionRequestForEnvironment(req.RequestDetails, environmentId))
                continue;

            var hasTerraformReceipt = receiptComponentMapByRequestId.TryGetValue(req.Id, out var rcMap);
            var preserveUnscopedForPowerShell = powerShellRequestIds.Contains(req.Id) || !hasTerraformReceipt;

            var compMap = hasTerraformReceipt
                ? rcMap!
                : req.Components.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(c => c, c => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { c }, StringComparer.OrdinalIgnoreCase);
            var targetComponents = compMap.Values.SelectMany(v => v).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var existingKey in merged.Keys.ToList())
            {
                var existingColon = existingKey.LastIndexOf(':');
                if (existingColon > 0 && targetComponents.Contains(existingKey[..existingColon]))
                    merged.Remove(existingKey);
            }

            var explicitScopedKeysInReq = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var propElem in System.Xml.Linq.XElement.Parse(req.RequestDetails).Descendants("PropertyPair"))
            {
                var name = (string)propElem.Element("Name")!;
                if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(name))
                    continue;

                var val = (string)propElem.Element("Value")!;
                var isSens = string.Equals((string?)propElem.Element("IsSensitive"), "true", StringComparison.OrdinalIgnoreCase);
                var colonIdx = name.LastIndexOf(':');
                if (colonIdx > 0)
                {
                    if (compMap.TryGetValue(name[..colonIdx], out var targetComps))
                    {
                        foreach (var targetComp in targetComps)
                        {
                            var scopedName = $"{targetComp}:{name[(colonIdx + 1)..]}";
                            merged[scopedName] = new RequestProperty { PropertyName = scopedName, PropertyValue = val, IsSensitive = isSens };
                            explicitScopedKeysInReq.Add(scopedName);
                        }
                    }
                    else if (preserveUnscopedForPowerShell && !isSens)
                    {
                        merged[name] = new RequestProperty { PropertyName = name, PropertyValue = val, IsSensitive = false };
                    }
                }
                else
                {
                    if (hasTerraformReceipt)
                    {
                        foreach (var comp in targetComponents)
                        {
                            var scopedName = $"{comp}:{name}";
                            if (!explicitScopedKeysInReq.Contains(scopedName))
                            {
                                merged[scopedName] = new RequestProperty { PropertyName = scopedName, PropertyValue = val, IsSensitive = isSens };
                            }
                        }
                    }

                    if (!isSens)
                    {
                        merged[name] = new RequestProperty { PropertyName = name, PropertyValue = val, IsSensitive = false };
                    }
                }
            }
        }

        return merged.Values.ToList();
    }

    public DeploymentRequestApiModel? FindLatestNonDestroyPowerShellProvisionRequest(
        string environmentName,
        string? projectName = null,
        int? ephemeralEnvironmentId = null)
    {
        if (string.IsNullOrWhiteSpace(environmentName))
            return null;

        using var context = _contextFactory.GetContext();
        if (!HasQueryableSet(context.DeploymentRequestDefinitions))
            return null;

        var candidates = context.DeploymentRequests
            .AsNoTracking()
            .Where(r => r.Environment == environmentName &&
                        !r.IsProd &&
                        (projectName == null || r.Project == projectName) &&
                        !NonExecutedRequestStatuses.Contains(r.Status))
            .OrderByDescending(r => r.Id)
            .ToList();

        if (candidates.Count == 0)
            return null;

        var candidateIds = candidates.Select(c => c.Id).ToHashSet();
        var powerShellRequestIds = context.DeploymentRequestDefinitions
            .AsNoTracking()
            .Where(d => candidateIds.Contains(d.DeploymentRequestId) && !d.IsSkipped)
            .Select(d => new { d.DeploymentRequestId, d.DefinitionJson })
            .ToList()
            .Where(d => TryDeserializeJson<ComponentApiModel>(d.DefinitionJson)?.ComponentType == ComponentType.PowerShell)
            .Select(d => d.DeploymentRequestId)
            .ToHashSet();

        if (powerShellRequestIds.Count == 0)
            return null;

        var completedStatus = DeploymentRequestStatus.Completed.ToString();
        var orderedCandidates = candidates
            .OrderByDescending(r => string.Equals(r.Status, completedStatus, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.Id);

        foreach (var candidate in orderedCandidates)
        {
            if (!powerShellRequestIds.Contains(candidate.Id))
                continue;

            if (ephemeralEnvironmentId.HasValue)
            {
                var expectedEnvId = TryGetExpectedEphemeralEnvironmentId(candidate.RequestDetails);
                if (expectedEnvId != ephemeralEnvironmentId.Value)
                    continue;
            }

            if (IsDestroyRequestXml(candidate.RequestDetails)
                || IsValidationOnlyRequestXml(candidate.RequestDetails)
                || string.IsNullOrWhiteSpace(candidate.BuildNumber)
                || !HasUsableArtifactBuildMetadata(candidate.BuildUri, candidate.DropLocation))
            {
                continue;
            }

            return new DeploymentRequestApiModel
            {
                Id = candidate.Id,
                Project = candidate.Project,
                EnvironmentName = candidate.Environment,
                Status = candidate.Status,
                BuildUri = candidate.BuildUri,
                DropLocation = candidate.DropLocation,
                BuildNumber = candidate.BuildNumber,
                RequestDetails = candidate.RequestDetails
            };
        }

        return null;
    }

    public DeploymentRequestApiModel? GetLatestAppliedRequestForEnvironment(
        string environmentName,
        string? projectName = null,
        int? componentId = null)
    {
        if (string.IsNullOrWhiteSpace(environmentName))
            return null;

        using var context = _contextFactory.GetContext();
        var currentEnvironmentId = context.Environments
            .AsNoTracking()
            .Where(e => e.Name == environmentName)
            .Select(e => (int?)e.Id)
            .FirstOrDefault();

        if (componentId is > 0)
        {
            var receiptRows = context.TerraformDeploymentReceipts
                .AsNoTracking()
                .Where(r => r.EnvironmentName == environmentName &&
                            (currentEnvironmentId == null || r.EnvironmentId == null || r.EnvironmentId == currentEnvironmentId) &&
                            r.ComponentId == componentId.Value &&
                            r.Operation != "Destroy")
                .OrderByDescending(r => r.DeploymentResultId)
                .Select(r => new
                {
                    r.DeploymentResultId,
                    r.DeploymentRequestId,
                    IsApplied = r.Operation == "Apply" ||
                                context.TerraformDeploymentOutcomes.Any(o =>
                                    o.DeploymentResultId == r.DeploymentResultId &&
                                    o.ApplyOutcome != TerraformDeploymentOutcome.ApplyNotStarted &&
                                    o.ApplyOutcome != "NotAttempted")
                })
                .ToList();

            foreach (var row in receiptRows
                .OrderByDescending(r => r.IsApplied)
                .ThenByDescending(r => r.DeploymentResultId))
            {
                var receiptReq = context.DeploymentRequests
                    .AsNoTracking()
                    .FirstOrDefault(r => r.Id == row.DeploymentRequestId);
                if (receiptReq is not null &&
                    (projectName == null || string.Equals(receiptReq.Project, projectName, StringComparison.OrdinalIgnoreCase)) &&
                    (row.IsApplied || !string.Equals(receiptReq.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)) &&
                    HasUsableArtifactBuildMetadata(receiptReq.BuildUri, receiptReq.DropLocation))
                {
                    return new DeploymentRequestApiModel
                    {
                        Id = receiptReq.Id,
                        Project = receiptReq.Project,
                        EnvironmentName = receiptReq.Environment,
                        BuildUri = receiptReq.BuildUri,
                        DropLocation = receiptReq.DropLocation,
                        BuildNumber = receiptReq.BuildNumber,
                        RequestDetails = receiptReq.RequestDetails
                    };
                }
            }
        }

        var appliedRequestIds = context.TerraformDeploymentReceipts
            .AsNoTracking()
            .Where(r => r.EnvironmentName == environmentName &&
                        (currentEnvironmentId == null || r.EnvironmentId == null || r.EnvironmentId == currentEnvironmentId) &&
                        r.Operation != "Destroy" &&
                        (r.Operation == "Apply" ||
                         context.TerraformDeploymentOutcomes.Any(o =>
                             o.DeploymentResultId == r.DeploymentResultId &&
                             o.ApplyOutcome != TerraformDeploymentOutcome.ApplyNotStarted &&
                             o.ApplyOutcome != "NotAttempted")))
            .Select(r => r.DeploymentRequestId)
            .ToHashSet();

        var candidates = context.DeploymentRequests
            .AsNoTracking()
            .Where(r => r.Environment == environmentName &&
                        (projectName == null || r.Project == projectName))
            .OrderByDescending(r => r.Id)
            .ToList();

        foreach (var candidate in candidates
            .OrderByDescending(r => appliedRequestIds.Contains(r.Id))
            .ThenByDescending(r => r.Id))
        {
            if (!IsDestroyRequestXml(candidate.RequestDetails) &&
                (appliedRequestIds.Contains(candidate.Id) || !string.Equals(candidate.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)) &&
                HasUsableArtifactBuildMetadata(candidate.BuildUri, candidate.DropLocation))
            {
                return new DeploymentRequestApiModel
                {
                    Id = candidate.Id,
                    Project = candidate.Project,
                    EnvironmentName = candidate.Environment,
                    BuildUri = candidate.BuildUri,
                    DropLocation = candidate.DropLocation,
                    BuildNumber = candidate.BuildNumber,
                    RequestDetails = candidate.RequestDetails
                };
            }
        }

        return null;
    }

    public void BackfillRequestBuildMetadata(
        int requestId,
        string? buildUri,
        string? dropLocation,
        string? buildNumber = null)
    {
        if (requestId <= 0 ||
            (string.IsNullOrWhiteSpace(buildUri) &&
             string.IsNullOrWhiteSpace(dropLocation) &&
             string.IsNullOrWhiteSpace(buildNumber)))
        {
            return;
        }

        using var context = _contextFactory.GetContext();
        var req = context.DeploymentRequests.FirstOrDefault(r => r.Id == requestId);
        if (req is null)
        {
            return;
        }

        var root = string.IsNullOrWhiteSpace(req.RequestDetails)
            ? new XElement("DeploymentRequestDetail")
            : XElement.Parse(req.RequestDetails);
        var buildDetail = root.Element("BuildDetail");
        if (buildDetail is null)
        {
            buildDetail = new XElement("BuildDetail");
            root.AddFirst(buildDetail);
        }

        if (!string.IsNullOrWhiteSpace(buildUri))
        {
            buildDetail.SetElementValue("Uri", buildUri);
        }

        if (!string.IsNullOrWhiteSpace(dropLocation))
        {
            buildDetail.SetElementValue("DropLocation", dropLocation);
        }

        if (!string.IsNullOrWhiteSpace(buildNumber))
        {
            buildDetail.SetElementValue("BuildNumber", buildNumber);
            req.BuildNumber = buildNumber;
        }

        req.RequestDetails = root.ToString(SaveOptions.DisableFormatting);
        context.SaveChanges();
    }

    private static bool HasUsableArtifactBuildMetadata(string? buildUri, string? dropLocation)
    {
        return IsNonCatalogBuildToken(buildUri) || IsNonCatalogBuildToken(dropLocation);
    }

    private static bool IsNonCatalogBuildToken(string? token)
    {
        return !string.IsNullOrWhiteSpace(token) &&
               !string.Equals(token, CatalogSentinels.BundledCatalogPrefix, StringComparison.OrdinalIgnoreCase) &&
               !token.StartsWith(CatalogSentinels.CatalogSchemePrefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static IQueryable<TerraformInventoryProvenance> FilterInventoryByDeploymentResult(
        IDeploymentContext context,
        IQueryable<TerraformInventoryProvenance> query,
        int resultId)
    {
        var componentId = context.DeploymentResults
            .Where(r => r.Id == resultId)
            .Select(r => (int?)r.Component.Id)
            .SingleOrDefault()
            ?? context.TerraformDeploymentReceipts
                .Where(rec => rec.DeploymentResultId == resultId)
                .Select(rec => (int?)rec.ComponentId)
                .FirstOrDefault();

        var targetProject = context.DeploymentResults
            .Where(target => target.Id == resultId && target.DeploymentRequest != null)
            .Select(target => target.DeploymentRequest.Project)
            .FirstOrDefault()
            ?? context.TerraformDeploymentReceipts
                .Where(rec => rec.DeploymentResultId == resultId && rec.ProjectName != "")
                .Select(rec => rec.ProjectName)
                .FirstOrDefault();

        if (!componentId.HasValue || string.IsNullOrWhiteSpace(targetProject))
        {
            return query.Where(row => row.FirstSeenResultId == resultId || row.LastSeenResultId == resultId);
        }

        var (targetProjectResultIds, otherProjectResultIds) =
            BuildComponentProjectResultIdQueries(context, componentId.Value, targetProject.Trim());

        return query.Where(row =>
            (row.FirstSeenResultId == resultId ||
             row.LastSeenResultId == resultId ||
             (row.ComponentId == componentId.Value &&
              (targetProjectResultIds.Contains(row.FirstSeenResultId) ||
               targetProjectResultIds.Contains(row.LastSeenResultId)))) &&
            !otherProjectResultIds.Contains(row.FirstSeenResultId) &&
            !otherProjectResultIds.Contains(row.LastSeenResultId));
    }

    private static readonly System.Text.RegularExpressions.Regex EphemeralEnvironmentIdXmlRegex = new(
        $@"<Name>\s*{System.Text.RegularExpressions.Regex.Escape(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName)}\s*</Name>\s*<Value>\s*([1-9]\d*)\s*</Value>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static int? TryGetExpectedEphemeralEnvironmentId(string? requestDetailsXml)
    {
        var match = EphemeralEnvironmentIdXmlRegex.Match(requestDetailsXml ?? string.Empty);
        return match.Success
            ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    public static void EnsureEphemeralEnvironmentAcceptsSubmission(
        Dorc.PersistentData.Contexts.IDeploymentContext context,
        DeploymentRequest deploymentRequest)
    {
        var expectedEnvironmentId = TryGetExpectedEphemeralEnvironmentId(deploymentRequest.RequestDetails);
        if (string.IsNullOrWhiteSpace(deploymentRequest.Environment) && !expectedEnvironmentId.HasValue)
        {
            return;
        }

        var environments = context.Environments.Where(r => r.Name == deploymentRequest.Environment).ToList();
        if (environments.Count == 0 ||
            (expectedEnvironmentId.HasValue && !environments.Any(e => e.Id == expectedEnvironmentId.Value)))
        {
            throw new InvalidOperationException(
                $"Cannot submit deployments to environment '{deploymentRequest.Environment}' because the target environment no longer exists.");
        }

        foreach (var environment in environments)
        {
            EnsureEphemeralEnvironmentAcceptsSubmission(environment, deploymentRequest);
        }
    }

    public static void EnsureEphemeralEnvironmentAcceptsSubmission(
        Dorc.PersistentData.Model.Environment environment,
        DeploymentRequest deploymentRequest)
    {
        var isDestroy = IsDestroyRequestXml(deploymentRequest.RequestDetails);
        var hasTargetState = HasLifecycleTargetStatePropertyXml(deploymentRequest.RequestDetails);
        if (!environment.IsEphemeral)
        {
            if (isDestroy || hasTargetState)
            {
                throw new InvalidOperationException(
                    $"Ephemeral lifecycle requests cannot be submitted to non-ephemeral environment '{environment.Name}'.");
            }
            return;
        }

        var expectedEnvironmentId = TryGetExpectedEphemeralEnvironmentId(deploymentRequest.RequestDetails);
        if ((isDestroy || hasTargetState || expectedEnvironmentId.HasValue) &&
            environment.Id > 0 &&
            expectedEnvironmentId != environment.Id)
        {
            throw new InvalidOperationException(
                $"Ephemeral lifecycle request for '{environment.Name}' requires a matching '{TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName}'.");
        }

        if (isDestroy)
        {
            if (environment.IsProd ||
                !string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Destroy requests can only be submitted to non-production ephemeral environments in '{EphemeralEnvironmentStates.TearingDown}' state.");
            }
            return;
        }

        if ((string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase)) &&
            !hasTargetState)
        {
            throw new InvalidOperationException(
                $"Cannot submit non-lifecycle deployments to ephemeral environment '{environment.Name}' while it is in '{environment.EphemeralState}' state.");
        }

        if (!string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase))
        {
            if (!expectedEnvironmentId.HasValue && environment.Id > 0)
            {
                deploymentRequest.RequestDetails = StampEphemeralEnvironmentIdXml(deploymentRequest.RequestDetails, environment.Id);
            }
            return;
        }

        throw new InvalidOperationException(
            $"Cannot submit deployments to ephemeral environment '{environment.Name}' while it is in '{environment.EphemeralState}' state.");
    }

    public static string StampEphemeralEnvironmentIdXml(string? requestDetailsXml, int environmentId)
    {
        var doc = string.IsNullOrWhiteSpace(requestDetailsXml)
            ? new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("DeploymentRequestDetail"))
            : System.Xml.Linq.XDocument.Parse(requestDetailsXml);
        var root = doc.Root!;
        var properties = root.Element("Properties");
        if (properties == null)
        {
            properties = new System.Xml.Linq.XElement("Properties");
            root.Add(properties);
        }

        properties.Add(new System.Xml.Linq.XElement(
            "PropertyPair",
            new System.Xml.Linq.XElement("Name", TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName),
            new System.Xml.Linq.XElement("Value", environmentId.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        return doc.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    private static bool HasQueryableSet<T>(DbSet<T>? set) where T : class
    {
        if (set is not IQueryable<T> queryable)
        {
            return false;
        }

        try
        {
            return queryable.Provider is not null;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    public static bool HasLifecycleTargetStatePropertyXml(string? requestDetailsXml) =>
        TerraformRequestXmlInspector.HasLifecycleTargetStatePropertyXml(requestDetailsXml ?? string.Empty);

    public static bool IsDeferredValidationProvisioningRequestXml(string? requestDetailsXml) =>
        TerraformRequestXmlInspector.IsDeferredValidationProvisioningRequestXml(requestDetailsXml ?? string.Empty);

    public static bool IsValidationOnlyRequestXml(string? requestDetailsXml) =>
        TerraformRequestXmlInspector.IsValidationOnlyRequestXml(requestDetailsXml ?? string.Empty);

    public static bool IsDestroyRequestXml(string? requestDetailsXml) =>
        TerraformRequestXmlInspector.IsDestroyRequestXml(requestDetailsXml ?? string.Empty);

    internal static bool HasExactPropertyValue(string? requestDetailsXml, string propertyName, string expectedValue) =>
        TerraformRequestXmlInspector.HasExactPropertyValue(requestDetailsXml ?? string.Empty, propertyName, expectedValue);
}
