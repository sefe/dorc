using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.Terraform;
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
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralTeardownCoordinator(
            ILogger<EphemeralTeardownCoordinator> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralRequestSubmitter requestSubmitter)
            : this(
                log,
                environmentsPersistentSource,
                environmentTemplatesPersistentSource,
                requestsPersistentSource,
                teardownPlanner,
                authorizer,
                requestSubmitter,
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
            Func<DateTimeOffset>? timeProvider)
        {
            _log = log;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _teardownPlanner = teardownPlanner;
            _authorizer = authorizer;
            _requestSubmitter = requestSubmitter;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        internal static bool ShouldDeleteMetadataAfterTeardown(EphemeralEnvironmentTeardownRequestApiModel? request) =>
            request is null
            || !request.RetainMetadataAfterTeardown
            || request.ForceDeleteMetadataOnNoComponents;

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
                var shouldDeleteMetadata = ShouldDeleteMetadataAfterTeardown(request);

                if (hasInFlightCancelling)
                {
                    return DeferTeardownUntilCancellationSettles(environment, shouldDeleteMetadata, response);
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
                    await SubmitDestroyBatchesAsync(environment, plan.ProjectBatches, shouldDeleteMetadata, response, user, cancellationToken);
                }
                else
                {
                    FinalizeNoComponentTeardown(environment, shouldDeleteMetadata, response);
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
            var username = _authorizer.GetUserFullDomainName(user);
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
            bool shouldDeleteMetadata,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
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
            var batchCorrelationId = projectBatches.Count > 1 ? Guid.NewGuid().ToString("N") : null;

            foreach (var batch in projectBatches)
            {
                var provisionedRequestProps = _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(
                    environment.EnvironmentId,
                    batch.Project.ProjectName);
                var destroyProps = EphemeralTeardownPlanner.BuildDestroyBatchProperties(
                    environment.EnvironmentId,
                    batch,
                    provisionedRequestProps,
                    projectBatches.Count,
                    shouldDeleteAfterDestroy,
                    batchCorrelationId,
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

            if (response.DestroyRequestIds.Count > 1)
            {
                EphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(
                    _requestsPersistentSource,
                    response.DestroyRequestIds,
                    batchCorrelationId);
            }
        }

        private void FinalizeNoComponentTeardown(
            EnvironmentApiModel environment,
            bool shouldDeleteMetadata,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            if (shouldDeleteMetadata)
            {
                var deleted = _environmentsPersistentSource.DeleteEnvironmentInternal(environment.EnvironmentId);
                if (!deleted)
                {
                    MarkTeardownFailed(environment);
                    response.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
                    response.EnvironmentDeleted = false;
                    return;
                }

                response.EphemeralState = EphemeralEnvironmentStates.TornDown;
                response.EnvironmentDeleted = true;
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
            if (environment.EnvironmentId > 0)
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TeardownFailed);
            }
            else
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentName,
                    EphemeralEnvironmentStates.TeardownFailed);
            }
        }
    }
}
