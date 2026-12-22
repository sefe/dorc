using System.Runtime.ExceptionServices;
using Dorc.ApiModel;
using Dorc.Core.HighAvailability;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor
{
    public sealed class EphemeralEnvironmentReaper : BackgroundService
    {
        public const string ReaperLockKey = "lock:ephemeral-environment-reaper";
        public const int ReaperLockLeaseTimeMs = 30000;
        public const string ReaperActor = "system:ephemeral-reaper";
        public const string DestroyBatchCorrelationPropertyName = TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName;
        internal const int MaxTrackedAlertEnvironmentIds = EphemeralTeardownAlertDispatcher.MaxTrackedAlertEnvironmentIds;

        private readonly ILogger<EphemeralEnvironmentReaper> _logger;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEphemeralRequestActivityReader _requestActivityReader;
        private readonly IDistributedLockService _distributedLockService;
        private readonly IEphemeralTeardownAlertDispatcher _alertDispatcher;
        private readonly IEphemeralDestroyBatchSubmitter _destroyBatchSubmitter;

        internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(1);

        public Action<EnvironmentApiModel, string>? OnTeardownFailedAlert
        {
            get => _alertDispatcher.OnTeardownFailedAlert;
            set => _alertDispatcher.OnTeardownFailedAlert = value;
        }

        public EphemeralEnvironmentReaper(
            ILogger<EphemeralEnvironmentReaper> logger,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEphemeralRequestActivityReader requestActivityReader,
            IDistributedLockService distributedLockService,
            IEphemeralTeardownAlertDispatcher alertDispatcher,
            IEphemeralDestroyBatchSubmitter destroyBatchSubmitter)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(environmentsPersistentSource);
            ArgumentNullException.ThrowIfNull(requestActivityReader);
            ArgumentNullException.ThrowIfNull(distributedLockService);
            ArgumentNullException.ThrowIfNull(alertDispatcher);
            ArgumentNullException.ThrowIfNull(destroyBatchSubmitter);

            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestActivityReader = requestActivityReader;
            _distributedLockService = distributedLockService;
            _alertDispatcher = alertDispatcher;
            _destroyBatchSubmitter = destroyBatchSubmitter;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("EphemeralEnvironmentReaper started.");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    try
                    {
                        await ReapExpiredEnvironmentsAsync(DateTime.UtcNow, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogError(ex, "Unhandled error during ephemeral environment reaper tick.");
                    }

                    await Task.Delay(PollInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }

            _logger.LogInformation("EphemeralEnvironmentReaper stopped.");
        }

        public async Task ReapExpiredEnvironmentsAsync(DateTime utcNow, CancellationToken cancellationToken)
        {
            IDistributedLock? lockHandle = null;
            if (_distributedLockService.IsEnabled)
            {
                lockHandle = await _distributedLockService.TryAcquireLockAsync(
                    ReaperLockKey,
                    ReaperLockLeaseTimeMs,
                    cancellationToken);

                if (lockHandle is null)
                {
                    _logger.LogDebug(
                        "Skipping ephemeral reaper tick because distributed lock '{LockKey}' is held by another instance.",
                        ReaperLockKey);
                    return;
                }
            }

            await using (lockHandle)
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    lockHandle?.LockLostToken ?? CancellationToken.None);

                var expiredEnvironments = _environmentsPersistentSource.GetExpiredEphemeralEnvironments(
                    utcNow,
                    allowReclaimStrandedTearingDown: true);

                foreach (var environment in expiredEnvironments)
                {
                    if (linkedCts.Token.IsCancellationRequested)
                    {
                        _logger.LogWarning("Aborting ephemeral reaper tick because cancellation or distributed lock loss was signalled.");
                        return;
                    }

                    if (!environment.IsEphemeral || environment.EnvironmentIsProd)
                    {
                        _logger.LogWarning(
                            "Skipping non-ephemeral or production environment '{EnvironmentName}' returned in expired ephemeral query.",
                            environment.EnvironmentName);
                        continue;
                    }

                    try
                    {
                        await ReapSingleEnvironmentAsync(environment, utcNow, linkedCts.Token);
                    }
                    catch (OperationCanceledException) when (linkedCts.Token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogWarning("Aborting ephemeral reaper tick because distributed lock loss was signalled.");
                        return;
                    }
                }

                var failedEnvironments = _environmentsPersistentSource
                    .GetEphemeralEnvironments(state: EphemeralEnvironmentStates.TeardownFailed)
                    .ToList();
                await _alertDispatcher.EmitAlertsForTeardownFailedEnvironmentsAsync(failedEnvironments, linkedCts.Token);
            }
        }

        private async Task ReapSingleEnvironmentAsync(
            EnvironmentApiModel environment,
            DateTime utcNow,
            CancellationToken cancellationToken)
        {
            try
            {
                if (!TryClaimEnvironmentForTeardown(environment, utcNow))
                {
                    return;
                }

                // Always take a fresh post-claim snapshot so any request that became active
                // before the atomic claim committed is observed before cancellation or deletion.
                var postClaimRequests = _requestActivityReader.GetNonTerminalRequestsForEnvironment(environment.EnvironmentName);

                var deferredForCancellation = CancelInFlightNonDestroyRequests(environment.EnvironmentName, postClaimRequests);

                // Always re-read non-terminal requests after cancelling so any request that transitioned
                // to Running/Cancelling or any destroy request submitted concurrently is observed before teardown.
                var postCancelRequests = _requestActivityReader.GetNonTerminalRequestsForEnvironment(environment.EnvironmentName);

                if (deferredForCancellation ||
                    HasActiveNonDestroyRequests(environment.EnvironmentName, postCancelRequests))
                {
                    _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                    _logger.LogInformation(
                        "Deferring teardown for expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) while in-flight non-destroy requests finish cancelling.",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                    return;
                }

                if (_requestActivityReader.HasActiveDestroyRequest(environment.EnvironmentName, postCancelRequests))
                {
                    _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                    _logger.LogDebug(
                        "Deferring teardown for expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) because an active destroy request is already in flight.",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                    return;
                }

                var teardownPlan = _destroyBatchSubmitter.ResolveTeardownPlan(environment);

                if (teardownPlan.HasUnresolvedDurableComponents)
                {
                    _environmentsPersistentSource.UpdateEphemeralState(
                        environment.EnvironmentId,
                        EphemeralEnvironmentStates.TeardownFailed);
                    await _alertDispatcher.EmitTeardownFailedAlertOnceAsync(
                        environment,
                        $"Provisioned Terraform component IDs for ephemeral environment '{environment.EnvironmentName}' could not be resolved across any mapped project.",
                        cancellationToken);
                    return;
                }

                var retainMetadataAfterTeardown = EphemeralTeardownSentinels.ShouldRetainMetadataForDeferredTeardown(environment.ExpiresAtUtc);
                var forceDeleteMetadataOnNoComponents = EphemeralTeardownSentinels.ShouldForceDeleteOnNoComponentsForDeferredTeardown(environment.ExpiresAtUtc);
                if (teardownPlan.ProjectBatches.Count == 0)
                {
                    await HandleEmptyTeardownPlanAsync(
                        environment,
                        retainMetadataAfterTeardown,
                        forceDeleteMetadataOnNoComponents,
                        cancellationToken);
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var submissionResult = await _destroyBatchSubmitter.SubmitDestroyBatchesAsync(
                    environment,
                    teardownPlan.ProjectBatches,
                    retainMetadataAfterTeardown,
                    ReaperActor,
                    cancellationToken);

                if (submissionResult.Failure is not null)
                {
                    if (submissionResult.SubmittedRequestIds.Count > 0)
                    {
                        var deferredSentinel = EphemeralTeardownSentinels.GetDeferredTeardownSentinel(
                            retainMetadataAfterTeardown,
                            forceDeleteMetadataOnNoComponents);
                        _environmentsPersistentSource.UpdateEphemeralState(
                            environment.EnvironmentId,
                            EphemeralEnvironmentStates.TearingDown,
                            deferredSentinel);
                        _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                        _logger.LogError(
                            submissionResult.Failure,
                            "Partial TTL teardown submission failure for ephemeral environment '{EnvironmentName}' ({EnvironmentId}) after submitting {SubmittedCount} destroy request(s); keeping state TearingDown while earlier batches run.",
                            environment.EnvironmentName,
                            environment.EnvironmentId,
                            submissionResult.SubmittedRequestIds.Count);
                        return;
                    }

                    ExceptionDispatchInfo.Capture(submissionResult.Failure).Throw();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TeardownFailed);

                await _alertDispatcher.EmitTeardownFailedAlertOnceAsync(
                    environment,
                    $"TTL teardown submission failed for ephemeral environment '{environment.EnvironmentName}': {ex.Message}",
                    cancellationToken);
            }
        }

        private bool TryClaimEnvironmentForTeardown(
            EnvironmentApiModel environment,
            DateTime utcNow)
        {
            var isStrandedTearingDown = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TearingDown,
                StringComparison.OrdinalIgnoreCase);
            var isTeardownFailed = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TeardownFailed,
                StringComparison.OrdinalIgnoreCase);

            if (isStrandedTearingDown || isTeardownFailed)
            {
                var preClaimRequests = _requestActivityReader.GetNonTerminalRequestsForEnvironment(environment.EnvironmentName);
                if (_requestActivityReader.HasActiveDestroyRequest(environment.EnvironmentName, preClaimRequests))
                {
                    if (isStrandedTearingDown)
                    {
                        _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                    }

                    _logger.LogDebug(
                        "Skipping expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) in {EphemeralState} because an active destroy request is already in flight.",
                        environment.EnvironmentName,
                        environment.EnvironmentId,
                        environment.EphemeralState);
                    return false;
                }
            }

            var claimed = isStrandedTearingDown
                ? _environmentsPersistentSource.TryClaimExpiredEphemeralEnvironmentForTeardown(
                    environment.EnvironmentId,
                    utcNow,
                    allowReclaimStrandedTearingDown: true)
                : _environmentsPersistentSource.TryClaimExpiredEphemeralEnvironmentForTeardown(
                    environment.EnvironmentId,
                    utcNow);

            if (!claimed)
            {
                _logger.LogInformation(
                    "Skipping expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) because atomic teardown claim returned false.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                return false;
            }

            return true;
        }

        private bool CancelInFlightNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            var decisions = _requestActivityReader.SelectInFlightNonDestroyRequests(environmentName, nonTerminalRequests);
            var hasInFlightCancellingRequests = _destroyBatchSubmitter.CancelInFlightNonDestroyRequests(decisions, ReaperActor);

            return hasInFlightCancellingRequests
                || _requestActivityReader.HasInFlightCancellingNonDestroyRequests(environmentName, nonTerminalRequests);
        }

        private bool HasActiveNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            if (_requestActivityReader.HasInFlightCancellingNonDestroyRequests(environmentName, nonTerminalRequests))
            {
                return true;
            }

            var remainingDecisions = _requestActivityReader.SelectInFlightNonDestroyRequests(environmentName, nonTerminalRequests);
            return remainingDecisions.Any(d => d.RequiresWaitForCancellation);
        }

        private async Task HandleEmptyTeardownPlanAsync(
            EnvironmentApiModel environment,
            bool retainMetadataAfterTeardown,
            bool forceDeleteMetadataOnNoComponents,
            CancellationToken cancellationToken)
        {
            if (retainMetadataAfterTeardown && !forceDeleteMetadataOnNoComponents)
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TornDown);
                _logger.LogInformation(
                    "Expired ephemeral environment '{EnvironmentName}' had no Terraform components and was marked TornDown with metadata retained.",
                    environment.EnvironmentName);
                return;
            }

            if (!_environmentsPersistentSource.DeleteEnvironmentInternal(environment.EnvironmentId))
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TeardownFailed);
                await _alertDispatcher.EmitTeardownFailedAlertOnceAsync(
                    environment,
                    $"Failed to delete expired ephemeral environment '{environment.EnvironmentName}' metadata during empty teardown.",
                    cancellationToken);
                return;
            }

            _logger.LogInformation(
                "Expired ephemeral environment '{EnvironmentName}' had no Terraform components and was cleaned up.",
                environment.EnvironmentName);
        }
    }
}
