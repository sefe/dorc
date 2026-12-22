using System.Security.Claims;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralBlueprintCodec
    {
        EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>> GetTemplates(int projectId, ClaimsPrincipal user);

        EphemeralOutcome<EnvironmentTemplateApiModel> GetTemplate(int templateId, ClaimsPrincipal user);

        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CreateTemplateAsync(
            EnvironmentTemplateApiModel? model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> UpdateTemplateAsync(
            int templateId,
            EnvironmentTemplateApiModel? model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        EphemeralOutcome<bool> DeleteTemplate(int templateId, ClaimsPrincipal user);

        EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel> ExportTemplate(int templateId, ClaimsPrincipal user);

        Task<EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>> ImportTemplatesAsync(
            EnvironmentBlueprintImportRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CloneTemplateAsync(
            int templateId,
            EnvironmentBlueprintCloneRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CaptureFromEnvironmentAsync(
            EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralBlueprintCodec : IEphemeralBlueprintCodec
    {
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;

        public EphemeralBlueprintCodec(
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            ITemplateCatalog templateCatalog,
            IClaimsPrincipalReader claimsPrincipalReader,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver)
        {
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _templateCatalog = templateCatalog;
            _claimsPrincipalReader = claimsPrincipalReader;
            _authorizer = authorizer;
            _parameterResolver = parameterResolver;
        }

        public EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>> GetTemplates(int projectId, ClaimsPrincipal user)
        {
            if (projectId <= 0)
            {
                return EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>>.BadRequest(
                    "projectId must be a positive integer.");
            }

            var project = _projectsPersistentSource.GetProject(projectId);
            if (project is null)
            {
                return EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>>.NotFound(
                    $"Project with ID {projectId} was not found.");
            }

            if (!_authorizer.CanAccessProject(user, project))
            {
                return EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>>.Forbidden();
            }

            return EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>>.Ok(
                _environmentTemplatesPersistentSource.GetTemplatesForProject(projectId));
        }

        public EphemeralOutcome<EnvironmentTemplateApiModel> GetTemplate(int templateId, ClaimsPrincipal user)
        {
            var template = _environmentTemplatesPersistentSource.GetTemplateById(templateId);
            if (template is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Environment template with ID {templateId} was not found.");
            }

            var project = _projectsPersistentSource.GetProject(template.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Project with ID {template.ProjectId} was not found.");
            }

            if (!_authorizer.CanAccessProject(user, project))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden();
            }

            return EphemeralOutcome<EnvironmentTemplateApiModel>.Ok(template);
        }

        public async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CreateTemplateAsync(
            EnvironmentTemplateApiModel? model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (model is null || model.ProjectId <= 0)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(
                    "A valid template with a positive ProjectId is required.");
            }

            var project = _projectsPersistentSource.GetProject(model.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Project with ID {model.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden();
            }

            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, model.BaseEnvironmentId);
            if (baseEnvError is not null)
            {
                return MapFailure<EnvironmentTemplateApiModel>(baseEnvError);
            }

            return await ValidateAndPersistAsync(
                project,
                model,
                isUpdate: false,
                user,
                cancellationToken);
        }

        public async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> UpdateTemplateAsync(
            int templateId,
            EnvironmentTemplateApiModel? model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (model is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest("Template payload is required.");
            }

            var existing = _environmentTemplatesPersistentSource.GetTemplateById(templateId);
            if (existing is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Environment template with ID {templateId} was not found.");
            }

            var project = _projectsPersistentSource.GetProject(existing.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Project with ID {existing.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden();
            }

            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, model.BaseEnvironmentId);
            if (baseEnvError is not null)
            {
                return MapFailure<EnvironmentTemplateApiModel>(baseEnvError);
            }

            model.Id = templateId;
            model.ProjectId = existing.ProjectId;
            return await ValidateAndPersistAsync(project, model, isUpdate: true, user, cancellationToken);
        }

        public EphemeralOutcome<bool> DeleteTemplate(int templateId, ClaimsPrincipal user)
        {
            var existing = _environmentTemplatesPersistentSource.GetTemplateById(templateId);
            if (existing is null)
            {
                return EphemeralOutcome<bool>.NotFound($"Environment template with ID {templateId} was not found.");
            }

            var project = _projectsPersistentSource.GetProject(existing.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<bool>.NotFound($"Project with ID {existing.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<bool>.Forbidden();
            }

            try
            {
                return EphemeralOutcome<bool>.Ok(_environmentTemplatesPersistentSource.DeleteTemplate(templateId));
            }
            catch (InvalidOperationException ex)
            {
                return EphemeralOutcome<bool>.Conflict(ex.Message);
            }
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
            var baseEnvName = ResolveExportBaseEnvironmentName(template, user);

            var definition = new EnvironmentBlueprintDefinitionApiModel
            {
                SchemaVersion = "1.0",
                ProjectName = !string.IsNullOrWhiteSpace(template.ProjectName) ? template.ProjectName : project.ProjectName,
                Name = template.Name,
                Description = template.Description,
                DefaultTier = string.IsNullOrWhiteSpace(template.DefaultTier) ? "ephemeral" : template.DefaultTier,
                BaseEnvironmentName = baseEnvName,
                DefaultTtlMinutes = template.DefaultTtlMinutes,
                MaxTtlMinutes = template.MaxTtlMinutes,
                ProvisionComponentNames = ResolveComponentNames(template.ProvisionComponentIds, componentById),
                ValidationComponentNames = ResolveComponentNames(template.ValidationComponentIds, componentById)
            };

            PopulateBlueprintOverridesFromJson(template.TierParameterOverridesJson, definition);
            return EphemeralOutcome<EnvironmentBlueprintDefinitionApiModel>.Ok(definition);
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
                return MapFailure<EnvironmentBlueprintImportResponseApiModel, ProjectApiModel>(projectOutcome);
            }

            var project = projectOutcome.Value!;
            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentBlueprintImportResponseApiModel>.Forbidden();
            }

            var candidatesOutcome = await BuildImportCandidatesAsync(project, request.Blueprints, user, cancellationToken);
            if (candidatesOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return MapFailure<EnvironmentBlueprintImportResponseApiModel, List<EnvironmentTemplateApiModel>>(candidatesOutcome);
            }

            return PersistImportCandidates(project, candidatesOutcome.Value!, user);
        }

        public async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CloneTemplateAsync(
            int templateId,
            EnvironmentBlueprintCloneRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var existing = _environmentTemplatesPersistentSource.GetTemplateById(templateId);
            if (existing is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Environment template with ID {templateId} was not found.");
            }

            var project = _projectsPersistentSource.GetProject(existing.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Project with ID {existing.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden();
            }

            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, existing.BaseEnvironmentId);
            if (baseEnvError is not null)
            {
                return MapFailure<EnvironmentTemplateApiModel>(baseEnvError);
            }

            var cloneModel = new EnvironmentTemplateApiModel
            {
                ProjectId = existing.ProjectId,
                ProjectName = project.ProjectName,
                Name = !string.IsNullOrWhiteSpace(request?.NewName) ? request.NewName.Trim() : $"{existing.Name} (Copy)",
                Description = request?.Description is not null ? request.Description : existing.Description,
                DefaultTier = existing.DefaultTier,
                BaseEnvironmentId = existing.BaseEnvironmentId,
                BaseEnvironmentName = existing.BaseEnvironmentName,
                DefaultTtlMinutes = existing.DefaultTtlMinutes,
                MaxTtlMinutes = existing.MaxTtlMinutes,
                ProvisionComponentIds = existing.ProvisionComponentIds?.ToList() ?? new List<int>(),
                ValidationComponentIds = existing.ValidationComponentIds?.ToList() ?? new List<int>(),
                TierParameterOverridesJson = existing.TierParameterOverridesJson
            };

            return await ValidateAndPersistAsync(project, cloneModel, isUpdate: false, user, cancellationToken);
        }

        public async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CaptureFromEnvironmentAsync(
            EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request is null || request.ProjectId <= 0 || request.BaseEnvironmentId <= 0 || string.IsNullOrWhiteSpace(request.Name))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(
                    "ProjectId, BaseEnvironmentId, and a non-empty Name are required.");
            }

            var project = _projectsPersistentSource.GetProject(request.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.NotFound(
                    $"Project with ID {request.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden();
            }

            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, request.BaseEnvironmentId);
            if (baseEnvError is not null)
            {
                return MapFailure<EnvironmentTemplateApiModel>(baseEnvError);
            }

            var defaultTier = string.IsNullOrWhiteSpace(request.DefaultTier)
                ? "ephemeral"
                : request.DefaultTier.Trim().ToLowerInvariant();
            var catalogComponents = GetEnabledLeafCatalogComponents(project.ProjectId);
            var overridesJson = request.IncludeBaseEnvironmentSavedInputsAsOverrides && catalogComponents.Count > 0
                ? await CaptureBaseEnvironmentOverridesAsync(project, request.BaseEnvironmentId, defaultTier, catalogComponents, cancellationToken)
                : null;

            var defaultTtl = request.DefaultTtlMinutes > 0
                ? request.DefaultTtlMinutes
                : EphemeralEnvironmentPolicy.DefaultTtlMinutes;
            var maxTtl = request.MaxTtlMinutes > 0
                ? request.MaxTtlMinutes
                : Math.Max(EphemeralEnvironmentPolicy.MaxTtlMinutes, defaultTtl);

            var captureModel = new EnvironmentTemplateApiModel
            {
                ProjectId = project.ProjectId,
                ProjectName = project.ProjectName,
                Name = request.Name.Trim(),
                Description = request.Description,
                DefaultTier = defaultTier,
                BaseEnvironmentId = request.BaseEnvironmentId,
                DefaultTtlMinutes = defaultTtl,
                MaxTtlMinutes = maxTtl,
                ProvisionComponentIds = catalogComponents.Select(c => c.ComponentId!.Value).ToList(),
                ValidationComponentIds = new List<int>(),
                TierParameterOverridesJson = overridesJson
            };

            return await ValidateAndPersistAsync(project, captureModel, isUpdate: false, user, cancellationToken);
        }

        private async Task<EphemeralOutcome<EnvironmentTemplateApiModel>> ValidateAndPersistAsync(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            bool isUpdate,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            try
            {
                var validationError = await ValidateTemplateComponentsAndOverridesAsync(project, model, cancellationToken);
                if (validationError is not null)
                {
                    return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(validationError);
                }

                var username = _claimsPrincipalReader.GetUserFullDomainName(user);
                var saved = isUpdate
                    ? _environmentTemplatesPersistentSource.UpdateTemplate(model, username)
                    : _environmentTemplatesPersistentSource.CreateTemplate(model, username);
                return EphemeralOutcome<EnvironmentTemplateApiModel>.Ok(saved);
            }
            catch (ArgumentException ex)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(ex.Message);
            }
        }

        private async Task<string?> ValidateTemplateComponentsAndOverridesAsync(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            CancellationToken cancellationToken)
        {
            var overrideKeys = EphemeralParameterResolver.ExtractOverrideKeys(model.TierParameterOverridesJson);
            if (overrideKeys.Any(EphemeralParameterResolver.IsLikelySensitiveParameterName))
            {
                return EphemeralParameterResolver.SensitiveOverrideRejectedMessage;
            }

            var requestedIds = (model.ProvisionComponentIds ?? Array.Empty<int>())
                .Concat(model.ValidationComponentIds ?? Array.Empty<int>())
                .Distinct()
                .ToList();
            if (requestedIds.Count == 0 && overrideKeys.Count == 0)
            {
                return null;
            }

            var projectComponents = GetProjectComponentsById(project.ProjectId);
            var idError = ValidateRequestedComponentIds(project.ProjectId, requestedIds, projectComponents);
            if (idError is not null)
            {
                return idError;
            }

            return overrideKeys.Count > 0
                ? await ValidateTemplateOverrideValuesAsync(project, model, projectComponents, overrideKeys, cancellationToken)
                : null;
        }

        private static string? ValidateRequestedComponentIds(
            int projectId,
            List<int> requestedIds,
            Dictionary<int, ComponentApiModel> projectComponents)
        {
            if (requestedIds.Count == 0)
            {
                return null;
            }

            var unknownIds = requestedIds.Where(id => !projectComponents.ContainsKey(id)).ToList();
            if (unknownIds.Count > 0)
            {
                return $"Unknown component IDs for project {projectId}: {string.Join(", ", unknownIds)}.";
            }

            var disabledIds = requestedIds.Where(id => projectComponents[id].IsEnabled == false).ToList();
            return disabledIds.Count > 0
                ? $"Disabled component IDs cannot be used in environment templates: {string.Join(", ", disabledIds)}."
                : null;
        }

        private async Task<string?> ValidateTemplateOverrideValuesAsync(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            Dictionary<int, ComponentApiModel> projectComponents,
            HashSet<string> overrideKeys,
            CancellationToken cancellationToken)
        {
            var componentsToInspect = model.ProvisionComponentIds is { Count: > 0 }
                ? model.ProvisionComponentIds
                    .Concat(model.ValidationComponentIds ?? Array.Empty<int>())
                    .Distinct()
                    .Select(id => projectComponents[id])
                : projectComponents.Values;

            var resolvedCatalogComponents = new List<(ComponentApiModel Component, TerraformTemplateManifest Manifest)>();
            foreach (var component in componentsToInspect.Where(EphemeralParameterResolver.IsCatalogTerraformComponent))
            {
                var manifest = await _templateCatalog.GetAsync(
                    component.TerraformTemplateName, component.TerraformTemplateVersion, cancellationToken);
                if (manifest is null)
                {
                    return $"Catalog template manifest '{component.TerraformTemplateName}@{component.TerraformTemplateVersion}' could not be resolved to validate parameter overrides.";
                }

                if (manifest.Parameters.Any(p => p.Sensitive && overrideKeys.Any(k =>
                    EphemeralParameterResolver.DoesOverrideKeyTargetParameter(k, component.ComponentName, p.Name))))
                {
                    return EphemeralParameterResolver.SensitiveOverrideRejectedMessage;
                }

                resolvedCatalogComponents.Add((component, manifest));
            }

            var unknownOverride = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                null,
                overrideKeys.ToDictionary(k => k, _ => (string?)string.Empty, StringComparer.OrdinalIgnoreCase),
                resolvedCatalogComponents);
            if (unknownOverride is not null)
            {
                return $"Parameter override '{unknownOverride}' does not match any target component parameter.";
            }

            return ValidateBlueprintParameterValuesAcrossTiers(project, model, resolvedCatalogComponents);
        }

        private string? ValidateBlueprintParameterValuesAcrossTiers(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            List<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents)
        {
            var tiersToValidate = EphemeralParameterResolver.ExtractOverrideTierNames(model.TierParameterOverridesJson);
            var defaultTier = string.IsNullOrWhiteSpace(model.DefaultTier) ? "ephemeral" : model.DefaultTier.Trim();
            tiersToValidate.Add(defaultTier);

            foreach (var tier in tiersToValidate)
            {
                var merged = EphemeralParameterResolver.MergeParameterOverrides(model.TierParameterOverridesJson, null, tier);
                foreach (var (component, manifest) in resolvedCatalogComponents)
                {
                    var preview = _parameterResolver.BuildComponentPreview(
                        component, manifest, "ephemeral-preview", project, tier, merged);
                    var validationError = _parameterResolver.ValidateResolvedComponentParameters(
                        component, manifest, preview.ResolvedParameters);
                    if (validationError is not null)
                    {
                        return validationError;
                    }
                }
            }

            return null;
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
                    return MapFailure<List<EnvironmentTemplateApiModel>, EnvironmentTemplateApiModel>(candidateOutcome);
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
                return MapFailure<EnvironmentTemplateApiModel, int?>(baseEnvOutcome);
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
                var validationError = await ValidateTemplateComponentsAndOverridesAsync(project, candidateModel, cancellationToken);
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
                ? MapFailure<int?>(baseEnvError)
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
            var username = _claimsPrincipalReader.GetUserFullDomainName(user);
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

        private async Task<string?> CaptureBaseEnvironmentOverridesAsync(
            ProjectApiModel project,
            int baseEnvironmentId,
            string defaultTier,
            List<ComponentApiModel> catalogComponents,
            CancellationToken cancellationToken)
        {
            var tierOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var comp in catalogComponents)
            {
                await CaptureComponentSavedInputsAsync(project, comp, baseEnvironmentId, defaultTier, tierOverrides, cancellationToken);
            }

            return tierOverrides.Count > 0
                ? SerializeBlueprintOverridesToJson(
                    null,
                    new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [defaultTier] = tierOverrides
                    })
                : null;
        }

        private async Task CaptureComponentSavedInputsAsync(
            ProjectApiModel project,
            ComponentApiModel comp,
            int baseEnvironmentId,
            string defaultTier,
            Dictionary<string, string> tierOverrides,
            CancellationToken cancellationToken)
        {
            var savedInputs = _requestsPersistentSource.GetCatalogEnvironmentInputs(comp.ComponentId!.Value, baseEnvironmentId);
            if (savedInputs is null || string.IsNullOrWhiteSpace(savedInputs.InputsJson))
            {
                return;
            }

            Dictionary<string, string?>? deserialized;
            try
            {
                deserialized = JsonSerializer.Deserialize<Dictionary<string, string?>>(savedInputs.InputsJson);
            }
            catch (JsonException)
            {
                return;
            }

            if (deserialized is not { Count: > 0 })
            {
                return;
            }

            var manifest = await _templateCatalog.GetAsync(
                comp.TerraformTemplateName, comp.TerraformTemplateVersion, cancellationToken);
            if (manifest is null)
            {
                return;
            }

            var manifestParamsByName = manifest.Parameters.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            var effectiveContext = new CatalogInputSuggestions.Context(
                "ephemeral-capture",
                EnvironmentIsProd: false,
                project.BusinessVertical,
                project.ApplicationCode,
                IsEphemeral: true,
                ExplicitTierOverride: defaultTier,
                ModuleName: manifest.Name,
                ComponentName: comp.ComponentName);

            foreach (var kvp in deserialized)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value is null ||
                    !manifestParamsByName.TryGetValue(kvp.Key, out var paramDef))
                {
                    continue;
                }

                if (paramDef.Sensitive ||
                    EphemeralParameterResolver.IsLikelySensitiveParameterName(paramDef.Name) ||
                    TierSizingProfileResolver.IsTerminationProtectionParameter(paramDef.Name) ||
                    EphemeralParameterResolver.IsTierOrEnvironmentSpecificSuggestion(paramDef, effectiveContext))
                {
                    continue;
                }

                tierOverrides[$"{comp.ComponentName}:{paramDef.Name}"] = kvp.Value;
            }
        }

        private Dictionary<int, ComponentApiModel> GetProjectComponentsById(int projectId) =>
            EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue)
                .DistinctBy(c => c.ComponentId!.Value)
                .ToDictionary(c => c.ComponentId!.Value);

        private List<ComponentApiModel> GetEnabledLeafCatalogComponents(int projectId) =>
            EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue && c.IsEnabled != false &&
                            EphemeralParameterResolver.IsLeafTerraformComponent(c) &&
                            EphemeralParameterResolver.IsCatalogTerraformComponent(c))
                .DistinctBy(c => c.ComponentId!.Value)
                .ToList();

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

        private static void PopulateBlueprintOverridesFromJson(
            string? templateOverridesJson,
            EnvironmentBlueprintDefinitionApiModel target)
        {
            if (string.IsNullOrWhiteSpace(templateOverridesJson))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(templateOverridesJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return;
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
            }
            catch (JsonException)
            {
                // Ignore malformed JSON on export; health check surfaces it.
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

        private static string? SerializeBlueprintOverridesToJson(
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

        private static EphemeralOutcome<TTarget> MapFailure<TTarget, TSource>(EphemeralOutcome<TSource> source) =>
            new(source.Kind, ErrorMessage: source.ErrorMessage);

        private static EphemeralOutcome<TTarget> MapFailure<TTarget>(EphemeralOutcome<bool> source) =>
            new(source.Kind, ErrorMessage: source.ErrorMessage);
    }
}
