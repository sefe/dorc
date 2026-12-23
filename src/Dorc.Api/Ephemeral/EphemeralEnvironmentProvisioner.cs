using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralEnvironmentProvisioner
    {
        IEnumerable<EnvironmentApiModel> GetEphemeralEnvironments(
            int? projectId,
            string? state,
            ClaimsPrincipal user);

        Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ProvisionAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralEnvironmentProvisioner : IEphemeralEnvironmentProvisioner
    {
        private readonly ILogger<EphemeralEnvironmentProvisioner> _log;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralProvisionPlanBuilder _planBuilder;
        private readonly IEphemeralRequestSubmitter _requestSubmitter;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralEnvironmentProvisioner(
            ILogger<EphemeralEnvironmentProvisioner> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralProvisionPlanBuilder planBuilder,
            IEphemeralRequestSubmitter requestSubmitter)
            : this(
                log,
                environmentsPersistentSource,
                projectsPersistentSource,
                requestsPersistentSource,
                authorizer,
                planBuilder,
                requestSubmitter,
                timeProvider: null)
        {
        }

        internal EphemeralEnvironmentProvisioner(
            ILogger<EphemeralEnvironmentProvisioner> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralProvisionPlanBuilder planBuilder,
            IEphemeralRequestSubmitter requestSubmitter,
            Func<DateTimeOffset>? timeProvider)
        {
            _log = log;
            _environmentsPersistentSource = environmentsPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _authorizer = authorizer;
            _planBuilder = planBuilder;
            _requestSubmitter = requestSubmitter;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public IEnumerable<EnvironmentApiModel> GetEphemeralEnvironments(
            int? projectId,
            string? state,
            ClaimsPrincipal user) =>
            _environmentsPersistentSource.GetEphemeralEnvironments(projectId, state, user);

        public async Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ProvisionAsync(
            EphemeralEnvironmentProvisionRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var planOutcome = await _planBuilder.BuildProvisionPlanAsync(request, user, cancellationToken);
            if (planOutcome.Kind != EphemeralOutcomeKind.Ok)
            {
                return new EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>(
                    planOutcome.Kind, ErrorMessage: planOutcome.ErrorMessage);
            }

            return await ExecuteProvisionPlanAsync(planOutcome.Value!, user, cancellationToken);
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>> ExecuteProvisionPlanAsync(
            EphemeralProvisionPlan plan,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var username = _authorizer.GetUserFullDomainName(user);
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
            EphemeralProvisionPlan plan,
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
            EphemeralProvisionPlan plan,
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
            EphemeralProvisionPlan plan,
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
                        HasNonCatalogLifecycleComponents:
                            plan.ValidationComponents.Any(c => c.ComponentType != ComponentType.PowerShell && !EphemeralParameterResolver.IsCatalogTerraformComponent(c)) ||
                            (plan.TeardownComponents?.Any(c => c.ComponentType != ComponentType.PowerShell && !EphemeralParameterResolver.IsCatalogTerraformComponent(c)) ?? false)),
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
                AppendInheritedSharedHostNamesProperty(validationProps, plan.InheritedSharedHostNames);
                AppendPowerShellOverrideProperties(validationProps, plan);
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
            EphemeralProvisionPlan plan,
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
                },
                new()
                {
                    PropertyName = TerraformDestroyOperationConstants.EphemeralOperationPropertyName,
                    PropertyValue = TerraformDestroyOperationConstants.EphemeralOperationProvisionValue
                }
            };

            AppendInheritedSharedHostNamesProperty(props, plan.InheritedSharedHostNames);
            AppendPowerShellOverrideProperties(props, plan);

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

        private static void AppendInheritedSharedHostNamesProperty(
            List<RequestProperty> props,
            IReadOnlyCollection<string> inheritedSharedHostNames)
        {
            if (inheritedSharedHostNames.Count == 0)
            {
                return;
            }

            var distinctHosts = inheritedSharedHostNames
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(h => h.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (distinctHosts.Count == 0)
            {
                return;
            }

            props.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName,
                PropertyValue = string.Join(",", distinctHosts)
            });
        }

        private static void AppendPowerShellOverrideProperties(
            List<RequestProperty> props,
            EphemeralProvisionPlan plan)
        {
            if (!HasAnyPowerShellComponent(plan))
            {
                return;
            }

            var overrides = ResolvePowerShellOverrides(plan);
            if (overrides is null)
            {
                return;
            }

            var existingPropNames = props
                .Where(p => !string.IsNullOrWhiteSpace(p.PropertyName))
                .Select(p => p.PropertyName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in overrides)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value is null)
                {
                    continue;
                }

                var trimmedKey = kvp.Key.Trim();
                if (!ShouldAppendPowerShellOverride(trimmedKey, plan, existingPropNames))
                {
                    continue;
                }

                props.Add(new RequestProperty
                {
                    PropertyName = trimmedKey,
                    PropertyValue = kvp.Value,
                    IsSensitive = false
                });
            }
        }

        private static bool HasAnyPowerShellComponent(EphemeralProvisionPlan plan) =>
            plan.ProvisionComponents.Any(c => c.ComponentType == ComponentType.PowerShell) ||
            plan.ValidationComponents.Any(c => c.ComponentType == ComponentType.PowerShell) ||
            (plan.TeardownComponents?.Any(c => c.ComponentType == ComponentType.PowerShell) ?? false);

        private static IEnumerable<KeyValuePair<string, string?>>? ResolvePowerShellOverrides(
            EphemeralProvisionPlan plan)
        {
            if (plan.MergedOverrides is not null)
            {
                return plan.MergedOverrides;
            }

            return plan.Request.ParameterOverrides is { Count: > 0 }
                ? plan.Request.ParameterOverrides.Select(kvp => new KeyValuePair<string, string?>(kvp.Key, kvp.Value))
                : null;
        }

        private static bool ShouldAppendPowerShellOverride(
            string trimmedKey,
            EphemeralProvisionPlan plan,
            HashSet<string> existingPropNames)
        {
            if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(trimmedKey) ||
                EphemeralParameterResolver.IsLikelySensitiveParameterName(trimmedKey) ||
                EphemeralParameterResolver.IsPowerShellAutomaticOrPreferenceVariable(trimmedKey))
            {
                return false;
            }

            var isCatalogTerraformParam = plan.CatalogInputs.Any(input =>
                input.Manifest.Parameters.Any(p =>
                    EphemeralParameterResolver.DoesOverrideKeyTargetParameter(trimmedKey, input.Component.ComponentName, p.Name)));
            return !isCatalogTerraformParam && existingPropNames.Add(trimmedKey);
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
    }
}
