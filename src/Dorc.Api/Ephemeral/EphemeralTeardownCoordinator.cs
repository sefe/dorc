using System.Globalization;
using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.Terraform;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralTeardownCoordinator
    {
        Task<EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>> TeardownAsync(
            string environmentName,
            EphemeralEnvironmentTeardownRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralTeardownCoordinator : IEphemeralTeardownCoordinator
    {
        private readonly ILogger<EphemeralTeardownCoordinator> _log;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IEphemeralTeardownPlanner _teardownPlanner;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralRequestSubmitter _requestSubmitter;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralTeardownCoordinator(
            ILogger<EphemeralTeardownCoordinator> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralRequestSubmitter requestSubmitter,
            IClaimsPrincipalReader claimsPrincipalReader)
            : this(
                log,
                environmentsPersistentSource,
                environmentTemplatesPersistentSource,
                requestsPersistentSource,
                teardownPlanner,
                authorizer,
                requestSubmitter,
                claimsPrincipalReader,
                timeProvider: null)
        {
        }

        internal EphemeralTeardownCoordinator(
            ILogger<EphemeralTeardownCoordinator> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralRequestSubmitter requestSubmitter,
            IClaimsPrincipalReader claimsPrincipalReader,
            Func<DateTimeOffset>? timeProvider)
        {
            _log = log;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _teardownPlanner = teardownPlanner;
            _authorizer = authorizer;
            _requestSubmitter = requestSubmitter;
            _claimsPrincipalReader = claimsPrincipalReader;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>> TeardownAsync(
            string environmentName,
            EphemeralEnvironmentTeardownRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var sanitizedName = environmentName.Trim().ReplaceLineEndings(string.Empty);
            var environment = _environmentsPersistentSource.GetEnvironment(sanitizedName);
            var precheckError = ValidateTeardownEligibility(sanitizedName, environment, user);
            if (precheckError is not null)
            {
                return precheckError;
            }

            if (!TryClaimForTeardown(environment!))
            {
                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Conflict(
                    "Environment is already tearing down or torn down.");
            }

            return await ExecuteClaimedTeardownAsync(environment!, request, user, cancellationToken);
        }

        private EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>? ValidateTeardownEligibility(
            string sanitizedName,
            EnvironmentApiModel? environment,
            ClaimsPrincipal user)
        {
            if (environment is null)
            {
                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.NotFound(
                    $"Environment '{sanitizedName}' was not found.");
            }

            if (!environment.IsEphemeral || environment.EnvironmentIsProd)
            {
                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.BadRequest(
                    "Only non-production ephemeral environments can be torn down.");
            }

            return _authorizer.CanModifyEnvironment(user, environment.EnvironmentName)
                ? null
                : EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Forbidden();
        }

        private bool TryClaimForTeardown(EnvironmentApiModel environment)
        {
            var isStrandedTearingDown = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TearingDown,
                StringComparison.OrdinalIgnoreCase);
            var hasActiveDestroy = isStrandedTearingDown &&
                _teardownPlanner.HasActiveDestroyRequest(environment.EnvironmentName);

            if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase) ||
                (isStrandedTearingDown && hasActiveDestroy))
            {
                return false;
            }

            return _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                environment.EnvironmentId,
                requireExpired: false,
                _timeProvider().UtcDateTime,
                out _,
                allowReclaimStrandedTearingDown: isStrandedTearingDown);
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>> ExecuteClaimedTeardownAsync(
            EnvironmentApiModel environment,
            EphemeralEnvironmentTeardownRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var response = new EphemeralEnvironmentTeardownResponseApiModel
            {
                EnvironmentName = environment.EnvironmentName,
                EphemeralState = EphemeralEnvironmentStates.TearingDown
            };

            try
            {
                var hasInFlightCancelling = CancelInFlightNonDestroyRequests(environment, user, response);
                var shouldDeleteAfterDestroy = request?.RetainMetadataAfterTeardown != true;

                if (hasInFlightCancelling)
                {
                    return DeferTeardownUntilCancellationSettles(environment, request, response);
                }

                var template = environment.TemplateId.HasValue
                    ? _environmentTemplatesPersistentSource.GetTemplateById(environment.TemplateId.Value)
                    : null;
                var plan = _teardownPlanner.ResolveTeardownPlan(environment, template);
                if (plan.HasUnresolvedDurableComponents)
                {
                    return MarkUnresolvedTeardownFailed(environment, response);
                }

                if (plan.ProjectBatches.Count > 0)
                {
                    await SubmitDestroyBatchesAsync(environment, plan.ProjectBatches, shouldDeleteAfterDestroy, response, user, cancellationToken);
                }
                else
                {
                    FinalizeNoComponentTeardown(environment, request, response);
                }

                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Ok(response);
            }
            catch (Exception ex)
            {
                _log.LogError(
                    ex,
                    "Teardown failed for ephemeral environment '{EnvironmentName}' ({EnvironmentId}); transitioning state to TeardownFailed.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                MarkTeardownFailed(environment);
                throw;
            }
        }

        private bool CancelInFlightNonDestroyRequests(
            EnvironmentApiModel environment,
            ClaimsPrincipal user,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            var username = _claimsPrincipalReader.GetUserFullDomainName(user);
            var decisions = _teardownPlanner.SelectInFlightNonDestroyRequests(environment.EnvironmentName);
            var hasInFlightCancelling = false;

            foreach (var decision in decisions)
            {
                hasInFlightCancelling |= decision.RequiresWaitForCancellation;
                if (decision.NextStatus is { } nextStatus)
                {
                    _requestsPersistentSource.UpdateRequestStatus(
                        decision.Request.Id,
                        nextStatus,
                        username,
                        _timeProvider());
                    response.CancelledRequestIds.Add(decision.Request.Id);
                }
            }

            return hasInFlightCancelling ||
                   _teardownPlanner.HasInFlightCancellingNonDestroyRequests(environment.EnvironmentName);
        }

        private EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel> DeferTeardownUntilCancellationSettles(
            EnvironmentApiModel environment,
            EphemeralEnvironmentTeardownRequestApiModel? request,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            var shouldDeleteMetadata = request is null
                || request.ForceDeleteMetadataOnNoComponents
                || !request.RetainMetadataAfterTeardown;
            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentId,
                EphemeralEnvironmentStates.TearingDown,
                expiresAtUtc: shouldDeleteMetadata ? DateTime.UnixEpoch.AddSeconds(1) : DateTime.UnixEpoch);
            response.EphemeralState = EphemeralEnvironmentStates.TearingDown;
            response.EnvironmentDeleted = false;
            return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Ok(response);
        }

        private EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel> MarkUnresolvedTeardownFailed(
            EnvironmentApiModel environment,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            MarkTeardownFailed(environment);
            response.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Conflict(
                "Provisioned Terraform components could not be resolved for teardown; environment marked TeardownFailed.");
        }

        private async Task SubmitDestroyBatchesAsync(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool shouldDeleteAfterDestroy,
            EphemeralEnvironmentTeardownResponseApiModel response,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            foreach (var batch in projectBatches)
            {
                var destroyProps = BuildDestroyRequestProperties(
                    environment.EnvironmentId,
                    batch,
                    projectBatches.Count,
                    shouldDeleteAfterDestroy,
                    response.DestroyRequestIds);
                var submittedDestroyId = await _requestSubmitter.SubmitAsync(
                    new EphemeralComponentSubmission(
                        batch.Project,
                        environment.EnvironmentName,
                        batch.Components,
                        destroyProps,
                        environment.EnvironmentId,
                        IsDestroy: true),
                    user,
                    cancellationToken);
                response.DestroyRequestId = submittedDestroyId;
                response.DestroyRequestIds.Add(submittedDestroyId);
            }
        }

        private List<RequestProperty> BuildDestroyRequestProperties(
            int environmentId,
            EphemeralTeardownBatch batch,
            int totalBatchCount,
            bool shouldDeleteAfterDestroy,
            List<int> priorDestroyRequestIds)
        {
            var provisionedRequestProps = _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(
                environmentId,
                batch.Project.ProjectName);
            var destroyProps = new List<RequestProperty>(provisionedRequestProps)
            {
                new() { PropertyName = TerraformDestroyOperationConstants.PropertyName, PropertyValue = TerraformDestroyOperationConstants.DestroyValue },
                new() { PropertyName = TerraformDestroyOperationConstants.IsDestroyPropertyName, PropertyValue = "true" },
                new() { PropertyName = TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName, PropertyValue = "true" },
                new()
                {
                    PropertyName = TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName,
                    PropertyValue = string.Join(",", batch.Components.Select(c => c.ComponentId))
                },
                new()
                {
                    PropertyName = TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName,
                    PropertyValue = shouldDeleteAfterDestroy ? "true" : "false"
                }
            };

            if (totalBatchCount > 1)
            {
                destroyProps.Add(new RequestProperty
                {
                    PropertyName = TerraformDestroyOperationConstants.DestroyBatchCountPropertyName,
                    PropertyValue = totalBatchCount.ToString(CultureInfo.InvariantCulture)
                });
                if (priorDestroyRequestIds.Count > 0)
                {
                    destroyProps.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                        PropertyValue = string.Join(",", priorDestroyRequestIds)
                    });
                }
            }

            return destroyProps;
        }

        private void FinalizeNoComponentTeardown(
            EnvironmentApiModel environment,
            EphemeralEnvironmentTeardownRequestApiModel? request,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            var shouldDeleteNoComponents = request is null
                || request.ForceDeleteMetadataOnNoComponents
                || !request.RetainMetadataAfterTeardown;

            if (shouldDeleteNoComponents)
            {
                var deleted = _environmentsPersistentSource.DeleteEnvironmentInternal(environment.EnvironmentId);
                if (!deleted)
                {
                    _environmentsPersistentSource.UpdateEphemeralState(
                        environment.EnvironmentId,
                        EphemeralEnvironmentStates.TornDown);
                }

                response.EphemeralState = EphemeralEnvironmentStates.TornDown;
                response.EnvironmentDeleted = deleted;
                return;
            }

            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentId,
                EphemeralEnvironmentStates.TornDown);
            response.EphemeralState = EphemeralEnvironmentStates.TornDown;
            response.EnvironmentDeleted = false;
        }

        private void MarkTeardownFailed(EnvironmentApiModel environment)
        {
            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentName,
                EphemeralEnvironmentStates.TeardownFailed);
            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentId,
                EphemeralEnvironmentStates.TeardownFailed);
        }
    }
}
