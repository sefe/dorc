using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralBlueprintStore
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

        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CloneTemplateAsync(
            int templateId,
            EnvironmentBlueprintCloneRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<string?> ValidateTemplateComponentsAndOverridesAsync(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralBlueprintStore : IEphemeralBlueprintStore
    {
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;

        public EphemeralBlueprintStore(
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            ITemplateCatalog templateCatalog,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver)
        {
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _templateCatalog = templateCatalog;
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

            return !_authorizer.CanAccessProject(user, project)
                ? EphemeralOutcome<EnvironmentTemplateApiModel>.Forbidden()
                : EphemeralOutcome<EnvironmentTemplateApiModel>.Ok(template);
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
                return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            return await ValidateAndPersistAsync(project, model, isUpdate: false, user, cancellationToken);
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
                return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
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
                return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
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
                TeardownComponentIds = existing.TeardownComponentIds?.ToList() ?? new List<int>(),
                TierParameterOverridesJson = existing.TierParameterOverridesJson
            };

            return await ValidateAndPersistAsync(project, cloneModel, isUpdate: false, user, cancellationToken);
        }

        public async Task<string?> ValidateTemplateComponentsAndOverridesAsync(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var overrideKeys = EphemeralParameterResolver.ExtractOverrideKeys(model.TierParameterOverridesJson);
            if (overrideKeys.Any(EphemeralParameterResolver.IsLikelySensitiveParameterName))
            {
                return EphemeralParameterResolver.SensitiveOverrideRejectedMessage;
            }

            if (model.TeardownComponentIds is { Count: > 0 })
            {
                model.TeardownComponentIds = model.TeardownComponentIds.Distinct().ToList();
            }

            var requestedIds = (model.ProvisionComponentIds ?? Array.Empty<int>())
                .Concat(model.ValidationComponentIds ?? Array.Empty<int>())
                .Concat(model.TeardownComponentIds ?? Array.Empty<int>())
                .Distinct()
                .ToList();
            if (requestedIds.Count == 0 && overrideKeys.Count == 0)
            {
                return null;
            }

            var projectComponents = _parameterResolver.GetProjectComponentsById(project.ProjectId);
            var idError = ValidateRequestedComponentIds(project.ProjectId, requestedIds, projectComponents);
            if (idError is not null)
            {
                return idError;
            }

            return overrideKeys.Count > 0
                ? await ValidateTemplateOverrideValuesAsync(project, model, projectComponents, overrideKeys, user, cancellationToken)
                : null;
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
                var validationError = await ValidateTemplateComponentsAndOverridesAsync(project, model, user, cancellationToken);
                if (validationError is not null)
                {
                    return EphemeralOutcome<EnvironmentTemplateApiModel>.BadRequest(validationError);
                }

                var username = _authorizer.GetUserFullDomainName(user);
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
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var explicitIds = (model.ProvisionComponentIds ?? Array.Empty<int>())
                .Concat(model.ValidationComponentIds ?? Array.Empty<int>())
                .Concat(model.TeardownComponentIds ?? Array.Empty<int>())
                .Distinct()
                .ToList();
            var componentsToInspect = (explicitIds.Count > 0
                ? explicitIds.Select(id => projectComponents[id])
                : projectComponents.Values).ToList();

            var hasPowerShellComponents = componentsToInspect.Any(
                c => c.ComponentType == ComponentType.PowerShell && c.IsEnabled != false);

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

            if (!hasPowerShellComponents)
            {
                var unknownOverride = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                    null,
                    overrideKeys.ToDictionary(k => k, _ => (string?)string.Empty, StringComparer.OrdinalIgnoreCase),
                    resolvedCatalogComponents);
                if (unknownOverride is not null)
                {
                    return $"Parameter override '{unknownOverride}' does not match any target component parameter.";
                }
            }

            return ValidateBlueprintParameterValuesAcrossTiers(
                project, model, projectComponents.Values, resolvedCatalogComponents, hasPowerShellComponents, user);
        }

        private string? ValidateBlueprintParameterValuesAcrossTiers(
            ProjectApiModel project,
            EnvironmentTemplateApiModel model,
            IEnumerable<ComponentApiModel> projectComponents,
            List<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents,
            bool hasPowerShellComponents,
            ClaimsPrincipal user)
        {
            var tiersToValidate = EphemeralParameterResolver.ExtractOverrideTierNames(model.TierParameterOverridesJson);
            var defaultTier = string.IsNullOrWhiteSpace(model.DefaultTier) ? "ephemeral" : model.DefaultTier.Trim();
            tiersToValidate.Add(defaultTier);
            var inheritedSharedHosts = _parameterResolver.CollectInheritedSharedHostNames(
                model.BaseEnvironmentId,
                projectComponents,
                user);

            foreach (var tier in tiersToValidate)
            {
                var merged = EphemeralParameterResolver.MergeParameterOverrides(model.TierParameterOverridesJson, null, tier);
                if (hasPowerShellComponents)
                {
                    var powerShellError = EphemeralParameterResolver.ValidatePowerShellOverrides(
                        merged, resolvedCatalogComponents, inheritedSharedHosts);
                    if (powerShellError is not null)
                    {
                        return powerShellError;
                    }
                }

                foreach (var (component, manifest) in resolvedCatalogComponents)
                {
                    var baseInputs = _parameterResolver.GetBaseEnvironmentParameterValues(
                        component.ComponentId!.Value,
                        model.BaseEnvironmentId,
                        user,
                        out _);
                    var preview = _parameterResolver.BuildComponentPreview(
                        component, manifest, "ephemeral-preview", project, tier, merged, baseInputs);
                    var validationError = _parameterResolver.ValidateResolvedComponentParameters(
                        component, manifest, preview.ResolvedParameters, inheritedSharedHosts);
                    if (validationError is not null)
                    {
                        return validationError;
                    }
                }
            }

            return null;
        }
    }
}
