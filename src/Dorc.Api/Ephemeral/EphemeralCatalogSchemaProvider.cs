using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralCatalogSchemaProvider
    {
        Task<EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>> GetSchemaContextAsync(
            int projectId,
            int? baseEnvironmentId,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>> PreviewTierParametersAsync(
            EphemeralEnvironmentTierPreviewRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralCatalogSchemaProvider : IEphemeralCatalogSchemaProvider
    {
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;

        public EphemeralCatalogSchemaProvider(
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            ITemplateCatalog templateCatalog,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _templateCatalog = templateCatalog;
            _authorizer = authorizer;
            _parameterResolver = parameterResolver;
        }

        public async Task<EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>> GetSchemaContextAsync(
            int projectId,
            int? baseEnvironmentId,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (projectId <= 0)
            {
                return EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>.BadRequest(
                    "projectId must be a positive integer.");
            }

            var project = _projectsPersistentSource.GetProject(projectId);
            if (project is null)
            {
                return EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>.NotFound(
                    $"Project with ID {projectId} was not found.");
            }

            if (!_authorizer.CanAccessProject(user, project))
            {
                return EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>.Forbidden();
            }

            var effectiveBaseEnvId = baseEnvironmentId is > 0 ? baseEnvironmentId : null;
            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, effectiveBaseEnvId);
            if (baseEnvError is not null)
            {
                return new EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            var allComponents = EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue)
                .DistinctBy(c => c.ComponentId!.Value)
                .ToList();

            var manifestByComponentId = new Dictionary<int, TerraformTemplateManifest?>();
            var response = new EnvironmentBlueprintSchemaContextApiModel
            {
                ProjectId = project.ProjectId,
                ProjectName = project.ProjectName,
                BaseEnvironmentId = effectiveBaseEnvId,
                SupportedTiers = EphemeralParameterResolver.OrderedNonProdTiers.ToList()
            };

            foreach (var component in allComponents)
            {
                var schema = await BuildComponentSchemaAsync(
                    component, project, effectiveBaseEnvId, user, manifestByComponentId, cancellationToken);
                response.Components.Add(schema);
            }

            PopulateTemplateHealth(project, allComponents, manifestByComponentId, user, response);
            return EphemeralOutcome<EnvironmentBlueprintSchemaContextApiModel>.Ok(response);
        }

        public async Task<EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>> PreviewTierParametersAsync(
            EphemeralEnvironmentTierPreviewRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request is null || request.ProjectId <= 0)
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                    "ProjectId must be a positive integer.");
            }

            var project = _projectsPersistentSource.GetProject(request.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.NotFound(
                    $"Project with ID {request.ProjectId} was not found.");
            }

            if (!_authorizer.CanAccessProject(user, project))
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.Forbidden();
            }

            var templateOutcome = ResolveTemplateForPreview(request);
            if (templateOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>(
                    templateOutcome.Kind, ErrorMessage: templateOutcome.ErrorMessage);
            }

            return await BuildTierPreviewResponseAsync(request, project, templateOutcome.Value, user, cancellationToken);
        }

        private async Task<EnvironmentBlueprintComponentSchemaApiModel> BuildComponentSchemaAsync(
            ComponentApiModel component,
            ProjectApiModel project,
            int? effectiveBaseEnvId,
            ClaimsPrincipal user,
            Dictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            CancellationToken cancellationToken)
        {
            var componentId = component.ComponentId!.Value;
            var isCatalog = EphemeralParameterResolver.IsCatalogTerraformComponent(component);
            var schema = new EnvironmentBlueprintComponentSchemaApiModel
            {
                ComponentId = componentId,
                ComponentName = component.ComponentName,
                ComponentType = component.ComponentType.ToString(),
                IsEnabled = component.IsEnabled != false,
                IsCatalogTerraform = isCatalog,
                TerraformTemplateName = component.TerraformTemplateName,
                TerraformTemplateVersion = component.TerraformTemplateVersion,
                ManifestResolved = false
            };

            if (!isCatalog)
            {
                return schema;
            }

            var manifest = await _templateCatalog.GetAsync(
                component.TerraformTemplateName,
                component.TerraformTemplateVersion,
                cancellationToken);
            manifestByComponentId[componentId] = manifest;
            if (manifest is null)
            {
                return schema;
            }

            schema.ManifestResolved = true;
            var baseInputs = _parameterResolver.GetBaseEnvironmentParameterValues(
                componentId, effectiveBaseEnvId, user, out _);
            var tierPreviews = BuildAllTierPreviews(component, manifest, project, baseInputs);

            foreach (var parameter in manifest.Parameters)
            {
                schema.Parameters.Add(BuildParameterSchema(parameter, effectiveBaseEnvId, baseInputs, tierPreviews));
            }

            return schema;
        }

        private Dictionary<string, EphemeralComponentParameterPreviewApiModel> BuildAllTierPreviews(
            ComponentApiModel component,
            TerraformTemplateManifest manifest,
            ProjectApiModel project,
            IReadOnlyDictionary<string, string?> baseInputs)
        {
            var emptyOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var tierPreviews = new Dictionary<string, EphemeralComponentParameterPreviewApiModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var tier in EphemeralParameterResolver.OrderedNonProdTiers)
            {
                tierPreviews[tier] = _parameterResolver.BuildComponentPreview(
                    component, manifest, "ephemeral-preview", project, tier, emptyOverrides, baseInputs);
            }

            return tierPreviews;
        }

        private static EnvironmentBlueprintParameterSchemaApiModel BuildParameterSchema(
            TerraformTemplateParameter parameter,
            int? effectiveBaseEnvId,
            IReadOnlyDictionary<string, string?> baseInputs,
            IReadOnlyDictionary<string, EphemeralComponentParameterPreviewApiModel> tierPreviews)
        {
            var isSensitive = parameter.Sensitive || EphemeralParameterResolver.IsLikelySensitiveParameterName(parameter.Name);
            string? baseEnvValue = null;
            if (effectiveBaseEnvId.HasValue &&
                baseInputs.TryGetValue(parameter.Name, out var rawBaseValue) &&
                rawBaseValue is not null)
            {
                baseEnvValue = isSensitive ? "***REDACTED***" : rawBaseValue;
            }

            var tierSuggestedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tier in EphemeralParameterResolver.OrderedNonProdTiers)
            {
                if (tierPreviews[tier].ResolvedParameters.TryGetValue(parameter.Name, out var resolvedValue) &&
                    resolvedValue is not null)
                {
                    tierSuggestedValues[tier] = isSensitive ? "***REDACTED***" : resolvedValue;
                }
            }

            return new EnvironmentBlueprintParameterSchemaApiModel
            {
                Name = parameter.Name,
                Type = parameter.Type.ToString().ToLowerInvariant(),
                Description = parameter.Description ?? string.Empty,
                Required = parameter.Required,
                Sensitive = isSensitive,
                IsLockedSafetyInvariant = TierSizingProfileResolver.IsTerminationProtectionParameter(parameter.Name),
                DefaultValue = isSensitive && parameter.Default is not null ? "***REDACTED***" : parameter.Default,
                BaseEnvironmentValue = baseEnvValue,
                AllowedValues = parameter.AllowedValues?.ToList() ?? new List<string>(),
                TierSuggestedValues = tierSuggestedValues
            };
        }

        private void PopulateTemplateHealth(
            ProjectApiModel project,
            List<ComponentApiModel> allComponents,
            Dictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            ClaimsPrincipal user,
            EnvironmentBlueprintSchemaContextApiModel response)
        {
            var componentById = allComponents.ToDictionary(c => c.ComponentId!.Value);
            var templates = _environmentTemplatesPersistentSource.GetTemplatesForProject(project.ProjectId)
                ?? Array.Empty<EnvironmentTemplateApiModel>();

            foreach (var template in templates)
            {
                var warnings = EvaluateTemplateHealthWarnings(project, template, componentById, manifestByComponentId, user);
                response.TemplateHealth.Add(new EnvironmentBlueprintHealthStatusApiModel
                {
                    TemplateId = template.Id,
                    TemplateName = template.Name,
                    IsHealthy = warnings.Count == 0,
                    Warnings = warnings
                });
            }
        }

        private List<string> EvaluateTemplateHealthWarnings(
            ProjectApiModel project,
            EnvironmentTemplateApiModel template,
            Dictionary<int, ComponentApiModel> componentById,
            Dictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            ClaimsPrincipal user)
        {
            var warnings = new List<string>();
            var referencedIds = (template.ProvisionComponentIds ?? Array.Empty<int>())
                .Concat(template.ValidationComponentIds ?? Array.Empty<int>())
                .Distinct();

            foreach (var compId in referencedIds)
            {
                CheckReferencedComponentHealth(project.ProjectName, compId, componentById, manifestByComponentId, warnings);
            }

            CheckBaseEnvironmentHealth(template.BaseEnvironmentId, user, warnings);
            CheckOverridesJsonHealth(template.TierParameterOverridesJson, warnings);
            return warnings;
        }

        private static void CheckReferencedComponentHealth(
            string projectName,
            int compId,
            Dictionary<int, ComponentApiModel> componentById,
            Dictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            List<string> warnings)
        {
            if (!componentById.TryGetValue(compId, out var comp))
            {
                warnings.Add($"Component ID {compId} is missing from project '{projectName}'.");
                return;
            }

            if (comp.IsEnabled == false)
            {
                warnings.Add($"Component '{comp.ComponentName}' (ID {compId}) is disabled.");
            }

            if (EphemeralParameterResolver.IsCatalogTerraformComponent(comp) &&
                manifestByComponentId.TryGetValue(compId, out var resolvedManifest) &&
                resolvedManifest is null)
            {
                warnings.Add($"Catalog manifest '{comp.TerraformTemplateName}@{comp.TerraformTemplateVersion}' for component '{comp.ComponentName}' could not be resolved.");
            }
        }

        private void CheckBaseEnvironmentHealth(int? baseEnvironmentId, ClaimsPrincipal user, List<string> warnings)
        {
            if (!baseEnvironmentId.HasValue)
            {
                return;
            }

            var baseEnv = _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value, user)
                ?? _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value);
            if (baseEnv is null)
            {
                warnings.Add($"Base environment (ID {baseEnvironmentId.Value}) no longer exists.");
            }
            else if (baseEnv.EnvironmentIsProd || baseEnv.IsEphemeral)
            {
                warnings.Add($"Base environment '{baseEnv.EnvironmentName}' cannot be a production or ephemeral environment.");
            }
        }

        private static void CheckOverridesJsonHealth(string? overridesJson, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(overridesJson))
            {
                return;
            }

            try
            {
                _ = EphemeralParameterResolver.ExtractOverrideKeys(overridesJson);
            }
            catch (ArgumentException)
            {
                warnings.Add("TierParameterOverridesJson is not valid JSON.");
            }
        }

        private EphemeralOutcome<EnvironmentTemplateApiModel?> ResolveTemplateForPreview(
            EphemeralEnvironmentTierPreviewRequestApiModel request)
        {
            if (!request.TemplateId.HasValue)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel?>.Ok(null);
            }

            var template = _environmentTemplatesPersistentSource.GetTemplateById(request.TemplateId.Value);
            if (template is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel?>.NotFound(
                    $"Environment template with ID {request.TemplateId.Value} was not found.");
            }

            if (template.ProjectId != request.ProjectId)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel?>.BadRequest(
                    "Template does not belong to the specified project.");
            }

            return EphemeralOutcome<EnvironmentTemplateApiModel?>.Ok(template);
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>> BuildTierPreviewResponseAsync(
            EphemeralEnvironmentTierPreviewRequestApiModel request,
            ProjectApiModel project,
            EnvironmentTemplateApiModel? template,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (!_parameterResolver.TryResolveNonProdTier(request.EnvironmentTier, template, out var resolvedTier, out var tierError))
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(tierError);
            }

            Dictionary<string, string?> mergedOverrides;
            HashSet<string> templateOverrideKeys;
            try
            {
                mergedOverrides = EphemeralParameterResolver.MergeParameterOverrides(
                    template?.TierParameterOverridesJson, request.ParameterOverrides, resolvedTier);
                templateOverrideKeys = EphemeralParameterResolver.ExtractOverrideKeys(template?.TierParameterOverridesJson);
            }
            catch (ArgumentException ex)
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(ex.Message);
            }

            if (templateOverrideKeys.Any(EphemeralParameterResolver.IsLikelySensitiveParameterName))
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                    EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
            }

            var baseEnvironmentId = _parameterResolver.ResolveEffectiveBaseEnvironmentId(request.BaseEnvironmentId, template);
            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, baseEnvironmentId);
            if (baseEnvError is not null)
            {
                return new EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            var envName = string.IsNullOrWhiteSpace(request.EnvironmentName)
                ? "ephemeral-preview"
                : request.EnvironmentName.Trim().ReplaceLineEndings(string.Empty);
            var targetComponents = ResolvePreviewTargetComponents(project.ProjectId, template);

            return await EvaluateComponentPreviewsAsync(
                project, envName, resolvedTier, baseEnvironmentId, request.ParameterOverrides,
                mergedOverrides, templateOverrideKeys, targetComponents, user, cancellationToken);
        }

        private List<ComponentApiModel> ResolvePreviewTargetComponents(int projectId, EnvironmentTemplateApiModel? template)
        {
            var targetComponents = _parameterResolver.GetTargetComponents(
                projectId, template?.ProvisionComponentIds, allowFallbackWhenEmpty: template is null);
            if (template?.ValidationComponentIds is { Count: > 0 })
            {
                targetComponents = targetComponents
                    .Concat(_parameterResolver.GetTargetComponents(
                        projectId, template.ValidationComponentIds, allowFallbackWhenEmpty: false))
                    .DistinctBy(c => c.ComponentId)
                    .ToList();
            }

            return targetComponents;
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>> EvaluateComponentPreviewsAsync(
            ProjectApiModel project,
            string envName,
            string resolvedTier,
            int? baseEnvironmentId,
            IDictionary<string, string>? requestOverrides,
            Dictionary<string, string?> mergedOverrides,
            HashSet<string> templateOverrideKeys,
            List<ComponentApiModel> targetComponents,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var response = new EphemeralEnvironmentTierPreviewResponseApiModel
            {
                EnvironmentTier = resolvedTier,
                IsEphemeral = true
            };
            var resolvedCatalogComponents = new List<(ComponentApiModel Component, TerraformTemplateManifest Manifest)>();

            foreach (var component in targetComponents.Where(EphemeralParameterResolver.IsCatalogTerraformComponent))
            {
                var manifest = await _templateCatalog.GetAsync(
                    component.TerraformTemplateName, component.TerraformTemplateVersion, cancellationToken);
                if (manifest is null)
                {
                    if (mergedOverrides.Count > 0)
                    {
                        return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                            $"Catalog template manifest '{component.TerraformTemplateName}@{component.TerraformTemplateVersion}' could not be resolved to validate parameter overrides.");
                    }

                    continue;
                }

                if (manifest.Parameters.Any(p => p.Sensitive && templateOverrideKeys.Any(k =>
                    EphemeralParameterResolver.DoesOverrideKeyTargetParameter(k, component.ComponentName, p.Name))))
                {
                    return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                        EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
                }

                resolvedCatalogComponents.Add((component, manifest));
                var baseInputs = _parameterResolver.GetBaseEnvironmentParameterValues(
                    component.ComponentId!.Value, baseEnvironmentId, user, out _);
                var preview = _parameterResolver.BuildComponentPreview(
                    component, manifest, envName, project, resolvedTier, mergedOverrides, baseInputs);
                var validationError = _parameterResolver.ValidateResolvedComponentParameters(
                    component, manifest, preview.ResolvedParameters);
                if (validationError is not null)
                {
                    return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(validationError);
                }

                preview.ResolvedParameters = EphemeralParameterResolver.RedactSensitiveParameters(manifest, preview.ResolvedParameters);
                response.ComponentPreviews.Add(preview);
            }

            var unknownOverride = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                requestOverrides, mergedOverrides, resolvedCatalogComponents);
            if (unknownOverride is not null)
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                    $"Parameter override '{unknownOverride}' does not match any target component parameter.");
            }

            return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.Ok(response);
        }
    }
}
