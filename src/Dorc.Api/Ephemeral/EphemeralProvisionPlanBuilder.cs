using System.Security.Claims;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public sealed record ValidatedOverrides(
        Dictionary<string, string?> MergedOverrides,
        HashSet<string> TemplateOverrideKeys);

    public sealed record PreparedCatalogInput(
        ComponentApiModel Component,
        TerraformTemplateManifest Manifest,
        EphemeralComponentParameterPreviewApiModel Preview,
        HashSet<string> DorcPropertyOnlyKeys);

    public sealed record EphemeralProvisionPlan(
        EphemeralEnvironmentProvisionRequestApiModel Request,
        ProjectApiModel Project,
        EnvironmentTemplateApiModel? Template,
        string EnvironmentName,
        string ResolvedTier,
        int? BaseEnvironmentId,
        int TtlMinutes,
        List<ComponentApiModel> ProvisionComponents,
        List<ComponentApiModel> ValidationComponents,
        List<PreparedCatalogInput> CatalogInputs,
        IReadOnlyCollection<string> InheritedSharedHostNames,
        IReadOnlyDictionary<string, string?>? MergedOverrides = null,
        IReadOnlyList<ComponentApiModel>? TeardownComponents = null);

    public interface IEphemeralProvisionPlanBuilder
    {
        EphemeralOutcome<EnvironmentTemplateApiModel?> ResolveProjectTemplate(int projectId, int? templateId);

        EphemeralOutcome<ValidatedOverrides> MergeAndValidateOverrides(
            EnvironmentTemplateApiModel? template,
            IDictionary<string, string>? requestOverrides,
            string resolvedTier);

        Task<EphemeralOutcome<List<PreparedCatalogInput>>> PrepareCatalogInputsAsync(
            ProjectApiModel project,
            string environmentName,
            string resolvedTier,
            int? baseEnvironmentId,
            ValidatedOverrides overrides,
            IEnumerable<ComponentApiModel> activeComponents,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        Task<EphemeralOutcome<EphemeralProvisionPlan>> BuildProvisionPlanAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralProvisionPlanBuilder : IEphemeralProvisionPlanBuilder
    {
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;

        public EphemeralProvisionPlanBuilder(
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            ITemplateCatalog templateCatalog,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver)
        {
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _templateCatalog = templateCatalog;
            _authorizer = authorizer;
            _parameterResolver = parameterResolver;
        }

        public EphemeralOutcome<EnvironmentTemplateApiModel?> ResolveProjectTemplate(int projectId, int? templateId)
        {
            if (!templateId.HasValue)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel?>.Ok(null);
            }

            var template = _environmentTemplatesPersistentSource.GetTemplateById(templateId.Value);
            if (template is null)
            {
                return EphemeralOutcome<EnvironmentTemplateApiModel?>.NotFound(
                    $"Environment template with ID {templateId.Value} was not found.");
            }

            return template.ProjectId != projectId
                ? EphemeralOutcome<EnvironmentTemplateApiModel?>.BadRequest("Template does not belong to the specified project.")
                : EphemeralOutcome<EnvironmentTemplateApiModel?>.Ok(template);
        }

        public EphemeralOutcome<ValidatedOverrides> MergeAndValidateOverrides(
            EnvironmentTemplateApiModel? template,
            IDictionary<string, string>? requestOverrides,
            string resolvedTier)
        {
            try
            {
                var merged = EphemeralParameterResolver.MergeParameterOverrides(
                    template?.TierParameterOverridesJson,
                    requestOverrides,
                    resolvedTier);
                var templateKeys = EphemeralParameterResolver.ExtractOverrideKeys(template?.TierParameterOverridesJson);
                if (templateKeys.Any(EphemeralParameterResolver.IsLikelySensitiveParameterName))
                {
                    return EphemeralOutcome<ValidatedOverrides>.BadRequest(
                        EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
                }

                return EphemeralOutcome<ValidatedOverrides>.Ok(new ValidatedOverrides(merged, templateKeys));
            }
            catch (ArgumentException ex)
            {
                return EphemeralOutcome<ValidatedOverrides>.BadRequest(ex.Message);
            }
        }

        public async Task<EphemeralOutcome<List<PreparedCatalogInput>>> PrepareCatalogInputsAsync(
            ProjectApiModel project,
            string environmentName,
            string resolvedTier,
            int? baseEnvironmentId,
            ValidatedOverrides overrides,
            IEnumerable<ComponentApiModel> activeComponents,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var projectComponents = _parameterResolver.GetProjectComponentsById(project.ProjectId).Values;
            var inheritedSharedHosts = _parameterResolver.CollectInheritedSharedHostNames(
                baseEnvironmentId,
                projectComponents,
                user);
            return await PrepareCatalogInputsCoreAsync(
                project,
                environmentName,
                resolvedTier,
                baseEnvironmentId,
                overrides,
                activeComponents,
                inheritedSharedHosts,
                user,
                cancellationToken);
        }

        private async Task<EphemeralOutcome<List<PreparedCatalogInput>>> PrepareCatalogInputsCoreAsync(
            ProjectApiModel project,
            string environmentName,
            string resolvedTier,
            int? baseEnvironmentId,
            ValidatedOverrides overrides,
            IEnumerable<ComponentApiModel> activeComponents,
            IReadOnlyCollection<string> inheritedSharedHosts,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var prepared = new List<PreparedCatalogInput>();
            foreach (var component in activeComponents.Where(EphemeralParameterResolver.IsCatalogTerraformComponent))
            {
                var manifest = await _templateCatalog.GetAsync(
                    component.TerraformTemplateName, component.TerraformTemplateVersion, cancellationToken);
                if (manifest is null)
                {
                    if (overrides.MergedOverrides.Count > 0)
                    {
                        return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(
                            $"Catalog template manifest '{component.TerraformTemplateName}@{component.TerraformTemplateVersion}' could not be resolved to validate parameter overrides.");
                    }

                    continue;
                }

                if (manifest.Parameters.Any(p => p.Sensitive && overrides.TemplateOverrideKeys.Any(k =>
                    EphemeralParameterResolver.DoesOverrideKeyTargetParameter(k, component.ComponentName, p.Name))))
                {
                    return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(
                        EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
                }

                var baseInputs = _parameterResolver.GetBaseEnvironmentParameterValues(
                    component.ComponentId!.Value, baseEnvironmentId, user, out var dorcPropertyOnlyKeys);
                var preview = _parameterResolver.BuildComponentPreview(
                    component, manifest, environmentName, project, resolvedTier, overrides.MergedOverrides, baseInputs, dorcPropertyOnlyKeys);
                var validationError = _parameterResolver.ValidateResolvedComponentParameters(
                    component, manifest, preview.ResolvedParameters, inheritedSharedHosts);
                if (validationError is not null)
                {
                    return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(validationError);
                }

                prepared.Add(new PreparedCatalogInput(component, manifest, preview, dorcPropertyOnlyKeys));
            }

            return EphemeralOutcome<List<PreparedCatalogInput>>.Ok(prepared);
        }

        public async Task<EphemeralOutcome<EphemeralProvisionPlan>> BuildProvisionPlanAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request is null || request.ProjectId <= 0 || string.IsNullOrWhiteSpace(request.EnvironmentName))
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.BadRequest("ProjectId and EnvironmentName are required.");
            }

            var project = _projectsPersistentSource.GetProject(request.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.NotFound($"Project with ID {request.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.Forbidden();
            }

            var templateOutcome = ResolveProjectTemplate(request.ProjectId, request.TemplateId);
            if (templateOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralProvisionPlan>(
                    templateOutcome.Kind, ErrorMessage: templateOutcome.ErrorMessage);
            }

            var template = templateOutcome.Value;
            if (!EphemeralParameterResolver.TryResolveNonProdTier(request.EnvironmentTier, template, out var resolvedTier, out var tierError))
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.BadRequest(tierError);
            }

            var baseEnvironmentId = EphemeralParameterResolver.ResolveEffectiveBaseEnvironmentId(request.BaseEnvironmentId, template);
            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, baseEnvironmentId);
            if (baseEnvError is not null)
            {
                return new EphemeralOutcome<EphemeralProvisionPlan>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            var maxTtlMinutes = template?.MaxTtlMinutes ?? EphemeralEnvironmentPolicy.MaxTtlMinutes;
            var ttlMinutes = request.TtlMinutes ?? template?.DefaultTtlMinutes ?? EphemeralEnvironmentPolicy.DefaultTtlMinutes;
            if (ttlMinutes < EphemeralEnvironmentPolicy.MinTtlMinutes || ttlMinutes > maxTtlMinutes)
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.BadRequest(
                    $"TtlMinutes must be between {EphemeralEnvironmentPolicy.MinTtlMinutes} and {maxTtlMinutes}.");
            }

            return await PrepareComponentsAndInputsAsync(
                request, project, template, resolvedTier, baseEnvironmentId, ttlMinutes, user, cancellationToken);
        }

        private async Task<EphemeralOutcome<EphemeralProvisionPlan>> PrepareComponentsAndInputsAsync(
            EphemeralEnvironmentProvisionRequestApiModel request,
            ProjectApiModel project,
            EnvironmentTemplateApiModel? template,
            string resolvedTier,
            int? baseEnvironmentId,
            int ttlMinutes,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var overridesOutcome = MergeAndValidateOverrides(template, request.ParameterOverrides, resolvedTier);
            if (overridesOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralProvisionPlan>(
                    overridesOutcome.Kind, ErrorMessage: overridesOutcome.ErrorMessage);
            }

            var envName = request.EnvironmentName.Trim().ReplaceLineEndings(string.Empty);
            var slugConflict = CheckEnvironmentNameConflict(envName);
            if (slugConflict is not null)
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.Conflict(slugConflict);
            }

            var componentsOutcome = ResolveProvisionAndValidationComponents(request, project.ProjectId, template);
            if (componentsOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralProvisionPlan>(
                    componentsOutcome.Kind, ErrorMessage: componentsOutcome.ErrorMessage);
            }

            var (provisionComponents, validationComponents, teardownComponents) = componentsOutcome.Value;
            var activeComponents = provisionComponents
                .Concat(validationComponents)
                .DistinctBy(c => c.ComponentId ?? -1)
                .ToList();
            var inheritedSharedHostNames = _parameterResolver.CollectInheritedSharedHostNames(
                baseEnvironmentId,
                _parameterResolver.GetProjectComponentsById(project.ProjectId).Values,
                user);
            var catalogInputsOutcome = await PrepareCatalogInputsCoreAsync(
                project,
                envName,
                resolvedTier,
                baseEnvironmentId,
                overridesOutcome.Value!,
                activeComponents,
                inheritedSharedHostNames,
                user,
                cancellationToken);
            if (catalogInputsOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralProvisionPlan>(
                    catalogInputsOutcome.Kind, ErrorMessage: catalogInputsOutcome.ErrorMessage);
            }

            var hasPowerShellComponents = activeComponents
                .Concat(teardownComponents)
                .Any(c => c.ComponentType == ComponentType.PowerShell);
            var unmatchedError = await ValidateUnmatchedOverridesAsync(
                request,
                project.ProjectId,
                template,
                overridesOutcome.Value!.MergedOverrides,
                catalogInputsOutcome.Value!,
                hasPowerShellComponents,
                inheritedSharedHostNames,
                cancellationToken);
            if (unmatchedError is not null)
            {
                return EphemeralOutcome<EphemeralProvisionPlan>.BadRequest(unmatchedError);
            }

            return EphemeralOutcome<EphemeralProvisionPlan>.Ok(new EphemeralProvisionPlan(
                request,
                project,
                template,
                envName,
                resolvedTier,
                baseEnvironmentId,
                ttlMinutes,
                provisionComponents,
                validationComponents,
                catalogInputsOutcome.Value!,
                inheritedSharedHostNames,
                overridesOutcome.Value!.MergedOverrides,
                teardownComponents));
        }

        private string? CheckEnvironmentNameConflict(string envName)
        {
            var normalisedName = CatalogInputSuggestions.NormaliseEnvironmentName(envName);
            var canonicalSlug = EphemeralEnvironmentPolicy.FormatSlug(envName);
            var conflictingExisting = _environmentsPersistentSource.GetEphemeralEnvironments(user: null)
                .FirstOrDefault(existing =>
                    string.Equals(
                        CatalogInputSuggestions.NormaliseEnvironmentName(existing.EnvironmentName),
                        normalisedName,
                        StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(
                        EphemeralEnvironmentPolicy.FormatSlug(existing.EnvironmentName),
                        canonicalSlug,
                        StringComparison.OrdinalIgnoreCase));
            return (_environmentsPersistentSource.EnvironmentExists(envName) || conflictingExisting is not null)
                ? $"Environment '{envName}' already exists or conflicts with normalized slug '{canonicalSlug}'."
                : null;
        }

        private EphemeralOutcome<(List<ComponentApiModel> Provision, List<ComponentApiModel> Validation, List<ComponentApiModel> Teardown)> ResolveProvisionAndValidationComponents(
            EphemeralEnvironmentProvisionRequestApiModel request,
            int projectId,
            EnvironmentTemplateApiModel? template)
        {
            var templateValidationError = ValidateTemplatePhaseComponents(request, projectId, template);
            if (templateValidationError is not null)
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    templateValidationError);
            }

            var provisionComponents = _parameterResolver.GetTargetComponents(
                projectId, template?.ProvisionComponentIds, allowFallbackWhenEmpty: template is null);
            var validationComponents = request.RunValidationComponents && template?.ValidationComponentIds is { Count: > 0 }
                ? _parameterResolver.GetTargetComponents(projectId, template.ValidationComponentIds, allowFallbackWhenEmpty: false)
                : new List<ComponentApiModel>();
            var teardownComponents = template?.TeardownComponentIds is { Count: > 0 }
                ? _parameterResolver.GetTargetComponents(projectId, template.TeardownComponentIds, allowFallbackWhenEmpty: false)
                : new List<ComponentApiModel>();

            var buildError = ValidateNonCatalogBuildRequirements(
                request, provisionComponents, validationComponents, teardownComponents);
            if (buildError is not null)
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    buildError);
            }

            return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>, List<ComponentApiModel>)>.Ok(
                (provisionComponents, validationComponents, teardownComponents));
        }

        private string? ValidateTemplatePhaseComponents(
            EphemeralEnvironmentProvisionRequestApiModel request,
            int projectId,
            EnvironmentTemplateApiModel? template)
        {
            if (template?.ProvisionComponentIds is { Count: > 0 } &&
                !_parameterResolver.AreAllTemplateComponentsValidAndEnabled(projectId, template.ProvisionComponentIds))
            {
                return "One or more template provisioning components no longer exist or are disabled in this project.";
            }

            if (request.RunValidationComponents &&
                template?.ValidationComponentIds is { Count: > 0 } &&
                !_parameterResolver.AreAllTemplateComponentsValidAndEnabled(projectId, template.ValidationComponentIds))
            {
                return "One or more template validation components no longer exist or are disabled in this project.";
            }

            if (template?.TeardownComponentIds is { Count: > 0 } &&
                !_parameterResolver.AreAllTemplateComponentsValidAndEnabled(projectId, template.TeardownComponentIds))
            {
                return "One or more template teardown components no longer exist or are disabled in this project.";
            }

            return null;
        }

        private static string? ValidateNonCatalogBuildRequirements(
            EphemeralEnvironmentProvisionRequestApiModel request,
            IReadOnlyList<ComponentApiModel> provisionComponents,
            IReadOnlyList<ComponentApiModel> validationComponents,
            IReadOnlyList<ComponentApiModel> teardownComponents)
        {
            if (!string.IsNullOrWhiteSpace(request.BuildUrl) &&
                request.BuildUrl.Trim().StartsWith(BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
            {
                return "BuildUrl must not use the reserved catalog scheme.";
            }

            var missingBuild = string.IsNullOrWhiteSpace(request.BuildUrl) &&
                               string.IsNullOrWhiteSpace(request.BuildNum);
            if (!missingBuild)
            {
                return null;
            }

            if (provisionComponents.Any(c => c.ComponentType == ComponentType.PowerShell && !EphemeralParameterResolver.IsCatalogTerraformComponent(c)))
            {
                return "BuildUrl or BuildNum is required when provisioning components include non-catalog PowerShell components.";
            }

            if (validationComponents.Any(c => !EphemeralParameterResolver.IsCatalogTerraformComponent(c)))
            {
                return "BuildUrl or BuildNum is required when validation components include non-catalog components.";
            }

            if (teardownComponents.Any(c => c.ComponentType == ComponentType.PowerShell && !EphemeralParameterResolver.IsCatalogTerraformComponent(c)))
            {
                return "BuildUrl or BuildNum is required when teardown components include non-catalog PowerShell components.";
            }

            return null;
        }

        private async Task<string?> ValidateUnmatchedOverridesAsync(
            EphemeralEnvironmentProvisionRequestApiModel request,
            int projectId,
            EnvironmentTemplateApiModel? template,
            Dictionary<string, string?> mergedOverrides,
            List<PreparedCatalogInput> prepared,
            bool hasPowerShellComponents,
            IReadOnlyCollection<string> inheritedSharedHostNames,
            CancellationToken cancellationToken)
        {
            var allCatalogComponents = prepared.Select(x => (x.Component, x.Manifest)).ToList();
            if (!request.RunValidationComponents && template?.ValidationComponentIds is { Count: > 0 })
            {
                var inactiveValidation = _parameterResolver
                    .GetTargetComponents(projectId, template.ValidationComponentIds, allowFallbackWhenEmpty: false);
                hasPowerShellComponents |= inactiveValidation.Any(c => c.ComponentType == ComponentType.PowerShell);
                foreach (var valComponent in inactiveValidation.Where(EphemeralParameterResolver.IsCatalogTerraformComponent))
                {
                    var valManifest = await _templateCatalog.GetAsync(
                        valComponent.TerraformTemplateName, valComponent.TerraformTemplateVersion, cancellationToken);
                    if (valManifest is not null)
                    {
                        allCatalogComponents.Add((valComponent, valManifest));
                    }
                }
            }

            if (hasPowerShellComponents)
            {
                return EphemeralParameterResolver.ValidatePowerShellOverrides(
                    mergedOverrides,
                    allCatalogComponents,
                    inheritedSharedHostNames);
            }

            var unknown = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                request.ParameterOverrides, mergedOverrides, allCatalogComponents);
            return unknown is not null
                ? $"Parameter override '{unknown}' does not match any target component parameter."
                : null;
        }
    }
}
