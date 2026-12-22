using System.Security.Claims;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralBlueprintPortability
    {
        EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel> ExportTemplate(int templateId, ClaimsPrincipal user);

        Task<EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>> ImportTemplatesAsync(
            EnvironmentBlueprintImportRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralBlueprintPortability : IEphemeralBlueprintPortability
    {
        private readonly ILogger<EphemeralBlueprintPortability> _log;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralBlueprintStore _blueprintStore;

        public EphemeralBlueprintPortability(
            ILogger<EphemeralBlueprintPortability> log,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralBlueprintStore blueprintStore)
        {
            _log = log;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _authorizer = authorizer;
            _blueprintStore = blueprintStore;
        }

        public EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel> ExportTemplate(int templateId, ClaimsPrincipal user)
        {
            var template = _environmentTemplatesPersistentSource.GetTemplateById(templateId);
            if (template is null)
            {
                return EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.NotFound(
                    $"Environment template with ID {templateId} was not found.");
            }

            var project = _projectsPersistentSource.GetProject(template.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.NotFound(
                    $"Project with ID {template.ProjectId} was not found.");
            }

            if (!_authorizer.CanAccessProject(user, project))
            {
                return EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.Forbidden();
            }

            var componentById = GetProjectComponentsById(template.ProjectId);
            var definition = new EnvironmentBlueprintDefinitionApiModel
            {
                SchemaVersion = "1.0",
                ProjectName = !string.IsNullOrWhiteSpace(template.ProjectName) ? template.ProjectName : project.ProjectName,
                Name = template.Name,
                Description = template.Description,
                DefaultTier = string.IsNullOrWhiteSpace(template.DefaultTier) ? "ephemeral" : template.DefaultTier,
                BaseEnvironmentName = ResolveExportBaseEnvironmentName(template, user),
                DefaultTtlMinutes = template.DefaultTtlMinutes,
                MaxTtlMinutes = template.MaxTtlMinutes,
                ProvisionComponentNames = ResolveComponentNames(template.ProvisionComponentIds, componentById),
                ValidationComponentNames = ResolveComponentNames(template.ValidationComponentIds, componentById)
            };

            var parseError = TryPopulateBlueprintOverridesFromJson(template, definition);
            return parseError is not null
                ? EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.BadRequest(parseError)
                : EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.Ok(definition);
        }

        public async Task<EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>> ImportTemplatesAsync(
            EnvironmentBlueprintImportRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request is null || request.Blueprints is not { Count: > 0 })
            {
                return EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>.BadRequest(
                    "At least one blueprint definition is required for import.");
            }

            var projectOutcome = ResolveImportProject(request);
            if (projectOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>(
                    projectOutcome.Kind, ErrorMessage: projectOutcome.ErrorMessage);
            }

            var project = projectOutcome.Value!;
            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>.Forbidden();
            }

            var candidatesOutcome = await BuildImportCandidatesAsync(project, request.Blueprints, user, cancellationToken);
            if (candidatesOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>(
                    candidatesOutcome.Kind, ErrorMessage: candidatesOutcome.ErrorMessage);
            }

            return PersistImportCandidates(project, candidatesOutcome.Value!, user);
        }

        public static string? SerializeBlueprintOverridesToJson(
            IDictionary<string, string>? globalOverrides,
            IDictionary<string, Dictionary<string, string>>? tierOverrides)
        {
            var combined = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (globalOverrides is not null)
            {
                foreach (var kvp in globalOverrides.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is not null))
                {
                    combined[kvp.Key.Trim()] = kvp.Value;
                }
            }

            if (tierOverrides is not null)
            {
                foreach (var tierKvp in tierOverrides.Where(kvp => !string.IsNullOrWhiteSpace(kvp.Key) && kvp.Value is not null))
                {
                    var cleanedTierMap = tierKvp.Value
                        .Where(p => !string.IsNullOrWhiteSpace(p.Key) && p.Value is not null)
                        .ToDictionary(p => p.Key.Trim(), p => p.Value, StringComparer.OrdinalIgnoreCase);
                    if (cleanedTierMap.Count > 0)
                    {
                        combined[tierKvp.Key.Trim().ToLowerInvariant()] = cleanedTierMap;
                    }
                }
            }

            return combined.Count == 0 ? null : JsonSerializer.Serialize(combined);
        }

        private EphemeralOutcome<ProjectApiModel> ResolveImportProject(EnvironmentBlueprintImportRequestApiModel request)
        {
            if (request.ProjectId is > 0)
            {
                var project = _projectsPersistentSource.GetProject(request.ProjectId.Value);
                return project is null
                    ? EphemeralOutcome<ProjectApiModel>.NotFound($"Project with ID {request.ProjectId.Value} was not found.")
                    : EphemeralOutcome<ProjectApiModel>.Ok(project);
            }

            if (!string.IsNullOrWhiteSpace(request.ProjectName))
            {
                var trimmed = request.ProjectName.Trim();
                var project = _projectsPersistentSource.GetProject(trimmed);
                return project is null
                    ? EphemeralOutcome<ProjectApiModel>.NotFound($"Project '{trimmed}' was not found.")
                    : EphemeralOutcome<ProjectApiModel>.Ok(project);
            }

            var distinctNames = request.Blueprints
                .Where(b => !string.IsNullOrWhiteSpace(b?.ProjectName))
                .Select(b => b.ProjectName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctNames.Count != 1)
            {
                return EphemeralOutcome<ProjectApiModel>.BadRequest(
                    "ProjectId or ProjectName is required to import blueprints.");
            }

            var inferred = _projectsPersistentSource.GetProject(distinctNames[0]);
            return inferred is null
                ? EphemeralOutcome<ProjectApiModel>.NotFound($"Project '{distinctNames[0]}' was not found.")
                : EphemeralOutcome<ProjectApiModel>.Ok(inferred);
        }

        private async Task<EphemeralOutcome<List<EnvironmentTemplateApiModel>>> BuildImportCandidatesAsync(
            ProjectApiModel project,
            List<EnvironmentBlueprintDefinitionApiModel> definitions,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var componentByName = EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(project.ProjectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue && !string.IsNullOrWhiteSpace(c.ComponentName))
                .GroupBy(c => c.ComponentName.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var candidates = new List<EnvironmentTemplateApiModel>();
            foreach (var def in definitions)
            {
                var candidateOutcome = await BuildSingleImportCandidateAsync(project, def, componentByName, user, cancellationToken);
                if (candidateOutcome.Kind != EphemeralOutcomeKind.Ok)
                {
                    return new EphemeralOutcome<List<EnvironmentTemplateApiModel>>(
                        candidateOutcome.Kind, ErrorMessage: candidateOutcome.ErrorMessage);
                }

                candidates.Add(candidateOutcome.Value!);
            }

            return EphemeralOutcome<List<EnvironmentTemplateApiModel>>.Ok(candidates);
        }

        private async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> BuildSingleImportCandidateAsync(
            ProjectApiModel project,
            EnvironmentBlueprintDefinitionApiModel? def,
            Dictionary<string, ComponentApiModel> componentByName,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (def is null || string.IsNullOrWhiteSpace(def.Name))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(
                    "Each blueprint definition must specify a non-empty Name.");
            }

            var baseEnvOutcome = ResolveImportBaseEnvironment(def.BaseEnvironmentName, user);
            if (baseEnvOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                    baseEnvOutcome.Kind, ErrorMessage: baseEnvOutcome.ErrorMessage);
            }

            if (!TryResolveNamedComponents(project.ProjectName, "Provision", def.ProvisionComponentNames, componentByName, out var provisionIds, out var compError) ||
                !TryResolveNamedComponents(project.ProjectName, "Validation", def.ValidationComponentNames, componentByName, out var validationIds, out compError))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(compError!);
            }

            var defaultTtl = def.DefaultTtlMinutes > 0 ? def.DefaultTtlMinutes : EphemeralEnvironmentPolicy.DefaultTtlMinutes;
            var maxTtl = def.MaxTtlMinutes > 0 ? def.MaxTtlMinutes : Math.Max(EphemeralEnvironmentPolicy.MaxTtlMinutes, defaultTtl);
            var candidateModel = new EnvironmentTemplateApiModel
            {
                ProjectId = project.ProjectId,
                ProjectName = project.ProjectName,
                Name = def.Name.Trim(),
                Description = def.Description,
                DefaultTier = string.IsNullOrWhiteSpace(def.DefaultTier) ? "ephemeral" : def.DefaultTier.Trim().ToLowerInvariant(),
                BaseEnvironmentId = baseEnvOutcome.Value,
                BaseEnvironmentName = def.BaseEnvironmentName,
                DefaultTtlMinutes = defaultTtl,
                MaxTtlMinutes = maxTtl,
                ProvisionComponentIds = provisionIds,
                ValidationComponentIds = validationIds,
                TierParameterOverridesJson = SerializeBlueprintOverridesToJson(def.GlobalParameterOverrides, def.TierParameterOverrides)
            };

            try
            {
                var validationError = await _blueprintStore.ValidateTemplateComponentsAndOverridesAsync(
                    project, candidateModel, user, cancellationToken);
                return validationError is not null
                    ? EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(validationError)
                    : EphemeralOutcome<EnvironmentTemplateApiModel>.Ok(candidateModel);
            }
            catch (ArgumentException ex)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(ex.Message);
            }
        }

        private EphemeralOutcome<int?> ResolveImportBaseEnvironment(string? baseEnvironmentName, ClaimsPrincipal user)
        {
            if (string.IsNullOrWhiteSpace(baseEnvironmentName))
            {
                return EphemeralOutcome<int?>.Ok(null);
            }

            var trimmed = baseEnvironmentName.Trim();
            var baseEnv = _environmentsPersistentSource.GetEnvironment(trimmed, user)
                ?? _environmentsPersistentSource.GetEnvironment(trimmed);
            if (baseEnv is null || baseEnv.EnvironmentId <= 0)
            {
                return EphemeralOutcome<int?>.BadRequest($"Base environment '{trimmed}' was not found.");
            }

            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, baseEnv.EnvironmentId);
            return baseEnvError is not null
                ? new EphemeralOutcome<int?>(baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage)
                : EphemeralOutcome<int?>.Ok(baseEnv.EnvironmentId);
        }

        private static bool TryResolveNamedComponents(
            string projectName,
            string kindLabel,
            IList<string>? componentNames,
            Dictionary<string, ComponentApiModel> componentByName,
            out List<int> ids,
            out string? error)
        {
            ids = new List<int>();
            error = null;
            foreach (var compName in componentNames ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(compName))
                {
                    continue;
                }

                if (!componentByName.TryGetValue(compName.Trim(), out var comp))
                {
                    error = $"{kindLabel} component '{compName}' was not found in project '{projectName}'.";
                    return false;
                }

                if (comp.IsEnabled == false)
                {
                    error = $"{kindLabel} component '{compName}' is disabled in project '{projectName}'.";
                    return false;
                }

                ids.Add(comp.ComponentId!.Value);
            }

            return true;
        }

        private EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel> PersistImportCandidates(
            ProjectApiModel project,
            List<EnvironmentTemplateApiModel> candidates,
            ClaimsPrincipal user)
        {
            var response = new EnvironmentBlueprintImportResponseApiModel();
            var username = _authorizer.GetUserFullDomainName(user);
            try
            {
                foreach (var candidate in candidates)
                {
                    var existing = _environmentTemplatesPersistentSource.GetTemplateByName(project.ProjectId, candidate.Name)
                        ?? _environmentTemplatesPersistentSource.GetTemplatesForProject(project.ProjectId)
                            ?.FirstOrDefault(t => string.Equals(t.Name, candidate.Name, StringComparison.OrdinalIgnoreCase));
                    if (existing is not null)
                    {
                        candidate.Id = existing.Id;
                        response.ImportedTemplates.Add(_environmentTemplatesPersistentSource.UpdateTemplate(candidate, username));
                        response.UpdatedCount++;
                    }
                    else
                    {
                        response.ImportedTemplates.Add(_environmentTemplatesPersistentSource.CreateTemplate(candidate, username));
                        response.CreatedCount++;
                    }
                }

                return EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>.Ok(response);
            }
            catch (ArgumentException ex)
            {
                return EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>.BadRequest(ex.Message);
            }
        }

        private Dictionary<int, ComponentApiModel> GetProjectComponentsById(int projectId) =>
            EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue)
                .DistinctBy(c => c.ComponentId!.Value)
                .ToDictionary(c => c.ComponentId!.Value);

        private string? ResolveExportBaseEnvironmentName(EnvironmentTemplateApiModel template, ClaimsPrincipal user)
        {
            if (!string.IsNullOrWhiteSpace(template.BaseEnvironmentName) || !template.BaseEnvironmentId.HasValue)
            {
                return template.BaseEnvironmentName;
            }

            var baseEnv = _environmentsPersistentSource.GetEnvironment(template.BaseEnvironmentId.Value, user)
                ?? _environmentsPersistentSource.GetEnvironment(template.BaseEnvironmentId.Value);
            return baseEnv?.EnvironmentName;
        }

        private static List<string> ResolveComponentNames(
            IList<int>? componentIds,
            IReadOnlyDictionary<int, ComponentApiModel> componentById)
        {
            var names = new List<string>();
            if (componentIds is null)
            {
                return names;
            }

            foreach (var id in componentIds)
            {
                if (componentById.TryGetValue(id, out var comp) && !string.IsNullOrWhiteSpace(comp.ComponentName))
                {
                    names.Add(comp.ComponentName);
                }
            }

            return names;
        }

        private string? TryPopulateBlueprintOverridesFromJson(
            EnvironmentTemplateApiModel template,
            EnvironmentBlueprintDefinitionApiModel target)
        {
            if (string.IsNullOrWhiteSpace(template.TierParameterOverridesJson))
            {
                return null;
            }

            try
            {
                using var doc = JsonDocument.Parse(template.TierParameterOverridesJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    _log.LogWarning(
                        "Blueprint '{TemplateName}' (ID {TemplateId}) has non-object TierParameterOverridesJson ({ValueKind}).",
                        template.Name,
                        template.Id,
                        doc.RootElement.ValueKind);
                    return $"Blueprint '{template.Name}' (ID {template.Id}) contains malformed TierParameterOverridesJson: root element must be a JSON object.";
                }

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        var tierMap = ReadTierOverrideMap(prop.Value);
                        if (tierMap.Count > 0)
                        {
                            target.TierParameterOverrides[prop.Name] = tierMap;
                        }
                    }
                    else if (EphemeralParameterResolver.ReadPrimitiveJsonValue(prop.Value) is { } val)
                    {
                        target.GlobalParameterOverrides[prop.Name] = val;
                    }
                }

                return null;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                _log.LogWarning(
                    ex,
                    "Blueprint '{TemplateName}' (ID {TemplateId}) contains malformed TierParameterOverridesJson and cannot be exported cleanly.",
                    template.Name,
                    template.Id);
                return $"Blueprint '{template.Name}' (ID {template.Id}) contains malformed TierParameterOverridesJson: {ex.Message}";
            }
        }

        private static Dictionary<string, string> ReadTierOverrideMap(JsonElement tierElement)
        {
            var tierMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var nested in tierElement.EnumerateObject())
            {
                var val = EphemeralParameterResolver.ReadPrimitiveJsonValue(nested.Value);
                if (val is not null)
                {
                    tierMap[nested.Name] = val;
                }
            }

            return tierMap;
        }
    }
}
