using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Core.HighAvailability;
using Dorc.Monitor.Notifications;
using Dorc.Monitor.RequestProcessors;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Dorc.Monitor
{
    internal class DeploymentRequestStateProcessor : IDeploymentRequestStateProcessor
    {
        private readonly ILogger logger;
        private readonly IServiceProvider serviceProvider;
        private readonly IDeploymentRequestProcessesPersistentSource processesPersistentSource;
        private readonly IRequestsPersistentSource requestsPersistentSource;
        private readonly IDeploymentEventsPublisher eventPublisher;
        private readonly IDistributedLockService distributedLockService;
        private readonly IDeploymentNotificationSink notificationSink;
        private readonly ILoggerFactory loggerFactory;

        private DeploymentRequestDetailSerializer serializer = new DeploymentRequestDetailSerializer();

        private bool disposedValue;
        private ConcurrentDictionary<string, int> environmentRequestIdRunning = new ConcurrentDictionary<string, int>();
        private readonly ConcurrentDictionary<string, DateTime> environmentLockBackoff = new ConcurrentDictionary<string, DateTime>();
        private readonly ConcurrentDictionary<string, HashSet<int>> pendingOrphanRecoveryByEnv = new ConcurrentDictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        // Internal (not private) so the unit tests can pin the backoff window.
        internal static readonly TimeSpan LockBackoffDuration = TimeSpan.FromSeconds(30);
        private const int EnvironmentLockAcquireTimeoutMs = 300000;

        // Test hook: invoked when a fire-and-forget publish task is created.
        // Null in production (zero overhead). Tests assign a callback to collect tasks
        // for deterministic awaiting instead of fragile Task.Delay.
        internal Action<Task>? OnPublishTaskCreated;

        private enum Methods
        {
            Cancel,
            Abandon
        }

        public DeploymentRequestStateProcessor(
            ILogger<DeploymentRequestStateProcessor> logger,
            IServiceProvider serviceProvider,
            IDeploymentRequestProcessesPersistentSource processesPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IDeploymentEventsPublisher eventPublisher,
            IDistributedLockService distributedLockService,
            IDeploymentNotificationSink notificationSink,
            ILoggerFactory loggerFactory)
        {
            this.logger = logger;
            this.serviceProvider = serviceProvider;
            this.processesPersistentSource = processesPersistentSource;
            this.requestsPersistentSource = requestsPersistentSource;
            this.eventPublisher = eventPublisher;
            this.distributedLockService = distributedLockService;
            this.notificationSink = notificationSink;
            this.loggerFactory = loggerFactory;
        }

        /// <summary>
        /// Publishes a request status changed event in a fire-and-forget manner with error handling.
        /// Logs a warning if the publish fails instead of letting the exception go unobserved.
        /// </summary>
        private void PublishRequestStatusChangedSafe(DeploymentRequestEventData eventData)
        {
            var task = Task.Run(async () =>
            {
                try
                {
                    await this.eventPublisher.PublishRequestStatusChangedAsync(eventData);
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, "Failed to publish status event for request {RequestId}", eventData.RequestId);
                }
            });
            OnPublishTaskCreated?.Invoke(task);
        }

        private void FireNotification(
            DeploymentRequestApiModel request,
            string finalStatus,
            DateTimeOffset startedTime,
            DateTimeOffset completedTime)
        {
            DeploymentNotificationDispatch.FireAndForget(this.notificationSink, this.logger, request, finalStatus, startedTime, completedTime);
        }

        private void FireBatchNotification(
            IReadOnlyCollection<DeploymentRequestApiModel> requests,
            string finalStatus,
            DateTimeOffset completedTime)
        {
            DeploymentNotificationDispatch.FireAndForgetBatch(this.notificationSink, this.logger, requests, finalStatus, completedTime);
        }

        // NOTE: AbandonRequests handles truly stale requests (>24 hours in Running state).
        // In a dual-node HA scenario where BOTH monitors crash simultaneously, requests
        // will remain in Running state until this 24-hour threshold is reached. This is a
        // known limitation - accepted as a reasonable trade-off vs. the risk of incorrectly
        // cancelling another node's in-flight deployments.
        public void AbandonRequests(bool isProduction, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources, CancellationToken monitorCancellationToken)
        {
            var requestsToAbandon = this.requestsPersistentSource
                .GetRequestsWithStatus(DeploymentRequestStatus.Running, isProduction)
                .Where(runningRequest => runningRequest.RequestedTime != null
                    && (DateTimeOffset.Now - runningRequest.RequestedTime).Value.Days > 1)
                .OrderBy(runningRequest => runningRequest.Id)
                .Take(10)
                .ToList();

            SwitchRequestsStatus(
                requestsToAbandon,
                Methods.Abandon,
                DeploymentRequestStatus.Running,
                DeploymentRequestStatus.Abandoned,
                requestCancellationSources,
                monitorCancellationToken);
        }

        public void CancelRequests(bool isProduction, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources, CancellationToken monitorCancellationToken)
        {
            var requestsToCancel = this.requestsPersistentSource
                .GetRequestsWithStatus(DeploymentRequestStatus.Cancelling, isProduction)
                .OrderBy(cancellingRequest => cancellingRequest.Id)
                .Take(10)
                .ToList();

            int updatedCount = SwitchRequestsStatus(
                requestsToCancel,
                Methods.Cancel,
                DeploymentRequestStatus.Cancelling,
                DeploymentRequestStatus.Cancelled,
                requestCancellationSources,
                monitorCancellationToken);

            if (updatedCount > 0)
            {
                foreach (var status in new[]
                {
                    DeploymentResultStatus.Pending,
                    DeploymentResultStatus.WaitingConfirmation,
                    DeploymentResultStatus.Confirmed,
                    DeploymentResultStatus.Running
                })
                    SwitchDeploymentResultsStatus(
                        requestsToCancel,
                        Methods.Cancel,
                        status,
                        DeploymentResultStatus.Cancelled,
                        monitorCancellationToken);
            }
        }

        public void CancelStaleRequests(bool isProduction)
        {
            // S-004: Running requests are resumed as Pending rather than cancelled.
            // The previous Monitor instance must have exited before this instance starts, so all
            // runner processes from the previous run are already gone — no process cleanup needed.
            // Deployment results from the interrupted run are left in place; PendingRequestProcessor
            // fetches and reuses them on re-execution (U-5: deployments are idempotent).
            var runningRequests = this.requestsPersistentSource
                .GetRequestsWithStatus(DeploymentRequestStatus.Running, isProduction)
                .ToList();

            if (runningRequests.Count > 0)
            {
                var runningIdsString = string.Join(',', runningRequests.Select(r => r.Id));

                if (this.distributedLockService.IsEnabled)
                {
                    this.logger.LogWarning(
                        "Found {Count} requests in 'Running' state ({Ids}) with distributed locking enabled. " +
                        "Attempting per-environment lock acquisition so only orphaned requests (not held by an active peer Monitor) are resumed as Pending.",
                        runningRequests.Count, runningIdsString);

                    int resumedCount = 0;
                    var resumedIds = new List<int>();
                    foreach (var envGroup in runningRequests
                        .GroupBy(r => r.EnvironmentName, StringComparer.OrdinalIgnoreCase)
                        .Where(envGroup => !string.IsNullOrWhiteSpace(envGroup.Key)))
                    {
                        var resourceKey = $"env:{envGroup.Key}";
                        using var envLock = this.distributedLockService
                            .TryAcquireLockAsync(resourceKey, 30000, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult();

                        if (envLock == null)
                        {
                            var orphanSet = this.pendingOrphanRecoveryByEnv.GetOrAdd(envGroup.Key, _ => new HashSet<int>());
                            lock (orphanSet)
                            {
                                foreach (var r in envGroup)
                                {
                                    orphanSet.Add(r.Id);
                                }
                            }
                            this.logger.LogInformation(
                                "Environment '{EnvironmentName}' lock could not be acquired at startup; queued Running request(s) [{Ids}] for orphan reconciliation on subsequent polls.",
                                envGroup.Key, string.Join(',', envGroup.Select(r => r.Id)));
                            continue;
                        }

                        this.pendingOrphanRecoveryByEnv.TryRemove(envGroup.Key, out _);
                        foreach (var request in envGroup)
                        {
                            int transitioned = this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                                new List<DeploymentRequestApiModel> { request },
                                DeploymentRequestStatus.Running,
                                DeploymentRequestStatus.Pending);

                            if (transitioned == 0) continue;

                            resumedCount++;
                            resumedIds.Add(request.Id);
                            PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                                RequestId: request.Id,
                                Status: DeploymentRequestStatus.Pending.ToString(),
                                StartedTime: null,
                                CompletedTime: null,
                                Timestamp: DateTimeOffset.UtcNow
                            ));
                        }
                    }

                    if (resumedCount > 0)
                    {
                        this.logger.LogWarning(
                            "Resumed {ResumedCount} of {TotalFound} orphaned Running request(s) as Pending under per-environment lock. IDs [{Ids}]",
                            resumedCount, runningRequests.Count, string.Join(',', resumedIds));
                    }
                }
                else
                {
                    this.logger.LogWarning(
                        "Found {Count} requests in 'Running' state from a previous instance. Resuming as Pending: [{Ids}]",
                        runningRequests.Count, runningIdsString);

                    // Per-request transitions to ensure events are only published for requests this
                    // instance actually transitioned. A batch call returns only a count, making it
                    // impossible to determine which specific IDs were transitioned vs already handled
                    // by a concurrent startup instance (AC-7: event per transition, not per attempt).
                    int resumedCount = 0;
                    var resumedIds = new List<int>();
                    foreach (var request in runningRequests)
                    {
                        int transitioned = this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                            new List<DeploymentRequestApiModel> { request },
                            DeploymentRequestStatus.Running,
                            DeploymentRequestStatus.Pending);

                        if (transitioned == 0) continue;

                        resumedCount++;
                        resumedIds.Add(request.Id);
                        PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                            RequestId: request.Id,
                            Status: DeploymentRequestStatus.Pending.ToString(),
                            StartedTime: null,
                            CompletedTime: null,
                            Timestamp: DateTimeOffset.UtcNow
                        ));
                    }

                    if (resumedCount > 0)
                    {
                        this.logger.LogWarning(
                            "Resumed {ResumedCount} of {TotalFound} stale Running request(s) as Pending. IDs [{Ids}]",
                            resumedCount, runningRequests.Count, string.Join(',', resumedIds));
                    }
                }
            }

            // Requesting requests are still cancelled: this state means ExecuteRequest had begun
            // pickup but the runner had not yet started component execution, so cancelling and
            // allowing a fresh pickup on the next cycle is the correct recovery action.
            var requestingRequests = this.requestsPersistentSource
                .GetRequestsWithStatus(DeploymentRequestStatus.Requesting, isProduction)
                .ToList();

            if (requestingRequests.Count > 0)
            {
                var requestingIds = requestingRequests.Select(r => r.Id).ToArray();
                var requestingIdsString = string.Join(',', requestingIds);

                this.logger.LogWarning(
                    "Found {Count} stale requests in 'Requesting' state from a previous instance. Cancelling IDs [{Ids}]",
                    requestingRequests.Count, requestingIdsString);

                // Per-request transitions, as for the Running->Pending resume above (AC-7:
                // event/notification per transition this instance won, not per attempt).
                var cancelledTime = DateTimeOffset.Now;
                var cancelledRequests = requestingRequests
                    .Where(request => this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                        new List<DeploymentRequestApiModel> { request },
                        DeploymentRequestStatus.Requesting,
                        DeploymentRequestStatus.Cancelled,
                        cancelledTime) > 0)
                    .ToList();

                if (cancelledRequests.Count > 0)
                {
                    this.requestsPersistentSource.SwitchDeploymentResultsStatuses(
                        cancelledRequests,
                        DeploymentResultStatus.Pending,
                        DeploymentResultStatus.Cancelled);

                    foreach (var request in cancelledRequests)
                    {
                        TerminateRunnerProcesses(request.Id);
                        PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                            RequestId: request.Id,
                            Status: DeploymentRequestStatus.Cancelled.ToString(),
                            StartedTime: null,
                            CompletedTime: null,
                            Timestamp: DateTimeOffset.UtcNow
                        ));
                    }

                    // One notification for the whole sweep: a restart can cancel many requests at
                    // once, and the sink groups them per requester so nobody gets a burst of DMs.
                    FireBatchNotification(cancelledRequests, DeploymentRequestStatus.Cancelled.ToString(), cancelledTime);

                    this.logger.LogWarning(
                        "Cancelled {CancelledCount} of {FoundCount} stale Requesting request(s). Cancelled IDs [{Ids}]",
                        cancelledRequests.Count, requestingRequests.Count, string.Join(',', cancelledRequests.Select(r => r.Id)));
                }
            }
        }
        /// <summary>
        /// Switches deployment request statuses using optimistic concurrency.
        ///
        /// Optimistic Concurrency Pattern:
        /// The database operation uses a WHERE clause with 'fromStatus' to ensure only requests
        /// in the expected state are updated. In a multi-monitor environment, if another monitor
        /// already processed a request (changed its status), the WHERE clause won't match and
        /// that request won't be updated. This is the expected behavior - these operations are
        /// idempotent (cancelling/abandoning a request twice has the same effect as once).
        /// When fewer requests are updated than expected, it typically means another monitor
        /// instance already processed them, which is not an error condition.
        /// </summary>
        private int SwitchRequestsStatus(List<DeploymentRequestApiModel> requests, Methods method, DeploymentRequestStatus fromStatus, DeploymentRequestStatus toStatus, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources, CancellationToken monitorCancellationToken)
        {
            int requestToSwitchCount = requests.Count();
            var methodName = method.ToString();
            if (requestToSwitchCount > 0)
            {
                var ids = requests.Select(r => r.Id).ToArray();
                var idsString = string.Join(',', ids);

                this.logger.LogInformation($"Going to {methodName} the requests: [{idsString}]");

                var updatedRequestCount = 0;
                var updatedIds = new List<int>();
                var switchedRequests = new List<DeploymentRequestApiModel>();

                var switchedTime = DateTimeOffset.Now;

                foreach (var request in requests)
                {
                    monitorCancellationToken.ThrowIfCancellationRequested();

                    TerminateRequestExecution(request.Id, requestCancellationSources);

                    // Uses optimistic concurrency: only updates requests still in 'fromStatus'
                    int switched = this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                        new List<DeploymentRequestApiModel> { request },
                        fromStatus,
                        toStatus,
                        switchedTime);

                    if (switched > 0)
                    {
                        updatedRequestCount++;
                        updatedIds.Add(request.Id);
                        TerminateRunnerProcesses(request.Id);
                        PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                            RequestId: request.Id,
                            Status: toStatus.ToString(),
                            StartedTime: null,
                            CompletedTime: null,
                            Timestamp: DateTimeOffset.UtcNow
                        ));
                        // Collect only the transitions this monitor instance won, so a
                        // concurrent monitor cannot DM the same requester twice.
                        switchedRequests.Add(request);
                    }
                }

                // One notification for the whole sweep rather than one per request; the sink
                // groups by requester so a bulk cancel or abandon is a single DM per person.
                FireBatchNotification(switchedRequests, toStatus.ToString(), switchedTime);

                if (updatedRequestCount == requestToSwitchCount)
                {
                    // All requests were successfully updated
                    this.logger.LogInformation($"Requests with ids [{idsString}] are {methodName}ed.");
                }
                else if (updatedRequestCount > 0)
                {
                    // Partial success: some requests were already processed by another monitor
                    var updatedIdsString = string.Join(',', updatedIds);
                    var skippedCount = requestToSwitchCount - updatedRequestCount;
                    this.logger.LogInformation(
                        $"{updatedRequestCount} of {requestToSwitchCount} requests {methodName}ed. " +
                        $"{skippedCount} were likely already processed by another monitor instance. " +
                        $"Updated IDs [{updatedIdsString}], All IDs [{idsString}]");
                }
                else
                {
                    // All requests were already processed by another monitor (optimistic concurrency)
                    this.logger.LogInformation(
                        $"None of the {requestToSwitchCount} requests were {methodName}ed - likely already processed by another monitor instance. IDs [{idsString}]");
                }

                return updatedRequestCount;
            }

            return 0;
        }

        private void SwitchDeploymentResultsStatus(List<DeploymentRequestApiModel> requests, Methods method, DeploymentResultStatus fromStatus, DeploymentResultStatus toStatus, CancellationToken monitorCancellationToken)
        {
            int requestToSwitchCount = requests.Count();
            var methodName = method.ToString();
            if (requestToSwitchCount > 0)
            {
                monitorCancellationToken.ThrowIfCancellationRequested();
                var ids = requests.Select(r => r.Id).ToArray();
                var idsString = string.Join(',', ids);

                this.logger.LogInformation($"Going to {methodName} the deployment results for the requests: [{idsString}]");

                int cancelledDeploymentResultsCount = this.requestsPersistentSource.SwitchDeploymentResultsStatuses(
                    requests,
                    fromStatus,
                    toStatus);

                this.logger.LogInformation($"Deployment results for requests with ids [{idsString}] are {methodName}ed.");
            }
        }

        public void RestartRequests(bool isProduction, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources, CancellationToken monitorCancellationToken)
        {
            var requestsToRestart = this.requestsPersistentSource
                .GetRequestsWithStatus(DeploymentRequestStatus.Restarting, isProduction)
                .OrderBy(restartingRequest => restartingRequest.Id)
                .Take(10) // since it's bulk, more than 10 will take too much time
                .ToList();

            int requestToRestartCount = requestsToRestart.Count();
            if (requestToRestartCount > 0)
            {
                var ids = requestsToRestart.Select(c => c.Id).ToList();
                var idsString = string.Join(',', ids);

                this.logger.LogInformation($"Going to restart {requestToRestartCount} requests, IDs [{idsString}]");

                var requestsRestartedByThisMonitor = new List<DeploymentRequestApiModel>();

                foreach (var requestToRestart in requestsToRestart)
                {
                    monitorCancellationToken.ThrowIfCancellationRequested();

                    // Switch status per request so we know exactly which restarts this monitor won.
                    // Bulk restart switching only returned a count, which let a losing monitor still
                    // clear results / kill processes / publish events for requests another monitor won.
                    var switched = this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                        new List<DeploymentRequestApiModel> { requestToRestart },
                        DeploymentRequestStatus.Restarting,
                        DeploymentRequestStatus.Pending);

                    if (switched > 0)
                    {
                        requestsRestartedByThisMonitor.Add(requestToRestart);
                    }
                }

                var pendingRequestCount = requestsRestartedByThisMonitor.Count;

                if (pendingRequestCount == 0)
                {
                    this.logger.LogInformation($"None of the {requestToRestartCount} requests were restarted - likely already processed by another monitor instance. IDs [{idsString}]");
                    return;
                }

                var restartedIds = requestsRestartedByThisMonitor.Select(r => r.Id).ToList();
                var restartedIdsString = string.Join(',', restartedIds);

                restartedIds.ForEach(id =>
                {
                    TerminateRequestExecution(id, requestCancellationSources);
                    TerminateRunnerProcesses(id);
                });

                // Clear deployment results only for requests we actually restarted.
                try
                {
                    this.logger.LogDebug($"Removing All results for IDs [{restartedIdsString}].");
                    this.requestsPersistentSource.ClearAllDeploymentResults(restartedIds);
                    this.logger.LogDebug($"Finish removing All results for IDs [{restartedIdsString}].");
                }
                catch (Exception exception)
                {
                    this.logger.LogError($"Removing All Results for IDs [{restartedIdsString}] has failed. Exception: {exception}");
                }

                restartedIds.ForEach(id =>
                {
                    PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                        RequestId: id,
                        Status: DeploymentRequestStatus.Pending.ToString(),
                        StartedTime: null,
                        CompletedTime: null,
                        Timestamp: DateTimeOffset.UtcNow
                    ));
                });

                if (pendingRequestCount < requestToRestartCount)
                {
                    var skippedCount = requestToRestartCount - pendingRequestCount;
                    this.logger.LogInformation(
                        $"{pendingRequestCount} of {requestToRestartCount} requests restarted. " +
                        $"{skippedCount} were likely already processed by another monitor instance. IDs [{idsString}]");
                }
                else
                {
                    this.logger.LogInformation($"Requests IDs [{idsString}] have been restarted.");
                }
            }
        }

        public Task[] ExecuteRequests(bool isProduction, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources, CancellationToken monitorCancellationToken)
        {
            // Always fetch Paused requests so they block subsequent requests in the queue,
            // regardless of whether the pause feature flag is enabled.
            // The flag only controls whether users can pause/resume via UI and API.
            var allRelevantRequests = this.requestsPersistentSource
                .GetRequestsWithStatus(
                        DeploymentRequestStatus.Pending,
                        DeploymentRequestStatus.Running,
                        DeploymentRequestStatus.Confirmed,
                        DeploymentRequestStatus.Paused,
                        isProduction)
                .Concat(this.requestsPersistentSource
                    .GetRequestsWithStatus(DeploymentRequestStatus.WaitingConfirmation, isProduction))
                .OrderBy(request => request.Id)
                .ToList();

            if (this.distributedLockService.IsEnabled && !this.pendingOrphanRecoveryByEnv.IsEmpty)
            {
                ReconcileDeferredOrphanRunningRequests(allRelevantRequests, monitorCancellationToken);
            }

            // Group by environment and filter to only environments without Running or WaitingConfirmation requests
            // and where the first request (by ID) is not Paused.
            var environmentRequestGroupsToExecute = allRelevantRequests
                .GroupBy(
                    request => request.EnvironmentName,
                    request => new RequestToProcessDto(
                        request,
                        this.serializer.Deserialize(request.RequestDetails)))
                .Where(environmentRequestGroup =>
                    // No Running or WaitingConfirmation requests in this environment
                    environmentRequestGroup.All(envRequest =>
                        envRequest.Request.Status != DeploymentRequestStatus.Running.ToString() &&
                        envRequest.Request.Status != DeploymentRequestStatus.WaitingConfirmation.ToString()) &&
                    // The first (earliest by ID) request must not be Paused.
                    // If Request 3 is Paused, Requests 4,5 are blocked.
                    // But if Request 4 is Paused, Request 3 can still run (it's before the pause).
                    environmentRequestGroup.OrderBy(r => r.Request.Id).First().Request.Status != DeploymentRequestStatus.Paused.ToString());

            IList<Task> requestGroupExecutionTasks = new List<Task>();

            foreach (var requestGroup in environmentRequestGroupsToExecute)
            {
                // We are taking just first request per environment for execution
                // in order to guarantee that requests are executed sequentially withing distinct environment.
                var requestToExecute = requestGroup.First();

                // Skip environment if in lock backoff period (failed to acquire lock recently)
                if (environmentLockBackoff.TryGetValue(requestGroup.Key, out var backoffUntil) && DateTime.UtcNow < backoffUntil)
                {
                    this.logger.LogDebug($"Skipping environment '{requestGroup.Key}' - in lock backoff until {backoffUntil:O}");
                    continue;
                }

                // IMPORTANT: Register the environment as running BEFORE Task.Run to prevent a race condition.
                // If TryAdd is after Task.Run, a fast-completing task (e.g. lock acquisition fails immediately)
                // can execute TryRemove in its finally block BEFORE TryAdd runs, leaving a phantom entry
                // that permanently blocks this environment from being processed.
                if (!environmentRequestIdRunning.TryAdd(requestGroup.Key, requestToExecute.Request.Id))
                {
                    environmentRequestIdRunning.TryGetValue(requestGroup.Key, out var runningRequestId);
                    this.logger.LogDebug($"skipping processing deployment request for Env:{requestGroup.Key} user:{requestToExecute.Request.UserName} id: {runningRequestId}, as some request is being processed already for that env");
                    continue;
                }

                // Try to acquire distributed lock for this environment BEFORE creating the task
                // This ensures only one monitor instance processes this environment at a time
                // NOTE: This lambda is async because we need to await distributed lock acquisition and disposal.
                // Other usages of Task.Run in this codebase may be synchronous, but here async is required for proper lock handling.
                var task = Task.Run(async () =>
                {
                    // Acquire distributed lock inside the task to avoid blocking ExecuteRequests method
                    // and to prevent closure over loop variable
                    IDistributedLock? envLock = null;
                    try
                    {
                        monitorCancellationToken.ThrowIfCancellationRequested();

                        if (distributedLockService.IsEnabled)
                        {
                            var lockKey = $"env:{requestGroup.Key}";
                            // leaseTimeMs is advisory: the Kafka partition-ownership
                            // lock has no lease concept and ignores it (acquire wait
                            // is capped by Kafka:Locks:AcquireWaitMs); ownership
                            // auto-releases via group rebalance if this monitor dies
                            envLock = await distributedLockService.TryAcquireLockAsync(lockKey, EnvironmentLockAcquireTimeoutMs, monitorCancellationToken);

                            if (envLock == null)
                            {
                                this.logger.LogWarning($"Could not acquire distributed lock for environment '{requestGroup.Key}' - likely being processed by another monitor instance");
                                environmentLockBackoff[requestGroup.Key] = DateTime.UtcNow.Add(LockBackoffDuration);
                                return; // Skip this environment - another monitor is processing it
                            }

                            environmentLockBackoff.TryRemove(requestGroup.Key, out _);
                            this.logger.LogInformation($"Acquired distributed lock for environment '{requestGroup.Key}' to process request {requestToExecute.Request.Id}");

                            // Re-validate request status after acquiring lock
                            // The request status may have changed while waiting for the lock
                            // (e.g., cancelled by user, or already picked up by another monitor before lock was held)
                            var currentRequest = this.requestsPersistentSource.GetRequest(requestToExecute.Request.Id);
                            if (currentRequest == null ||
                                (currentRequest.Status != DeploymentRequestStatus.Pending.ToString() &&
                                 currentRequest.Status != DeploymentRequestStatus.Confirmed.ToString()))
                            {
                                this.logger.LogInformation(
                                    $"Request {requestToExecute.Request.Id} status changed to '{currentRequest?.Status ?? "null"}' while waiting for lock. Skipping execution.");
                                return; // Lock will be released in finally block
                            }

                            // Refresh RequestDetails if it was updated after initial poll (e.g. MakeLikeProdController
                            // resolving AllRequestIds on bundled requests after creating the individual requests).
                            if (!string.IsNullOrWhiteSpace(currentRequest.RequestDetails) &&
                                !string.Equals(currentRequest.RequestDetails, requestToExecute.Request.RequestDetails, StringComparison.Ordinal))
                            {
                                requestToExecute.Request.RequestDetails = currentRequest.RequestDetails;
                                requestToExecute = new RequestToProcessDto(
                                    requestToExecute.Request,
                                    this.serializer.Deserialize(currentRequest.RequestDetails));
                            }
                        }

                        // Token decoupling (S-003): the request token is NOT linked to monitorCancellationToken.
                        // Service shutdown does not cancel in-flight deployments — they continue until
                        // the host's ShutdownTimeout expires. This allows deployments to complete during
                        // graceful shutdown. S-004 recovers any requests still Running at next startup.
                        //
                        // HA enabled: link only to the distributed lock loss token so that split-brain
                        // scenarios (lock lost mid-deployment) still abort the deployment immediately.
                        // HA disabled: fully independent token, cancellable only via TerminateRequestExecution.
                        CancellationTokenSource requestCancellationTokenSource;
                        if (envLock != null)
                        {
                            requestCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(envLock.LockLostToken);
                        }
                        else
                        {
                            requestCancellationTokenSource = new CancellationTokenSource();
                        }

                        // AddOrUpdate is safe here: the semaphore-like environmentRequestIdRunning guard
                        // ensures only one task per environment is active, so no contention on this key.
                        requestCancellationSources!.AddOrUpdate(
                            requestToExecute.Request.Id,
                            requestCancellationTokenSource,
                            (requestId, existingCancellationTokenSource) => requestCancellationTokenSource);
                        await this.ExecuteRequestAsync(requestToExecute, requestCancellationTokenSource.Token);

                        // Check lock health after execution completes
                        if (envLock != null && !envLock.IsValid)
                        {
                            this.logger.LogWarning(
                                "Distributed lock for environment '{Environment}' was lost during execution of request {RequestId} (channel closed). " +
                                "The deployment completed but another monitor may have started a concurrent deployment.",
                                requestGroup.Key, requestToExecute.Request.Id);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        this.logger.LogError($"Canceled processing deployment request. Environment: {requestGroup.Key}, id: {requestToExecute.Request.Id}");
                    }
                    catch (Exception exc)
                    {
                        this.logger.LogError($"Error while processing deployment request. Environment: {requestGroup.Key}, id: {requestToExecute.Request.Id}, exception: {exc}");
                    }
                    finally
                    {
                        this.RemoveCancellationTokenSource(requestToExecute.Request.Id, requestCancellationSources);
                        environmentRequestIdRunning.TryRemove(requestGroup.Key, out _);

                        // Release the distributed lock
                        if (envLock != null)
                        {
                            await envLock.DisposeAsync();
                            this.logger.LogDebug($"Released distributed lock for environment '{requestGroup.Key}'");
                        }
                    }
                }, monitorCancellationToken);

                // Safety net: if the token is already cancelled when Task.Run is called (or
                // gets cancelled before the ThreadPool picks up the delegate), the task
                // transitions to Cancelled without executing the delegate body - so the
                // finally block with TryRemove never runs, leaving a phantom entry.
                // ContinueWith ensures cleanup in that edge case. TryRemove is idempotent,
                // so this is harmless if the finally block already ran.
                var envKey = requestGroup.Key;
                task.ContinueWith(_ =>
                {
                    environmentRequestIdRunning.TryRemove(envKey, out int _);
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnCanceled, TaskScheduler.Default);

                task.ConfigureAwait(false);
                requestGroupExecutionTasks.Add(task);
            }

            return requestGroupExecutionTasks.ToArray();
        }

        private void ReconcileDeferredOrphanRunningRequests(List<DeploymentRequestApiModel> allRelevantRequests, CancellationToken monitorCancellationToken)
        {
            foreach (var kvp in this.pendingOrphanRecoveryByEnv.ToArray())
            {
                var envName = kvp.Key;
                var orphanIds = kvp.Value;
                if (this.environmentRequestIdRunning.ContainsKey(envName))
                {
                    continue;
                }

                List<DeploymentRequestApiModel> candidates;
                lock (orphanIds)
                {
                    candidates = allRelevantRequests
                        .Where(r => string.Equals(r.EnvironmentName, envName, StringComparison.OrdinalIgnoreCase)
                            && r.Status == DeploymentRequestStatus.Running.ToString()
                            && orphanIds.Contains(r.Id))
                        .ToList();
                }

                if (candidates.Count == 0)
                {
                    this.pendingOrphanRecoveryByEnv.TryRemove(envName, out _);
                    continue;
                }

                using var envLock = this.distributedLockService
                    .TryAcquireLockAsync($"env:{envName}", 30000, monitorCancellationToken)
                    .GetAwaiter()
                    .GetResult();

                if (envLock == null)
                {
                    continue;
                }

                foreach (var request in candidates)
                {
                    int transitioned = this.requestsPersistentSource.SwitchDeploymentRequestStatuses(
                        new List<DeploymentRequestApiModel> { request },
                        DeploymentRequestStatus.Running,
                        DeploymentRequestStatus.Pending);

                    if (transitioned > 0)
                    {
                        request.Status = DeploymentRequestStatus.Pending.ToString();
                        PublishRequestStatusChangedSafe(new DeploymentRequestEventData(
                            RequestId: request.Id,
                            Status: DeploymentRequestStatus.Pending.ToString(),
                            StartedTime: null,
                            CompletedTime: null,
                            Timestamp: DateTimeOffset.UtcNow
                        ));
                    }
                }

                this.pendingOrphanRecoveryByEnv.TryRemove(envName, out _);
            }
        }

        private async Task ExecuteRequestAsync(RequestToProcessDto requestToExecute, CancellationToken requestCancellationToken)
        {
            this.logger.LogDebug($"---------------begin execution of request {requestToExecute.Request.Id}---------------");

            int upratedRequestCount = this.requestsPersistentSource.UpdateNonProcessedRequest(
                    requestToExecute.Request,
                DeploymentRequestStatus.Requesting,
                    DateTimeOffset.Now);

            if (upratedRequestCount == 0)
            {
                this.logger.LogInformation("The request with ID {RequestId} can NOT be processed.", requestToExecute.Request.Id);
                return;
            }

            PublishRequestStatusChangedSafe(new DeploymentRequestEventData(requestToExecute.Request)
            {
                Status = DeploymentRequestStatus.Requesting.ToString(),
            });

            try
            {
                // we have to create every request new provider object because of common PropertyValuesPersistentSource and VariableResolver
                var pendingRequestProcessor = this.serviceProvider.GetService(typeof(IPendingRequestProcessor)) as IPendingRequestProcessor;
                if (pendingRequestProcessor == null)
                    throw new ArgumentNullException(nameof(pendingRequestProcessor));
                if (pendingRequestProcessor is IAsyncPendingRequestProcessor asyncPendingRequestProcessor)
                {
                    await asyncPendingRequestProcessor.ExecuteAsync(requestToExecute, requestCancellationToken, loggerFactory);
                }
                else
                {
                    pendingRequestProcessor.Execute(requestToExecute, requestCancellationToken, loggerFactory);
                }
            }
            catch (Exception exception)
            {
                this.logger.LogError($"Execution of the request with id '{requestToExecute.Request.Id}' has failed. Exception: {exception}");

                // Without this, a failure before PendingRequestProcessor.Execute installs its own catch
                // (e.g. DI resolution of IPendingRequestProcessor itself) leaves the row stuck in
                // Requesting until the next monitor restart triggers CancelStaleRequests.
                try
                {
                    var erroredTime = DateTimeOffset.Now;

                    this.requestsPersistentSource.UpdateRequestStatus(
                        requestToExecute.Request.Id,
                        DeploymentRequestStatus.Errored,
                        erroredTime,
                        exception.ToString());
                    requestToExecute.Request.Status = DeploymentRequestStatus.Errored.ToString();
                    requestToExecute.Request.CompletedTime = erroredTime;

                    PublishRequestStatusChangedSafe(new DeploymentRequestEventData(requestToExecute.Request)
                    {
                        Status = DeploymentRequestStatus.Errored.ToString(),
                        CompletedTime = erroredTime,
                    });

                    FireNotification(requestToExecute.Request, DeploymentRequestStatus.Errored.ToString(),
                        requestToExecute.Request.StartedTime ?? requestToExecute.Request.RequestedTime ?? erroredTime, erroredTime);
                }
                catch (Exception statusUpdateException)
                {
                    this.logger.LogError(statusUpdateException,
                        "Failed to mark request {RequestId} as Errored after execution failure",
                        requestToExecute.Request.Id);
                }
            }

            this.logger.LogDebug($"---------------end execution of request {requestToExecute.Request.Id}---------------");
        }

        private void TerminateRequestExecution(int requestId, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources)
        {
            if (!requestCancellationSources!.TryGetValue(requestId, out CancellationTokenSource? requestCancellationTokenSource))
            {
                return;
            }

            if (requestCancellationTokenSource == null)
            {
                return;
            }

            requestCancellationTokenSource.Cancel();

            this.RemoveCancellationTokenSource(requestId, requestCancellationSources);
        }

        private void RemoveCancellationTokenSource(int requestId, ConcurrentDictionary<int, CancellationTokenSource> requestCancellationSources)
        {
            if (!requestCancellationSources!.TryRemove(requestId, out CancellationTokenSource? removedCancellationTokenSource))
            {
                this.logger.LogDebug("CancellationTokenSource for request '{RequestId}' was not found (may have been removed already).", requestId);
            }

            if (removedCancellationTokenSource is not null)
            {
                try
                {
                    removedCancellationTokenSource?.Dispose();
                }
                catch { } // safe dispose as it may be already disposed
            }
        }

        /// <summary>
        /// Runner process ids are stored in DB for the durability reason.
        /// If DOrc crashes the handle to the processes can be restored and closed appropriately later.
        /// </summary>
        /// <param name="requestId"></param>
        private void TerminateRunnerProcesses(int requestId)
        {
            var processIds = this.processesPersistentSource.GetAssociatedRunnerProcessIds(requestId);
            this.logger.LogInformation($"Processes for the {requestId} that should be killed {String.Join(",", processIds)}");

            if (processIds == null
                || !processIds.Any())
            {
                return;
            }

            foreach (var processId in processIds)
            {
                var procById = GetProcByID(processId);
                if (procById != null)
                {
                    try
                    {
                        procById.Kill();
                        this.logger.LogInformation($"Process {processId} is killed");
                    }
                    catch (Exception exception)
                    {
                        this.logger.LogError(exception, "Termination of the process with id '{ProcessId}' failed.", processId);
                    }
                }
                this.processesPersistentSource.RemoveProcess(processId);
            }
        }

        private static System.Diagnostics.Process? GetProcByID(int id)
        {
            System.Diagnostics.Process[] processlist = System.Diagnostics.Process.GetProcesses();
            var proc = processlist.FirstOrDefault(pr => pr.Id == id);
            if (proc == null)
                return null;

            try
            {
                var name = proc.ProcessName;
                if (!name.Contains("Dorc", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Runner", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }

            return proc;
        }
    }
}
