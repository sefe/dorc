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
        private readonly IEphemeralTeardownPlanner _teardownPlanner;
        private readonly IEphemeralRequestActivityReader _requestActivityReader;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly IEphemeralRequestSubmitter _requestSubmitter;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralTeardownCoordinator(
            ILogger<EphemeralTeardownCoordinator> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IEphemeralRequestActivityReader requestActivityReader,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralRequestSubmitter requestSubmitter)
            : this(
                log,
                environmentsPersistentSource,
                environmentTemplatesPersistentSource,
                teardownPlanner,
                requestActivityReader,
                authorizer,
                requestSubmitter,
                timeProvider: null)
        {
        }

        internal EphemeralTeardownCoordinator(
            ILogger<EphemeralTeardownCoordinator> log,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IEphemeralRequestActivityReader requestActivityReader,
            IEphemeralAccessAuthorizer authorizer,
            IEphemeralRequestSubmitter requestSubmitter,
            Func<DateTimeOffset>? timeProvider)
        {
            _log = log;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _teardownPlanner = teardownPlanner;
            _requestActivityReader = requestActivityReader;
            _authorizer = authorizer;
            _requestSubmitter = requestSubmitter;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        internal static bool ShouldDeleteMetadataAfterTeardown(
            bool retainMetadata,
            bool forceDeleteOnNoComponents,
            bool hasDestroyBatches) =>
            hasDestroyBatches
                ? !retainMetadata
                : !retainMetadata || forceDeleteOnNoComponents;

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

            var retainMetadata = request?.RetainMetadataAfterTeardown == true;
            var forceDeleteOnNoComponents = request?.ForceDeleteMetadataOnNoComponents == true;
            var policySentinel = EphemeralTeardownSentinels.GetDeferredTeardownSentinel(
                retainMetadata,
                forceDeleteOnNoComponents);

            if (!TryClaimForTeardown(environment!, policySentinel))
            {
                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Conflict(
                    "Environment is already tearing down or torn down.");
            }

            return await ExecuteClaimedTeardownAsync(
                environment!,
                retainMetadata,
                forceDeleteOnNoComponents,
                user,
                cancellationToken);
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

        private bool TryClaimForTeardown(EnvironmentApiModel environment, DateTime policySentinel)
        {
            var isStrandedTearingDown = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TearingDown,
                StringComparison.OrdinalIgnoreCase);
            var isTeardownFailed = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TeardownFailed,
                StringComparison.OrdinalIgnoreCase);
            var hasActiveDestroy = (isStrandedTearingDown || isTeardownFailed) &&
                _requestActivityReader.HasActiveDestroyRequest(environment.EnvironmentName);

            if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase) ||
                hasActiveDestroy)
            {
                return false;
            }

            return _environmentsPersistentSource.TryClaimEphemeralEnvironmentForTeardown(
                environment.EnvironmentId,
                requireExpired: false,
                _timeProvider().UtcDateTime,
                out _,
                allowReclaimStrandedTearingDown: isStrandedTearingDown,
                claimExpiresAtUtc: policySentinel);
        }

        private async Task<EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>> ExecuteClaimedTeardownAsync(
            EnvironmentApiModel environment,
            bool retainMetadata,
            bool forceDeleteOnNoComponents,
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

                if (hasInFlightCancelling)
                {
                    return DeferTeardownUntilCancellationSettles(response);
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
                    var shouldDeleteMetadata = ShouldDeleteMetadataAfterTeardown(
                        retainMetadata,
                        forceDeleteOnNoComponents,
                        hasDestroyBatches: true);
                    await SubmitDestroyBatchesAsync(environment, plan.ProjectBatches, shouldDeleteMetadata, response, user, cancellationToken);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var shouldDeleteMetadata = ShouldDeleteMetadataAfterTeardown(
                        retainMetadata,
                        forceDeleteOnNoComponents,
                        hasDestroyBatches: false);
                    FinalizeNoComponentTeardown(environment, shouldDeleteMetadata, response);
                }

                return EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel>.Ok(response);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _log.LogWarning(
                    "Teardown for ephemeral environment '{EnvironmentName}' ({EnvironmentId}) was cancelled; keeping state TearingDown for retry/reaper.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                throw;
            }
            catch (Exception ex)
            {
                if (response.DestroyRequestIds.Count > 0)
                {
                    _log.LogError(
                        ex,
                        "Teardown batch submission failed after {SubmittedBatchCount} destroy batch(es) were already submitted for ephemeral environment '{EnvironmentName}' ({EnvironmentId}); keeping state TearingDown while in-flight destroy batches complete.",
                        response.DestroyRequestIds.Count,
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                }
                else
                {
                    _log.LogError(
                        ex,
                        "Teardown failed for ephemeral environment '{EnvironmentName}' ({EnvironmentId}); transitioning state to TeardownFailed.",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                    MarkTeardownFailed(environment);
                }

                throw;
            }
        }

        private bool CancelInFlightNonDestroyRequests(
            EnvironmentApiModel environment,
            ClaimsPrincipal user,
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
            var decisions = _requestActivityReader.SelectInFlightNonDestroyRequests(environment.EnvironmentName);
            var hasInFlightCancelling = false;

            foreach (var decision in decisions)
            {
                hasInFlightCancelling |= decision.RequiresWaitForCancellation;
                if (decision.NextStatus is { } nextStatus)
                {
                    _requestSubmitter.CancelRequest(decision.Request.Id, nextStatus, user);
                    response.CancelledRequestIds.Add(decision.Request.Id);
                }
            }

            return hasInFlightCancelling ||
                   _requestActivityReader.HasInFlightCancellingNonDestroyRequests(environment.EnvironmentName);
        }

        private static EphemeralOutcome<EphemeralEnvironmentTeardownResponseApiModel> DeferTeardownUntilCancellationSettles(
            EphemeralEnvironmentTeardownResponseApiModel response)
        {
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
                var provisionedRequestProps = _requestSubmitter.GetProvisionedRequestProperties(
                    environment.EnvironmentId,
                    batch.Project.ProjectName);
                var destroyProps = _teardownPlanner.BuildDestroyBatchProperties(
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
                _teardownPlanner.BackfillSiblingDestroyRequestIds(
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
