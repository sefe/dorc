using System.Globalization;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.HighAvailability;
using Dorc.Core.Interfaces;
using Dorc.Core.Terraform;
using Dorc.Monitor.Notifications;
using Dorc.Monitor.Notifications.Teams;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor
{
    public interface ITeardownFailureAlertPublisher
    {
        Task<bool> PublishTeardownFailureAlertAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken = default);
    }

    public sealed class LoggingTeardownFailureAlertPublisher : ITeardownFailureAlertPublisher
    {
        private readonly ILogger<LoggingTeardownFailureAlertPublisher> _logger;
        private readonly Func<EnvironmentApiModel, string, CancellationToken, Task<bool>>? _externalChannelSender;

        public LoggingTeardownFailureAlertPublisher(
            ILogger<LoggingTeardownFailureAlertPublisher> logger,
            Func<EnvironmentApiModel, string, CancellationToken, Task<bool>>? externalChannelSender = null)
        {
            _logger = logger;
            _externalChannelSender = externalChannelSender;
        }

        internal static async Task<bool> SendTeamsTeardownAlertAsync(
            ITeamsConversationClient? conversationClient,
            IActiveDirectorySearcher? directorySearcher,
            TeamsBotOptions? options,
            EnvironmentApiModel env,
            string reason,
            CancellationToken cancellationToken = default,
            IDeploymentNotificationSink? fallbackNotificationSink = null,
            IDeploymentEventsPublisher? eventsPublisher = null,
            ILogger? logger = null)
        {
            var nonTeamsFallback = fallbackNotificationSink is { UsesTeamsChannel: false }
                ? fallbackNotificationSink
                : null;

            var owner = env.Details?.EnvironmentOwner;
            if (conversationClient is null || directorySearcher is null || options is null || !options.Enabled || string.IsNullOrWhiteSpace(owner))
            {
                return await SendNotificationAlertAsync(nonTeamsFallback, env, reason, eventsPublisher, logger);
            }

            var user = TryResolveOwnerUser(directorySearcher, owner, env.EnvironmentName, logger);
            if (string.IsNullOrWhiteSpace(user?.Pid))
            {
                return await SendNotificationAlertAsync(nonTeamsFallback, env, reason, eventsPublisher, logger);
            }

            try
            {
                var cardJson = BuildTeardownAlertCardJson(env, owner, reason, options.DorcUiBaseUrl);
                var conversationId = await conversationClient.CreateConversationAsync(user.Pid, cancellationToken);
                await conversationClient.SendCardAsync(conversationId, cardJson, cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning(
                    ex,
                    "Teams teardown alert delivery failed for environment '{EnvironmentName}' (Id: {EnvironmentId}); attempting fallback notification.",
                    env.EnvironmentName,
                    env.EnvironmentId);
                return await SendNotificationAlertAsync(nonTeamsFallback, env, reason, eventsPublisher, logger);
            }
        }

        private static UserElementApiModel? TryResolveOwnerUser(
            IActiveDirectorySearcher directorySearcher,
            string owner,
            string environmentName,
            ILogger? logger)
        {
            var ownerLookup = owner.Contains('\\')
                ? owner[(owner.LastIndexOf('\\') + 1)..]
                : owner;

            try
            {
                return directorySearcher.Search(ownerLookup)?
                    .FirstOrDefault(u =>
                        !u.IsGroup &&
                        (string.Equals(u.Username, ownerLookup, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(u.Email, ownerLookup, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(u.DisplayName, ownerLookup, StringComparison.OrdinalIgnoreCase)))
                    ?? directorySearcher.GetUserData(ownerLookup);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Directory lookup failed for owner '{Owner}' while alerting teardown failure for environment '{EnvironmentName}'.",
                    owner,
                    environmentName);
                return null;
            }
        }

        private static string BuildTeardownAlertCardJson(
            EnvironmentApiModel env,
            string owner,
            string reason,
            string? dorcUiBaseUrl)
        {
            var tier = !string.IsNullOrWhiteSpace(env.EnvironmentTier) ? env.EnvironmentTier : "unspecified";
            var state = !string.IsNullOrWhiteSpace(env.EphemeralState)
                ? env.EphemeralState
                : EphemeralEnvironmentStates.TeardownFailed;

            var body = new List<object>
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "TextBlock",
                    ["text"] = $"🚨 Ephemeral Environment Teardown Alert ({env.EnvironmentName})",
                    ["weight"] = "Bolder",
                    ["size"] = "Medium",
                    ["wrap"] = true
                },
                new Dictionary<string, object?>
                {
                    ["type"] = "FactSet",
                    ["facts"] = new object[]
                    {
                        new Dictionary<string, object?> { ["title"] = "Environment", ["value"] = env.EnvironmentName },
                        new Dictionary<string, object?> { ["title"] = "Tier", ["value"] = tier },
                        new Dictionary<string, object?> { ["title"] = "Owner", ["value"] = owner },
                        new Dictionary<string, object?> { ["title"] = "State", ["value"] = state },
                        new Dictionary<string, object?> { ["title"] = "Reason", ["value"] = reason }
                    }
                }
            };

            var card = new Dictionary<string, object?>
            {
                ["type"] = "AdaptiveCard",
                ["version"] = "1.4",
                ["fallbackText"] = $"Ephemeral environment '{env.EnvironmentName}' failed teardown: {reason}",
                ["body"] = body,
                ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json"
            };

            if (!string.IsNullOrWhiteSpace(dorcUiBaseUrl))
            {
                card["actions"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = "Action.OpenUrl",
                        ["title"] = "Open environment",
                        ["url"] = $"{dorcUiBaseUrl.TrimEnd('/')}/environment/{Uri.EscapeDataString(env.EnvironmentName)}/metadata"
                    }
                };
            }

            return JsonSerializer.Serialize(card);
        }

        internal static async Task<bool> SendNotificationAlertAsync(
            IDeploymentNotificationSink? notificationSink,
            EnvironmentApiModel env,
            string reason,
            IDeploymentEventsPublisher? eventsPublisher = null,
            ILogger? logger = null)
        {
            if (eventsPublisher is not null)
            {
                await eventsPublisher.PublishRequestStatusChangedAsync(
                    new Dorc.Core.Events.DeploymentRequestEventData(
                        RequestId: -Math.Abs(env.EnvironmentId),
                        Status: $"TeardownFailed:{env.EnvironmentName}:{reason}",
                        StartedTime: null,
                        CompletedTime: DateTimeOffset.UtcNow,
                        Timestamp: DateTimeOffset.UtcNow));
            }

            if (notificationSink is not { IsActive: true })
            {
                return false;
            }

            var owner = env.Details?.EnvironmentOwner;
            if (string.IsNullOrWhiteSpace(owner))
            {
                return false;
            }

            var tier = !string.IsNullOrWhiteSpace(env.EnvironmentTier) ? env.EnvironmentTier : "unspecified";
            var state = !string.IsNullOrWhiteSpace(env.EphemeralState)
                ? env.EphemeralState
                : EphemeralEnvironmentStates.TeardownFailed;
            var formattedMessage =
                $"Environment: {env.EnvironmentName} | Tier: {tier} | Owner: {owner} | State: {state} | {reason}";

            try
            {
                var now = DateTimeOffset.UtcNow;
                await notificationSink.NotifyRequestCompletedAsync(
                    new DeploymentRequestApiModel
                    {
                        Id = 0,
                        Project = "EphemeralReaper",
                        EnvironmentName = env.EnvironmentName,
                        BuildNumber = formattedMessage,
                        UserName = owner,
                        Log = formattedMessage
                    },
                    DeploymentRequestStatus.Failed.ToString(),
                    now,
                    now);
                return true;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(
                    ex,
                    "Fallback notification alert delivery failed for environment '{EnvironmentName}' (Id: {EnvironmentId}).",
                    env.EnvironmentName,
                    env.EnvironmentId);
                return false;
            }
        }

        public async Task<bool> PublishTeardownFailureAlertAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken = default)
        {
            _logger.LogCritical(
                "PERSISTENT TEARDOWN ALERT: Ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) failed teardown: {Reason}",
                environment.EnvironmentName,
                environment.EnvironmentId,
                reason);

            if (_externalChannelSender is not null)
            {
                try
                {
                    return await _externalChannelSender(environment, reason, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "External teardown alert delivery failed for environment '{EnvironmentName}' (Id: {EnvironmentId}).",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                    return false;
                }
            }

            return true;
        }
    }

    public sealed class EphemeralEnvironmentReaper : BackgroundService
    {
        public const string ReaperLockKey = "lock:ephemeral-environment-reaper";
        public const int ReaperLockLeaseTimeMs = 30000;
        public const string ReaperActor = "system:ephemeral-reaper";
        public const string DestroyBatchCorrelationPropertyName = "DOrcDestroyBatchCorrelationId";
        internal const int MaxTrackedAlertEnvironmentIds = 1024;

        private readonly ILogger<EphemeralEnvironmentReaper> _logger;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IEphemeralTeardownPlanner _teardownPlanner;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IDistributedLockService _distributedLockService;
        private readonly DeploymentRequestDetailSerializer _serializer;
        private readonly ITeardownFailureAlertPublisher? _alertPublisher;
        private readonly TimeSpan _pollInterval;
        private readonly HashSet<int> _loggedTeardownFailedEnvironmentIds = new();
        private readonly HashSet<int> _alertedTeardownFailedEnvironmentIds = new();

        public Action<EnvironmentApiModel, string>? OnTeardownFailedAlert { get; set; }

        public EphemeralEnvironmentReaper(
            ILogger<EphemeralEnvironmentReaper> logger,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralTeardownPlanner teardownPlanner,
            IRequestsPersistentSource requestsPersistentSource,
            IDistributedLockService distributedLockService,
            TimeSpan? pollInterval = null,
            ITeardownFailureAlertPublisher? alertPublisher = null,
            DeploymentRequestDetailSerializer? requestDetailSerializer = null)
        {
            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _teardownPlanner = teardownPlanner;
            _requestsPersistentSource = requestsPersistentSource;
            _distributedLockService = distributedLockService;
            _pollInterval = pollInterval ?? TimeSpan.FromMinutes(1);
            _alertPublisher = alertPublisher;
            _serializer = requestDetailSerializer ?? new DeploymentRequestDetailSerializer();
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
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogError(ex, "Unhandled error during ephemeral environment reaper tick.");
                    }

                    await Task.Delay(_pollInterval, stoppingToken);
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

                    await ReapSingleEnvironmentAsync(environment, utcNow, linkedCts.Token);
                }

                await EmitAlertsForTeardownFailedEnvironmentsAsync(linkedCts.Token);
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

                if (CancelInFlightNonDestroyRequests(environment.EnvironmentName))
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
                    await EmitTeardownFailedAlertOnceAsync(
                        environment,
                        $"Provisioned Terraform component IDs for ephemeral environment '{environment.EnvironmentName}' could not be resolved across any mapped project.",
                        cancellationToken);
                    return;
                }

                var retainMetadataAfterTeardown = environment.ExpiresAtUtc == DateTime.UnixEpoch;
                if (teardownPlan.ProjectBatches.Count == 0)
                {
                    HandleEmptyTeardownPlan(environment, retainMetadataAfterTeardown);
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    _environmentsPersistentSource.UpdateEphemeralState(
                        environment.EnvironmentId,
                        EphemeralEnvironmentStates.TeardownFailed);
                    _logger.LogWarning(
                        "Aborting TTL teardown submission for '{EnvironmentName}' because cancellation or distributed lock loss was signalled before SubmitRequest.",
                        environment.EnvironmentName);
                    return;
                }

                SubmitDestroyBatches(environment, teardownPlan.ProjectBatches, retainMetadataAfterTeardown);
            }
            catch (Exception ex)
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TeardownFailed);

                await EmitTeardownFailedAlertOnceAsync(
                    environment,
                    $"TTL teardown submission failed for ephemeral environment '{environment.EnvironmentName}': {ex.Message}",
                    cancellationToken);
            }
        }

        private bool TryClaimEnvironmentForTeardown(EnvironmentApiModel environment, DateTime utcNow)
        {
            var isStrandedTearingDown = string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TearingDown,
                StringComparison.OrdinalIgnoreCase);

            if (isStrandedTearingDown && _teardownPlanner.HasActiveDestroyRequest(environment.EnvironmentName))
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

        private bool CancelInFlightNonDestroyRequests(string environmentName)
        {
            var decisions = _teardownPlanner.SelectInFlightNonDestroyRequests(environmentName);
            var hasInFlightCancellingRequests = false;

            foreach (var decision in decisions)
            {
                if (decision.RequiresWaitForCancellation)
                {
                    hasInFlightCancellingRequests = true;
                }

                if (decision.NextStatus.HasValue)
                {
                    _requestsPersistentSource.UpdateRequestStatus(
                        decision.Request.Id,
                        decision.NextStatus.Value,
                        ReaperActor,
                        DateTimeOffset.UtcNow);
                }
            }

            return hasInFlightCancellingRequests
                || _teardownPlanner.HasInFlightCancellingNonDestroyRequests(environmentName);
        }

        private void HandleEmptyTeardownPlan(EnvironmentApiModel environment, bool retainMetadataAfterTeardown)
        {
            if (retainMetadataAfterTeardown || !_environmentsPersistentSource.DeleteEnvironmentInternal(environment.EnvironmentId))
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TornDown);
            }

            _logger.LogInformation(
                "Expired ephemeral environment '{EnvironmentName}' had no Terraform components and was cleaned up.",
                environment.EnvironmentName);
        }

        private void SubmitDestroyBatches(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool retainMetadataAfterTeardown)
        {
            var batchCorrelationId = projectBatches.Count > 1
                ? Guid.NewGuid().ToString("N")
                : null;
            var submittedBatches = new List<(int RequestId, DeploymentRequestDetail Detail)>();

            foreach (var batch in projectBatches)
            {
                var priorSiblingIds = submittedBatches.Select(b => b.RequestId).ToList();
                var requestDetail = BuildDestroyRequestDetail(
                    environment,
                    batch,
                    projectBatches.Count,
                    batchCorrelationId,
                    priorSiblingIds,
                    retainMetadataAfterTeardown);

                var requestId = _requestsPersistentSource.SubmitRequest(new DeploymentRequest
                {
                    RequestDetails = _serializer.Serialize(requestDetail),
                    UserName = ReaperActor,
                    RequestedTime = DateTimeOffset.UtcNow,
                    Project = batch.Project.ProjectName,
                    Environment = environment.EnvironmentName,
                    BuildNumber = requestDetail.BuildDetail.BuildNumber,
                    Components = string.Join("|", requestDetail.Components),
                    IsProd = false
                });

                if (requestId <= 0)
                {
                    throw new InvalidOperationException($"SubmitRequest returned invalid ID {requestId}.");
                }

                submittedBatches.Add((requestId, requestDetail));
                _logger.LogInformation(
                    "Submitted TTL teardown destroy request {RequestId} for expired ephemeral environment '{EnvironmentName}' (project '{ProjectName}').",
                    requestId,
                    environment.EnvironmentName,
                    batch.Project.ProjectName);
            }

            BackfillSiblingDestroyIds(submittedBatches);
        }

        private DeploymentRequestDetail BuildDestroyRequestDetail(
            EnvironmentApiModel environment,
            EphemeralTeardownBatch batch,
            int totalBatchCount,
            string? batchCorrelationId,
            IReadOnlyList<int> priorSiblingIds,
            bool retainMetadataAfterTeardown)
        {
            var provisionedRequestProps = _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(
                environment.EnvironmentId,
                batch.Project.ProjectName);

            var destroyProperties = new List<PropertyPair>(
                provisionedRequestProps.Select(p => new PropertyPair(p.PropertyName, p.PropertyValue)
                {
                    IsSensitive = p.IsSensitive
                }))
            {
                new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue),
                new(TerraformDestroyOperationConstants.IsDestroyPropertyName, "true"),
                new(TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName, "true"),
                new(
                    TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName,
                    string.Join(",", batch.Components.Select(c => c.ComponentId))),
                new(TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName, retainMetadataAfterTeardown ? "false" : "true"),
                new(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, environment.EnvironmentId.ToString(CultureInfo.InvariantCulture))
            };

            if (totalBatchCount > 1)
            {
                destroyProperties.Add(new PropertyPair(
                    TerraformDestroyOperationConstants.DestroyBatchCountPropertyName,
                    totalBatchCount.ToString(CultureInfo.InvariantCulture)));
                if (!string.IsNullOrWhiteSpace(batchCorrelationId))
                {
                    destroyProperties.Add(new PropertyPair(DestroyBatchCorrelationPropertyName, batchCorrelationId));
                }
                if (priorSiblingIds.Count > 0)
                {
                    destroyProperties.Add(new PropertyPair(
                        TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                        string.Join(",", priorSiblingIds)));
                }
            }

            var nonCatalogComponent = batch.Components.FirstOrDefault(
                c => c.TerraformSourceType != TerraformSourceType.Catalog);
            var priorRequest = nonCatalogComponent is not null
                ? _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                    environment.EnvironmentName,
                    batch.Project.ProjectName,
                    nonCatalogComponent.ComponentId)
                : null;
            var destroyBuildNumber = !string.IsNullOrWhiteSpace(priorRequest?.BuildNumber)
                ? priorRequest.BuildNumber
                : "ephemeral-ttl-destroy";

            return new DeploymentRequestDetail
            {
                EnvironmentName = environment.EnvironmentName,
                BuildDetail = new BuildDetail
                {
                    Project = batch.Project.ProjectName,
                    Uri = priorRequest?.BuildUri ?? string.Empty,
                    DropLocation = priorRequest?.DropLocation ?? string.Empty,
                    BuildNumber = destroyBuildNumber
                },
                Components = batch.Components.Select(c => c.ComponentName).ToList(),
                Properties = destroyProperties
            };
        }

        private void BackfillSiblingDestroyIds(List<(int RequestId, DeploymentRequestDetail Detail)> submittedBatches)
        {
            if (submittedBatches.Count <= 1)
            {
                return;
            }

            // Earlier batches did not know later batch IDs at submission time; backfill complete sibling IDs.
            for (var i = 0; i < submittedBatches.Count - 1; i++)
            {
                var (requestId, detail) = submittedBatches[i];
                var siblingIds = submittedBatches
                    .Where(b => b.RequestId != requestId)
                    .Select(b => b.RequestId);

                detail.Properties.RemoveAll(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                    StringComparison.OrdinalIgnoreCase));
                detail.Properties.Add(new PropertyPair(
                    TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                    string.Join(",", siblingIds)));

                _requestsPersistentSource.UpdateRequestDetails(requestId, _serializer.Serialize(detail));
            }
        }

        private async Task EmitAlertsForTeardownFailedEnvironmentsAsync(CancellationToken cancellationToken)
        {
            var failedEnvironments = _environmentsPersistentSource
                .GetEphemeralEnvironments(state: EphemeralEnvironmentStates.TeardownFailed)
                .ToList();

            var currentFailedIds = failedEnvironments.Select(e => e.EnvironmentId).ToHashSet();
            PruneAndBoundAlertSets(currentFailedIds);

            foreach (var failedEnv in failedEnvironments)
            {
                await EmitTeardownFailedAlertOnceAsync(
                    failedEnv,
                    $"Ephemeral environment '{failedEnv.EnvironmentName}' is in TeardownFailed state and requires operator attention.",
                    cancellationToken);
            }
        }

        private void PruneAndBoundAlertSets(HashSet<int> currentFailedIds)
        {
            _loggedTeardownFailedEnvironmentIds.RemoveWhere(id => !currentFailedIds.Contains(id));
            _alertedTeardownFailedEnvironmentIds.RemoveWhere(id => !currentFailedIds.Contains(id));

            TrimAlertSetToCap(_loggedTeardownFailedEnvironmentIds);
            TrimAlertSetToCap(_alertedTeardownFailedEnvironmentIds);
        }

        private static void TrimAlertSetToCap(HashSet<int> trackedIds)
        {
            if (trackedIds.Count <= MaxTrackedAlertEnvironmentIds)
            {
                return;
            }

            var excessCount = trackedIds.Count - MaxTrackedAlertEnvironmentIds;
            foreach (var id in trackedIds.OrderBy(x => x).Take(excessCount).ToList())
            {
                trackedIds.Remove(id);
            }
        }

        private static bool AddBoundedAlertTrackingId(HashSet<int> trackedIds, int environmentId)
        {
            if (trackedIds.Contains(environmentId))
            {
                return false;
            }

            if (trackedIds.Count >= MaxTrackedAlertEnvironmentIds)
            {
                trackedIds.Remove(trackedIds.Min());
            }

            return trackedIds.Add(environmentId);
        }

        private async Task EmitTeardownFailedAlertOnceAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken)
        {
            if (_alertedTeardownFailedEnvironmentIds.Contains(environment.EnvironmentId))
            {
                return;
            }

            var isFirstNotificationForEpisode = AddBoundedAlertTrackingId(
                _loggedTeardownFailedEnvironmentIds,
                environment.EnvironmentId);
            if (isFirstNotificationForEpisode)
            {
                _logger.LogError(
                    "ALERT: Ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) entered TeardownFailed state. {Reason}",
                    environment.EnvironmentName,
                    environment.EnvironmentId,
                    reason);
            }

            var delivered = true;
            if (_alertPublisher is not null)
            {
                try
                {
                    delivered = await _alertPublisher.PublishTeardownFailureAlertAsync(
                        environment,
                        reason,
                        cancellationToken);
                }
                catch (Exception ex)
                {
                    delivered = false;
                    _logger.LogWarning(
                        ex,
                        "Failed to publish teardown failure alert for ephemeral environment '{EnvironmentName}' ({EnvironmentId}).",
                        environment.EnvironmentName,
                        environment.EnvironmentId);
                }
            }

            if (delivered)
            {
                AddBoundedAlertTrackingId(_alertedTeardownFailedEnvironmentIds, environment.EnvironmentId);
            }

            if (isFirstNotificationForEpisode)
            {
                OnTeardownFailedAlert?.Invoke(environment, reason);
            }
        }
    }
}
