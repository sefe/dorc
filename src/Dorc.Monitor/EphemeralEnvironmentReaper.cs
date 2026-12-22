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
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IEphemeralTeardownPlanner _teardownPlanner;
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
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IDistributedLockService distributedLockService,
            IEphemeralTeardownAlertDispatcher alertDispatcher,
            IEphemeralDestroyBatchSubmitter destroyBatchSubmitter)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(environmentsPersistentSource);
            ArgumentNullException.ThrowIfNull(environmentTemplatesPersistentSource);
            ArgumentNullException.ThrowIfNull(teardownPlanner);
            ArgumentNullException.ThrowIfNull(distributedLockService);
            ArgumentNullException.ThrowIfNull(alertDispatcher);
            ArgumentNullException.ThrowIfNull(destroyBatchSubmitter);

            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _teardownPlanner = teardownPlanner;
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
                var nonTerminalRequests = _teardownPlanner.GetNonTerminalRequestsForEnvironment(environment.EnvironmentName);

                if (!TryClaimEnvironmentForTeardown(environment, utcNow, nonTerminalRequests))
                {
                    return;
                }

                if (CancelInFlightNonDestroyRequests(environment.EnvironmentName, nonTerminalRequests))
                {
                    _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                    _logger.LogInformation(
                        "Deferring teardown for expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) while in-flight non-destroy requests finish cancelling.",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                    return;
                }

                var template = environment.TemplateId.HasValue
                    ? _environmentTemplatesPersistentSource.GetTemplateById(environment.TemplateId.Value)
                    : null;

                var teardownPlan = _teardownPlanner.ResolveTeardownPlan(
                    environment,
                    template,
                    includeInventoryAndStatusFallback: true);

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

                var retainMetadataAfterTeardown = environment.ExpiresAtUtc == DateTime.UnixEpoch;
                if (teardownPlan.ProjectBatches.Count == 0)
                {
                    await HandleEmptyTeardownPlanAsync(environment, retainMetadataAfterTeardown, cancellationToken);
                    return;
                }

                cancellationToken.ThrowIfCancellationRequested();

                _destroyBatchSubmitter.SubmitDestroyBatches(
                    environment,
                    teardownPlan.ProjectBatches,
                    retainMetadataAfterTeardown,
                    ReaperActor);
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
            DateTime utcNow,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            var isStrandedTearingDown = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TearingDown,
                StringComparison.OrdinalIgnoreCase);

            if (isStrandedTearingDown && _teardownPlanner.HasActiveDestroyRequest(environment.EnvironmentName, nonTerminalRequests))
            {
                _environmentsPersistentSource.RenewEphemeralTeardownClaim(environment.EnvironmentId, utcNow);
                _logger.LogDebug(
                    "Skipping expired ephemeral environment '{EnvironmentName}' ({EnvironmentId}) in TearingDown because an active destroy request is already in flight.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                return false;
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
            var decisions = _teardownPlanner.SelectInFlightNonDestroyRequests(environmentName, nonTerminalRequests);
            var hasInFlightCancellingRequests = _destroyBatchSubmitter.CancelInFlightNonDestroyRequests(decisions, ReaperActor);

            return hasInFlightCancellingRequests
                || _teardownPlanner.HasInFlightCancellingNonDestroyRequests(environmentName, nonTerminalRequests);
        }

        private async Task HandleEmptyTeardownPlanAsync(
            EnvironmentApiModel environment,
            bool retainMetadataAfterTeardown,
            CancellationToken cancellationToken)
        {
            if (retainMetadataAfterTeardown)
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
