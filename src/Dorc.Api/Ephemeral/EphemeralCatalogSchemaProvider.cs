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
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;
        private readonly IEphemeralProvisionPlanBuilder _planBuilder;
        private readonly IEphemeralBlueprintCapture _blueprintCapture;

        public EphemeralCatalogSchemaProvider(
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            ITemplateCatalog templateCatalog,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver,
            IEphemeralProvisionPlanBuilder planBuilder,
            IEphemeralBlueprintCapture blueprintCapture)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _templateCatalog = templateCatalog;
            _authorizer = authorizer;
            _parameterResolver = parameterResolver;
            _planBuilder = planBuilder;
            _blueprintCapture = blueprintCapture;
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

            var templates = _environmentTemplatesPersistentSource.GetTemplatesForProject(project.ProjectId)
                ?? Array.Empty<EnvironmentTemplateApiModel>();
            response.TemplateHealth.AddRange(
                _blueprintCapture.EvaluateTemplateHealth(project, templates, allComponents, manifestByComponentId, user));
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

            var templateOutcome = _planBuilder.ResolveProjectTemplate(request.ProjectId, request.TemplateId);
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

        private async Task<EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>> BuildTierPreviewResponseAsync(
            EphemeralEnvironmentTierPreviewRequestApiModel request,
            ProjectApiModel project,
            EnvironmentTemplateApiModel? template,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (!EphemeralParameterResolver.TryResolveNonProdTier(request.EnvironmentTier, template, out var resolvedTier, out var tierError))
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(tierError);
            }

            var overridesOutcome = _planBuilder.MergeAndValidateOverrides(template, request.ParameterOverrides, resolvedTier);
            if (overridesOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>(
                    overridesOutcome.Kind, ErrorMessage: overridesOutcome.ErrorMessage);
            }

            var baseEnvironmentId = EphemeralParameterResolver.ResolveEffectiveBaseEnvironmentId(request.BaseEnvironmentId, template);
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

            var preparedOutcome = await _planBuilder.PrepareCatalogInputsAsync(
                project, envName, resolvedTier, baseEnvironmentId, overridesOutcome.Value!, targetComponents, user, cancellationToken);
            if (preparedOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>(
                    preparedOutcome.Kind, ErrorMessage: preparedOutcome.ErrorMessage);
            }

            var prepared = preparedOutcome.Value!;
            var unknownOverride = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                request.ParameterOverrides,
                overridesOutcome.Value!.MergedOverrides,
                prepared.Select(x => (x.Component, x.Manifest)).ToList());
            if (unknownOverride is not null)
            {
                return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.BadRequest(
                    $"Parameter override '{unknownOverride}' does not match any target component parameter.");
            }

            var response = new EphemeralEnvironmentTierPreviewResponseApiModel
            {
                EnvironmentTier = resolvedTier,
                IsEphemeral = true
            };
            foreach (var item in prepared)
            {
                item.Preview.ResolvedParameters = EphemeralParameterResolver.RedactSensitiveParameters(
                    item.Manifest, item.Preview.ResolvedParameters);
                response.ComponentPreviews.Add(item.Preview);
            }

            return EphemeralOutcome<EphemeralEnvironmentTierPreviewResponseApiModel>.Ok(response);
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
    }
}
