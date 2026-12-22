using System.Security.Claims;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralEnvironmentProvisioner
    {
        Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ProvisionAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralEnvironmentProvisioner : IEphemeralEnvironmentProvisioner
    {
        private readonly ILogger<EphemeralEnvironmentProvisioner> _log;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly ITemplateCatalog _templateCatalog;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralParameterResolver _parameterResolver;
        private readonly IEphemeralRequestSubmitter _requestSubmitter;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralEnvironmentProvisioner(
            ILogger<EphemeralEnvironmentProvisioner> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            ITemplateCatalog templateCatalog,
            IClaimsPrincipalReader claimsPrincipalReader,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver,
            IEphemeralRequestSubmitter requestSubmitter)
            : this(
                log,
                environmentsPersistentSource,
                environmentTemplatesPersistentSource,
                projectsPersistentSource,
                requestsPersistentSource,
                templateCatalog,
                claimsPrincipalReader,
                authorizer,
                parameterResolver,
                requestSubmitter,
                timeProvider: null)
        {
        }

        internal EphemeralEnvironmentProvisioner(
            ILogger<EphemeralEnvironmentProvisioner> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            ITemplateCatalog templateCatalog,
            IClaimsPrincipalReader claimsPrincipalReader,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralParameterResolver parameterResolver,
            IEphemeralRequestSubmitter requestSubmitter,
            Func<DateTimeOffset>? timeProvider)
        {
            _log = log;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _templateCatalog = templateCatalog;
            _claimsPrincipalReader = claimsPrincipalReader;
            _authorizer = authorizer;
            _parameterResolver = parameterResolver;
            _requestSubmitter = requestSubmitter;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ProvisionAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var planOutcome = await ValidateAndPreparePlanAsync(request, user, cancellationToken);
            if (planOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>(
                    planOutcome.Kind, ErrorMessage: planOutcome.ErrorMessage);
            }

            return await ExecuteProvisionPlanAsync(planOutcome.Value!, user, cancellationToken);
        }

        private async Task<EphemeralOutcome<ProvisionPlan>> ValidateAndPreparePlanAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (request is null || request.ProjectId <= 0 || string.IsNullOrWhiteSpace(request.EnvironmentName))
            {
                return EphemeralOutcome<ProvisionPlan>.BadRequest("ProjectId and EnvironmentName are required.");
            }

            var project = _projectsPersistentSource.GetProject(request.ProjectId);
            if (project is null)
            {
                return EphemeralOutcome<ProvisionPlan>.NotFound($"Project with ID {request.ProjectId} was not found.");
            }

            if (!_authorizer.CanModifyProject(user, project))
            {
                return EphemeralOutcome<ProvisionPlan>.Forbidden();
            }

            var templateOutcome = ResolveTemplate(request);
            if (templateOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<ProvisionPlan>(templateOutcome.Kind, ErrorMessage: templateOutcome.ErrorMessage);
            }

            var template = templateOutcome.Value;
            if (!_parameterResolver.TryResolveNonProdTier(request.EnvironmentTier, template, out var resolvedTier, out var tierError))
            {
                return EphemeralOutcome<ProvisionPlan>.BadRequest(tierError);
            }

            var baseEnvironmentId = _parameterResolver.ResolveEffectiveBaseEnvironmentId(request.BaseEnvironmentId, template);
            var baseEnvError = _authorizer.ValidateBaseEnvironmentAccess(user, baseEnvironmentId);
            if (baseEnvError is not null)
            {
                return new EphemeralOutcome<ProvisionPlan>(baseEnvError.Kind, ErrorMessage: baseEnvError.ErrorMessage);
            }

            var maxTtlMinutes = template?.MaxTtlMinutes ?? EphemeralEnvironmentPolicy.MaxTtlMinutes;
            var ttlMinutes = request.TtlMinutes ?? template?.DefaultTtlMinutes ?? EphemeralEnvironmentPolicy.DefaultTtlMinutes;
            if (ttlMinutes < EphemeralEnvironmentPolicy.MinTtlMinutes || ttlMinutes > maxTtlMinutes)
            {
                return EphemeralOutcome<ProvisionPlan>.BadRequest($"TtlMinutes must be between {EphemeralEnvironmentPolicy.MinTtlMinutes} and {maxTtlMinutes}.");
            }

            return await PrepareComponentsAndInputsAsync(
                request, project, template, resolvedTier, baseEnvironmentId, ttlMinutes, user, cancellationToken);
        }

        private EphemeralOutcome<EnvironmentTemplateApiModel?> ResolveTemplate(
            EphemeralEnvironmentProvisionRequestApiModel request)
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

            return template.ProjectId != request.ProjectId
                ? EphemeralOutcome<EnvironmentTemplateApiModel?>.BadRequest("Template does not belong to the specified project.")
                : EphemeralOutcome<EnvironmentTemplateApiModel?>.Ok(template);
        }

        private async Task<EphemeralOutcome<ProvisionPlan>> PrepareComponentsAndInputsAsync(
            EphemeralEnvironmentProvisionRequestApiModel request,
            ProjectApiModel project,
            EnvironmentTemplateApiModel? template,
            string resolvedTier,
            int? baseEnvironmentId,
            int ttlMinutes,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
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
                return EphemeralOutcome<ProvisionPlan>.BadRequest(ex.Message);
            }

            if (templateOverrideKeys.Any(EphemeralParameterResolver.IsLikelySensitiveParameterName))
            {
                return EphemeralOutcome<ProvisionPlan>.BadRequest(EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
            }

            var envName = request.EnvironmentName.Trim().ReplaceLineEndings(string.Empty);
            var slugConflict = CheckEnvironmentNameConflict(envName);
            if (slugConflict is not null)
            {
                return EphemeralOutcome<ProvisionPlan>.Conflict(slugConflict);
            }

            var componentsOutcome = ResolveProvisionAndValidationComponents(request, project.ProjectId, template);
            if (componentsOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<ProvisionPlan>(componentsOutcome.Kind, ErrorMessage: componentsOutcome.ErrorMessage);
            }

            var (provisionComponents, validationComponents) = componentsOutcome.Value;
            var catalogInputsOutcome = await PrepareCatalogInputsAsync(
                request, project, template, envName, resolvedTier, baseEnvironmentId,
                mergedOverrides, templateOverrideKeys, provisionComponents, validationComponents, user, cancellationToken);
            if (catalogInputsOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<ProvisionPlan>(catalogInputsOutcome.Kind, ErrorMessage: catalogInputsOutcome.ErrorMessage);
            }

            return EphemeralOutcome<ProvisionPlan>.Ok(new ProvisionPlan(
                request, project, template, envName, resolvedTier, baseEnvironmentId, ttlMinutes,
                provisionComponents, validationComponents, catalogInputsOutcome.Value!));
        }

        private string? CheckEnvironmentNameConflict(string envName)
        {
            var envSlug = CatalogInputSuggestions.NormaliseEnvironmentName(envName);
            var conflictingExisting = _environmentsPersistentSource.GetEphemeralEnvironments(user: null)
                .FirstOrDefault(existing => string.Equals(
                    CatalogInputSuggestions.NormaliseEnvironmentName(existing.EnvironmentName),
                    envSlug,
                    StringComparison.OrdinalIgnoreCase));
            return (_environmentsPersistentSource.EnvironmentExists(envName) || conflictingExisting is not null)
                ? $"Environment '{envName}' already exists or conflicts with normalized slug '{envSlug}'."
                : null;
        }

        private EphemeralOutcome<(List<ComponentApiModel> Provision, List<ComponentApiModel> Validation)> ResolveProvisionAndValidationComponents(
            EphemeralEnvironmentProvisionRequestApiModel request,
            int projectId,
            EnvironmentTemplateApiModel? template)
        {
            if (template?.ProvisionComponentIds is { Count: > 0 } &&
                !_parameterResolver.AreAllTemplateComponentsValidAndEnabled(projectId, template.ProvisionComponentIds))
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    "One or more template provisioning components no longer exist or are disabled in this project.");
            }

            if (request.RunValidationComponents &&
                template?.ValidationComponentIds is { Count: > 0 } &&
                !_parameterResolver.AreAllTemplateComponentsValidAndEnabled(projectId, template.ValidationComponentIds))
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    "One or more template validation components no longer exist or are disabled in this project.");
            }

            var provisionComponents = _parameterResolver.GetTargetComponents(
                projectId, template?.ProvisionComponentIds, allowFallbackWhenEmpty: template is null);
            var validationComponents = request.RunValidationComponents && template?.ValidationComponentIds is { Count: > 0 }
                ? _parameterResolver.GetTargetComponents(projectId, template.ValidationComponentIds, allowFallbackWhenEmpty: false)
                : new List<ComponentApiModel>();

            if (!string.IsNullOrWhiteSpace(request.BuildUrl) &&
                request.BuildUrl.Trim().StartsWith(BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    "BuildUrl must not use the reserved catalog scheme.");
            }

            if (validationComponents.Any(c => !EphemeralParameterResolver.IsCatalogTerraformComponent(c)) &&
                string.IsNullOrWhiteSpace(request.BuildUrl) &&
                string.IsNullOrWhiteSpace(request.BuildNum))
            {
                return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>)>.BadRequest(
                    "BuildUrl or BuildNum is required when validation components include non-catalog components.");
            }

            return EphemeralOutcome<(List<ComponentApiModel>, List<ComponentApiModel>)>.Ok(
                (provisionComponents, validationComponents));
        }

        private async Task<EphemeralOutcome<List<PreparedCatalogInput>>> PrepareCatalogInputsAsync(
            EphemeralEnvironmentProvisionRequestApiModel request,
            ProjectApiModel project,
            EnvironmentTemplateApiModel? template,
            string envName,
            string resolvedTier,
            int? baseEnvironmentId,
            Dictionary<string, string?> mergedOverrides,
            HashSet<string> templateOverrideKeys,
            List<ComponentApiModel> provisionComponents,
            List<ComponentApiModel> validationComponents,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var prepared = new List<PreparedCatalogInput>();
            var activeComponents = provisionComponents
                .Concat(validationComponents)
                .DistinctBy(c => c.ComponentId ?? -1)
                .Where(EphemeralParameterResolver.IsCatalogTerraformComponent);

            foreach (var component in activeComponents)
            {
                var manifest = await _templateCatalog.GetAsync(
                    component.TerraformTemplateName, component.TerraformTemplateVersion, cancellationToken);
                if (manifest is null)
                {
                    if (mergedOverrides.Count > 0)
                    {
                        return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(
                            $"Catalog template manifest '{component.TerraformTemplateName}@{component.TerraformTemplateVersion}' could not be resolved to validate parameter overrides.");
                    }

                    continue;
                }

                if (manifest.Parameters.Any(p => p.Sensitive && templateOverrideKeys.Any(k =>
                    EphemeralParameterResolver.DoesOverrideKeyTargetParameter(k, component.ComponentName, p.Name))))
                {
                    return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(
                        EphemeralParameterResolver.SensitiveOverrideRejectedMessage);
                }

                var baseInputs = _parameterResolver.GetBaseEnvironmentParameterValues(
                    component.ComponentId!.Value, baseEnvironmentId, user, out var dorcPropertyOnlyKeys);
                var preview = _parameterResolver.BuildComponentPreview(
                    component, manifest, envName, project, resolvedTier, mergedOverrides, baseInputs, dorcPropertyOnlyKeys);
                var validationError = _parameterResolver.ValidateResolvedComponentParameters(
                    component, manifest, preview.ResolvedParameters);
                if (validationError is not null)
                {
                    return EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(validationError);
                }

                prepared.Add(new PreparedCatalogInput(component, manifest, preview, dorcPropertyOnlyKeys));
            }

            var unmatchedError = await ValidateUnmatchedOverridesAsync(
                request, project.ProjectId, template, mergedOverrides, prepared, cancellationToken);
            return unmatchedError is not null
                ? EphemeralOutcome<List<PreparedCatalogInput>>.BadRequest(unmatchedError)
                : EphemeralOutcome<List<PreparedCatalogInput>>.Ok(prepared);
        }

        private async Task<string?> ValidateUnmatchedOverridesAsync(
            EphemeralEnvironmentProvisionRequestApiModel request,
            int projectId,
            EnvironmentTemplateApiModel? template,
            Dictionary<string, string?> mergedOverrides,
            List<PreparedCatalogInput> prepared,
            CancellationToken cancellationToken)
        {
            var allCatalogComponents = prepared.Select(x => (x.Component, x.Manifest)).ToList();
            if (!request.RunValidationComponents && template?.ValidationComponentIds is { Count: > 0 })
            {
                var inactiveValidation = _parameterResolver
                    .GetTargetComponents(projectId, template.ValidationComponentIds, allowFallbackWhenEmpty: false)
                    .Where(EphemeralParameterResolver.IsCatalogTerraformComponent);
                foreach (var valComponent in inactiveValidation)
                {
                    var valManifest = await _templateCatalog.GetAsync(
                        valComponent.TerraformTemplateName, valComponent.TerraformTemplateVersion, cancellationToken);
                    if (valManifest is not null)
                    {
                        allCatalogComponents.Add((valComponent, valManifest));
                    }
                }
            }

            var unknown = EphemeralParameterResolver.FindUnmatchedOverrideKey(
                request.ParameterOverrides, mergedOverrides, allCatalogComponents);
            return unknown is not null
                ? $"Parameter override '{unknown}' does not match any target component parameter."
                : null;
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ExecuteProvisionPlanAsync(
            ProvisionPlan plan,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var username = _claimsPrincipalReader.GetUserFullDomainName(user);
            var envOutcome = CreateEphemeralEnvironmentRecord(plan, username, user);
            if (envOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>(
                    envOutcome.Kind, ErrorMessage: envOutcome.ErrorMessage);
            }

            var createdEnvironment = envOutcome.Value!;
            var requestSubmitted = false;
            try
            {
                if (plan.BaseEnvironmentId.HasValue)
                {
                    _environmentsPersistentSource.SetParentForEnvironment(
                        plan.BaseEnvironmentId, createdEnvironment.EnvironmentId, user);
                    createdEnvironment.ParentId = plan.BaseEnvironmentId;
                }

                _projectsPersistentSource.AddEnvironmentMappingToProject(
                    plan.Project.ProjectName, createdEnvironment.EnvironmentName, user);

                var response = new EphemeralEnvironmentProvisionResponseApiModel { Environment = createdEnvironment };
                var sensitiveProps = SeedCatalogInputs(plan, createdEnvironment, username, response);

                var submitOutcome = await SubmitProvisionOrValidationRequestsAsync(
                    plan, createdEnvironment, sensitiveProps, response, user, cancellationToken);
                requestSubmitted = submitOutcome.RequestSubmitted;
                if (submitOutcome.ConflictMessage is not null)
                {
                    return EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.Conflict(
                        submitOutcome.ConflictMessage);
                }

                _log.LogInformation(
                    "Provisioned ephemeral environment '{EnvironmentName}' (tier '{Tier}', TTL {TtlMinutes}m) for project '{ProjectName}'.",
                    createdEnvironment.EnvironmentName,
                    plan.ResolvedTier,
                    plan.TtlMinutes,
                    plan.Project.ProjectName);
                return EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.Ok(response);
            }
            catch (Exception ex)
            {
                HandleProvisionFailure(createdEnvironment, requestSubmitted, ex);
                throw;
            }
        }

        private EphemeralOutcome<EnvironmentApiModel> CreateEphemeralEnvironmentRecord(
            ProvisionPlan plan,
            string username,
            ClaimsPrincipal user)
        {
            try
            {
                var created = _environmentsPersistentSource.CreateEnvironment(new EnvironmentApiModel
                {
                    EnvironmentName = plan.EnvironmentName,
                    EnvironmentIsProd = false,
                    EnvironmentSecure = false,
                    IsEphemeral = true,
                    EnvironmentTier = plan.ResolvedTier,
                    TemplateId = plan.Template?.Id,
                    ParentId = plan.BaseEnvironmentId,
                    ExpiresAtUtc = _timeProvider().UtcDateTime.AddMinutes(plan.TtlMinutes),
                    EphemeralState = EphemeralEnvironmentStates.Provisioning,
                    Details = new EnvironmentDetailsApiModel
                    {
                        EnvironmentOwner = username,
                        Description = $"Ephemeral environment ({plan.ResolvedTier})"
                    }
                }, user);
                return EphemeralOutcome<EnvironmentApiModel>.Ok(created);
            }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException)
            {
                var message = ex is InvalidOperationException && ex.Message.Contains("template", StringComparison.OrdinalIgnoreCase)
                    ? ex.Message
                    : $"Environment '{plan.EnvironmentName}' already exists.";
                return EphemeralOutcome<EnvironmentApiModel>.Conflict(message);
            }
        }

        private List<RequestProperty> SeedCatalogInputs(
            ProvisionPlan plan,
            EnvironmentApiModel createdEnvironment,
            string username,
            EphemeralEnvironmentProvisionResponseApiModel response)
        {
            var sensitiveRequestProps = new List<RequestProperty>();
            var seenSensitivePropNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var input in plan.CatalogInputs)
            {
                var nonSensitiveInputs = EphemeralParameterResolver.StripSensitiveParameters(
                    input.Manifest, input.Preview.ResolvedParameters, input.DorcPropertyOnlyKeys);
                _requestsPersistentSource.SaveCatalogEnvironmentInputs(
                    input.Component.ComponentId!.Value,
                    plan.Project.ProjectId,
                    createdEnvironment.EnvironmentId,
                    input.Manifest.Version,
                    0,
                    nonSensitiveInputs,
                    username);
                response.SeededComponentInputs[input.Component.ComponentName] =
                    EphemeralParameterResolver.RedactSensitiveParameters(input.Manifest, input.Preview.ResolvedParameters);

                CollectSensitiveOverrideRequestProperties(
                    plan.Request.ParameterOverrides,
                    input.Component.ComponentName,
                    input.Preview.ResolvedParameters,
                    nonSensitiveInputs,
                    seenSensitivePropNames,
                    sensitiveRequestProps);
            }

            return sensitiveRequestProps;
        }

        private static void CollectSensitiveOverrideRequestProperties(
            IDictionary<string, string>? requestOverrides,
            string componentName,
            IReadOnlyDictionary<string, string> resolvedParameters,
            IReadOnlyDictionary<string, string> nonSensitiveInputs,
            HashSet<string> seenSensitivePropNames,
            List<RequestProperty> sensitiveRequestProps)
        {
            if (requestOverrides is null)
            {
                return;
            }

            foreach (var kvp in resolvedParameters)
            {
                var scopedPropName = $"{componentName}:{kvp.Key}";
                if (!nonSensitiveInputs.ContainsKey(kvp.Key) &&
                    requestOverrides.Keys.Any(k => EphemeralParameterResolver.DoesOverrideKeyTargetParameter(k, componentName, kvp.Key)) &&
                    seenSensitivePropNames.Add(scopedPropName))
                {
                    sensitiveRequestProps.Add(new RequestProperty
                    {
                        PropertyName = scopedPropName,
                        PropertyValue = kvp.Value,
                        IsSensitive = true
                    });
                }
            }
        }

        private async Task<(bool RequestSubmitted, string? ConflictMessage)> SubmitProvisionOrValidationRequestsAsync(
            ProvisionPlan plan,
            EnvironmentApiModel createdEnvironment,
            List<RequestProperty> sensitiveProps,
            EphemeralEnvironmentProvisionResponseApiModel response,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (plan.ProvisionComponents.Count > 0)
            {
                var provisionProps = BuildProvisionRequestProperties(plan, sensitiveProps);
                var requestId = await _requestSubmitter.SubmitAsync(
                    new EphemeralComponentSubmission(
                        plan.Project,
                        createdEnvironment.EnvironmentName,
                        plan.ProvisionComponents,
                        provisionProps,
                        createdEnvironment.EnvironmentId,
                        plan.Request.BuildNum,
                        plan.Request.BuildUrl,
                        plan.Request.BuildText,
                        HasNonCatalogValidationComponents: plan.ValidationComponents.Any(c => !EphemeralParameterResolver.IsCatalogTerraformComponent(c))),
                    user,
                    cancellationToken);
                response.ProvisionRequestIds.Add(requestId);
                return (true, null);
            }

            if (plan.ValidationComponents.Count > 0)
            {
                if (!TryTransitionFromProvisioning(createdEnvironment, EphemeralEnvironmentStates.Testing))
                {
                    return (false, $"Ephemeral environment '{createdEnvironment.EnvironmentName}' is no longer in '{EphemeralEnvironmentStates.Provisioning}' state.");
                }

                var validationProps = new List<RequestProperty>(sensitiveProps)
                {
                    new()
                    {
                        PropertyName = TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName,
                        PropertyValue = EphemeralEnvironmentStates.Ready
                    }
                };
                var validationRequestId = await _requestSubmitter.SubmitAsync(
                    new EphemeralComponentSubmission(
                        plan.Project,
                        createdEnvironment.EnvironmentName,
                        plan.ValidationComponents,
                        validationProps,
                        createdEnvironment.EnvironmentId,
                        plan.Request.BuildNum,
                        plan.Request.BuildUrl,
                        plan.Request.BuildText),
                    user,
                    cancellationToken);
                response.ValidationRequestIds.Add(validationRequestId);
                return (true, null);
            }

            if (!TryTransitionFromProvisioning(createdEnvironment, EphemeralEnvironmentStates.Ready))
            {
                return (false, $"Ephemeral environment '{createdEnvironment.EnvironmentName}' is no longer in '{EphemeralEnvironmentStates.Provisioning}' state.");
            }

            return (false, null);
        }

        private static List<RequestProperty> BuildProvisionRequestProperties(
            ProvisionPlan plan,
            List<RequestProperty> sensitiveProps)
        {
            var props = new List<RequestProperty>(sensitiveProps)
            {
                new()
                {
                    PropertyName = TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName,
                    PropertyValue = plan.ValidationComponents.Count > 0
                        ? EphemeralEnvironmentStates.Testing
                        : EphemeralEnvironmentStates.Ready
                }
            };

            if (plan.ValidationComponents.Count > 0)
            {
                props.Add(new RequestProperty
                {
                    PropertyName = TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName,
                    PropertyValue = string.Join(",", plan.ValidationComponents.Select(c => c.ComponentId!.Value))
                });
                if (!string.IsNullOrWhiteSpace(plan.Request.BuildNum))
                {
                    props.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.DeferredValidationBuildNumPropertyName,
                        PropertyValue = plan.Request.BuildNum.Trim().ReplaceLineEndings(string.Empty)
                    });
                }

                if (!string.IsNullOrWhiteSpace(plan.Request.BuildUrl))
                {
                    props.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName,
                        PropertyValue = plan.Request.BuildUrl.Trim().ReplaceLineEndings(string.Empty)
                    });
                }
            }

            return props;
        }

        private bool TryTransitionFromProvisioning(EnvironmentApiModel environment, string targetState)
        {
            if (!_environmentsPersistentSource.TryTransitionEphemeralState(
                    environment.EnvironmentName,
                    new[] { EphemeralEnvironmentStates.Provisioning },
                    targetState,
                    environment.EnvironmentId))
            {
                return false;
            }

            environment.EphemeralState = targetState;
            return true;
        }

        private void HandleProvisionFailure(EnvironmentApiModel createdEnvironment, bool requestSubmitted, Exception ex)
        {
            if (!requestSubmitted)
            {
                _log.LogError(
                    ex,
                    "Provisioning failed before request submission for ephemeral environment '{EnvironmentName}' ({EnvironmentId}); rolling back environment creation.",
                    createdEnvironment.EnvironmentName,
                    createdEnvironment.EnvironmentId);
                _environmentsPersistentSource.DeleteEnvironmentInternal(
                    createdEnvironment.EnvironmentId,
                    onlyIfProvisioningWithoutRequests: true);
                return;
            }

            _log.LogError(
                ex,
                "Provisioning failed after request submission for ephemeral environment '{EnvironmentName}' ({EnvironmentId}); transitioning to ProvisionFailed.",
                createdEnvironment.EnvironmentName,
                createdEnvironment.EnvironmentId);
            _environmentsPersistentSource.TryTransitionEphemeralState(
                createdEnvironment.EnvironmentName,
                new[] { EphemeralEnvironmentStates.Provisioning, EphemeralEnvironmentStates.Testing },
                EphemeralEnvironmentStates.ProvisionFailed,
                createdEnvironment.EnvironmentId);
        }

        private sealed record PreparedCatalogInput(
            ComponentApiModel Component,
            TerraformTemplateManifest Manifest,
            EphemeralComponentParameterPreviewApiModel Preview,
            HashSet<string> DorcPropertyOnlyKeys);

        private sealed record ProvisionPlan(
            EphemeralEnvironmentProvisionRequestApiModel Request,
            ProjectApiModel Project,
            EnvironmentTemplateApiModel? Template,
            string EnvironmentName,
            string ResolvedTier,
            int? BaseEnvironmentId,
            int TtlMinutes,
            List<ComponentApiModel> ProvisionComponents,
            List<ComponentApiModel> ValidationComponents,
            List<PreparedCatalogInput> CatalogInputs);
    }
}
