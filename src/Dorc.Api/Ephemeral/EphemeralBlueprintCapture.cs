using System.Security.Claims;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralBlueprintCapture
    {
        Task<EphemeralOutcome<EnvironmentTemplateApiModel>> CaptureFromEnvironmentAsync(
            EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        List<EnvironmentBlueprintHealthStatusApiModel> EvaluateTemplateHealth(
            ProjectApiModel project,
            IEnumerable<EnvironmentTemplateApiModel> templates,
            IReadOnlyList<ComponentApiModel> allComponents,
            IReadOnlyDictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            ClaimsPrincipal user);
    }

    public sealed class EphemeralBlueprintCapture : IEphemeralBlueprintCapture
    {
        private readonly ILogger<EphemeralBlueprintCapture> _log;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralBlueprintStore _blueprintStore;

        public EphemeralBlueprintCapture(
            ILogger<EphemeralBlueprintCapture> log,
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            ITemplateCatalog templateCatalog,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralBlueprintStore blueprintStore)
        {
            _log = log;
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _templateCatalog = templateCatalog;
            _authorizer = authorizer;
            _blueprintStore = blueprintStore;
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
                return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                    baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            var defaultTier = string.IsNullOrWhiteSpace(request.DefaultTier)
                ? "ephemeral"
                : request.DefaultTier.Trim().ToLowerInvariant();
            var catalogComponents = GetEnabledLeafCatalogComponents(project.ProjectId);
            string? overridesJson = null;
            if (request.IncludeBaseEnvironmentSavedInputsAsOverrides && catalogComponents.Count > 0)
            {
                var captureOutcome = await CaptureBaseEnvironmentOverridesAsync(
                    project, request.BaseEnvironmentId, defaultTier, catalogComponents, cancellationToken);
                if (captureOutcome.Kind != EphemeralOutcomeKind.Ok)
                {
                    return new EphemeralOutcome<EnvironmentTemplateApiModel>(
                        captureOutcome.Kind, ErrorMessage: captureOutcome.ErrorMessage);
                }

                overridesJson = captureOutcome.Value;
            }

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

            return await _blueprintStore.CreateTemplateAsync(captureModel, user, cancellationToken);
        }

        public List<EnvironmentBlueprintHealthStatusApiModel> EvaluateTemplateHealth(
            ProjectApiModel project,
            IEnumerable<EnvironmentTemplateApiModel> templates,
            IReadOnlyList<ComponentApiModel> allComponents,
            IReadOnlyDictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            ClaimsPrincipal user)
        {
            var componentById = allComponents.ToDictionary(c => c.ComponentId!.Value);
            var healthList = new List<EnvironmentBlueprintHealthStatusApiModel>();

            foreach (var template in templates)
            {
                var warnings = EvaluateSingleTemplateWarnings(
                    project, template, componentById, manifestByComponentId, user);
                healthList.Add(new EnvironmentBlueprintHealthStatusApiModel
                {
                    TemplateId = template.Id,
                    TemplateName = template.Name,
                    IsHealthy = warnings.Count == 0,
                    Warnings = warnings
                });
            }

            return healthList;
        }

        private List<string> EvaluateSingleTemplateWarnings(
            ProjectApiModel project,
            EnvironmentTemplateApiModel template,
            Dictionary<int, ComponentApiModel> componentById,
            IReadOnlyDictionary<int, TerraformTemplateManifest?> manifestByComponentId,
            ClaimsPrincipal user)
        {
            var warnings = new List<string>();
            var referencedIds = (template.ProvisionComponentIds ?? Array.Empty<int>())
                .Concat(template.ValidationComponentIds ?? Array.Empty<int>())
                .Concat(template.TeardownComponentIds ?? Array.Empty<int>())
                .Distinct();

            foreach (var compId in referencedIds)
            {
                CheckReferencedComponentHealth(project.ProjectName, compId, componentById, manifestByComponentId, warnings);
            }

            CheckBaseEnvironmentHealth(template.BaseEnvironmentId, user, warnings);
            CheckOverridesJsonHealth(template, warnings);
            return warnings;
        }

        private static void CheckReferencedComponentHealth(
            string projectName,
            int compId,
            Dictionary<int, ComponentApiModel> componentById,
            IReadOnlyDictionary<int, TerraformTemplateManifest?> manifestByComponentId,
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

        private void CheckOverridesJsonHealth(EnvironmentTemplateApiModel template, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(template.TierParameterOverridesJson))
            {
                return;
            }

            try
            {
                _ = EphemeralParameterResolver.ExtractOverrideKeys(template.TierParameterOverridesJson);
            }
            catch (ArgumentException ex)
            {
                _log.LogWarning(
                    ex,
                    "Template '{TemplateName}' (ID {TemplateId}) has invalid TierParameterOverridesJson.",
                    template.Name,
                    template.Id);
                warnings.Add("TierParameterOverridesJson is not valid JSON.");
            }
        }

        private async Task<EphemeralOutcome<string?>> CaptureBaseEnvironmentOverridesAsync(
            ProjectApiModel project,
            int baseEnvironmentId,
            string defaultTier,
            List<ComponentApiModel> catalogComponents,
            CancellationToken cancellationToken)
        {
            var tierOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var comp in catalogComponents)
            {
                var error = await CaptureComponentSavedInputsAsync(
                    project, comp, baseEnvironmentId, defaultTier, tierOverrides, cancellationToken);
                if (error is not null)
                {
                    return EphemeralOutcome<string?>.BadRequest(error);
                }
            }

            var serialized = tierOverrides.Count > 0
                ? EphemeralBlueprintPortability.SerializeBlueprintOverridesToJson(
                    null,
                    new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
                    {
                        [defaultTier] = tierOverrides
                    })
                : null;
            return EphemeralOutcome<string?>.Ok(serialized);
        }

        private async Task<string?> CaptureComponentSavedInputsAsync(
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
                return null;
            }

            Dictionary<string, string?>? deserialized;
            try
            {
                deserialized = JsonSerializer.Deserialize<Dictionary<string, string?>>(savedInputs.InputsJson);
            }
            catch (JsonException ex)
            {
                _log.LogWarning(
                    ex,
                    "Saved catalog inputs JSON for component '{ComponentName}' (ID {ComponentId}) in base environment {BaseEnvironmentId} is malformed.",
                    comp.ComponentName,
                    comp.ComponentId,
                    baseEnvironmentId);
                return $"Saved catalog inputs for component '{comp.ComponentName}' in base environment {baseEnvironmentId} contain malformed JSON: {ex.Message}";
            }

            if (deserialized is not { Count: > 0 })
            {
                return null;
            }

            var manifest = await _templateCatalog.GetAsync(
                comp.TerraformTemplateName, comp.TerraformTemplateVersion, cancellationToken);
            if (manifest is null)
            {
                return null;
            }

            ExtractCapturableComponentOverrides(project, comp, manifest, defaultTier, deserialized, tierOverrides);
            return null;
        }

        private static void ExtractCapturableComponentOverrides(
            ProjectApiModel project,
            ComponentApiModel comp,
            TerraformTemplateManifest manifest,
            string defaultTier,
            Dictionary<string, string?> deserialized,
            Dictionary<string, string> tierOverrides)
        {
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

        private List<ComponentApiModel> GetEnabledLeafCatalogComponents(int projectId) =>
            EphemeralParameterResolver.FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue && c.IsEnabled != false &&
                            EphemeralParameterResolver.IsLeafTerraformComponent(c) &&
                            EphemeralParameterResolver.IsCatalogTerraformComponent(c))
                .DistinctBy(c => c.ComponentId!.Value)
                .ToList();
    }
}
