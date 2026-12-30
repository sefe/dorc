using System.Text.Json;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.Monitor.Notifications;
using Dorc.Monitor.Notifications.Teams;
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

    public interface IEphemeralTeardownAlertDispatcher
    {
        Action<EnvironmentApiModel, string>? OnTeardownFailedAlert { get; set; }

        Task EmitTeardownFailedAlertOnceAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken);

        Task EmitAlertsForTeardownFailedEnvironmentsAsync(
            IReadOnlyList<EnvironmentApiModel> failedEnvironments,
            CancellationToken cancellationToken);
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
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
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

    public sealed class EphemeralTeardownAlertDispatcher : IEphemeralTeardownAlertDispatcher
    {
        internal const int MaxTrackedAlertEnvironmentIds = 1024;

        private readonly ILogger<EphemeralTeardownAlertDispatcher> _logger;
        private readonly ITeardownFailureAlertPublisher? _alertPublisher;
        private readonly object _syncRoot = new();
        private readonly HashSet<int> _loggedTeardownFailedEnvironmentIds = new();
        private readonly HashSet<int> _alertedTeardownFailedEnvironmentIds = new();
        private readonly Dictionary<int, long> _episodeGenerations = new();
        private readonly Dictionary<int, long> _inFlightAlertGenerations = new();

        public Action<EnvironmentApiModel, string>? OnTeardownFailedAlert { get; set; }

        public EphemeralTeardownAlertDispatcher(
            ILogger<EphemeralTeardownAlertDispatcher> logger,
            ITeardownFailureAlertPublisher? alertPublisher = null)
        {
            ArgumentNullException.ThrowIfNull(logger);
            _logger = logger;
            _alertPublisher = alertPublisher;
        }

        public async Task EmitAlertsForTeardownFailedEnvironmentsAsync(
            IReadOnlyList<EnvironmentApiModel> failedEnvironments,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(failedEnvironments);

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

        public async Task EmitTeardownFailedAlertOnceAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(environment);

            long generation;
            bool isFirstNotificationForEpisode;
            lock (_syncRoot)
            {
                generation = _episodeGenerations.GetValueOrDefault(environment.EnvironmentId);
                if (_alertedTeardownFailedEnvironmentIds.Contains(environment.EnvironmentId) ||
                    (_inFlightAlertGenerations.TryGetValue(environment.EnvironmentId, out var inFlightGeneration) &&
                     inFlightGeneration == generation))
                {
                    return;
                }

                _inFlightAlertGenerations[environment.EnvironmentId] = generation;
                isFirstNotificationForEpisode = AddBoundedAlertTrackingId(
                    _loggedTeardownFailedEnvironmentIds,
                    environment.EnvironmentId);
            }

            var delivered = false;
            try
            {
                if (isFirstNotificationForEpisode)
                {
                    _logger.LogError(
                        "ALERT: Ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) entered TeardownFailed state. {Reason}",
                        environment.EnvironmentName,
                        environment.EnvironmentId,
                        reason);
                }

                delivered = await TryDeliverAlertAsync(environment, reason, cancellationToken);
            }
            finally
            {
                lock (_syncRoot)
                {
                    if (_episodeGenerations.GetValueOrDefault(environment.EnvironmentId) == generation)
                    {
                        var wasInFlightForGeneration =
                            _inFlightAlertGenerations.TryGetValue(environment.EnvironmentId, out var inFlightGeneration) &&
                            inFlightGeneration == generation &&
                            _inFlightAlertGenerations.Remove(environment.EnvironmentId);

                        if (delivered && wasInFlightForGeneration && _loggedTeardownFailedEnvironmentIds.Contains(environment.EnvironmentId))
                        {
                            AddBoundedAlertTrackingId(_alertedTeardownFailedEnvironmentIds, environment.EnvironmentId);
                        }
                    }
                }
            }

            if (isFirstNotificationForEpisode)
            {
                OnTeardownFailedAlert?.Invoke(environment, reason);
            }
        }

        private async Task<bool> TryDeliverAlertAsync(
            EnvironmentApiModel environment,
            string reason,
            CancellationToken cancellationToken)
        {
            if (_alertPublisher is null)
            {
                return true;
            }

            try
            {
                return await _alertPublisher.PublishTeardownFailureAlertAsync(
                    environment,
                    reason,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to publish teardown failure alert for ephemeral environment '{EnvironmentName}' ({EnvironmentId}).",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                return false;
            }
        }

        private void PruneAndBoundAlertSets(HashSet<int> currentFailedIds)
        {
            lock (_syncRoot)
            {
                var prunedIds = new HashSet<int>();
                foreach (var id in _loggedTeardownFailedEnvironmentIds)
                {
                    if (!currentFailedIds.Contains(id))
                    {
                        prunedIds.Add(id);
                    }
                }

                foreach (var id in _alertedTeardownFailedEnvironmentIds)
                {
                    if (!currentFailedIds.Contains(id))
                    {
                        prunedIds.Add(id);
                    }
                }

                foreach (var id in _inFlightAlertGenerations.Keys)
                {
                    if (!currentFailedIds.Contains(id))
                    {
                        prunedIds.Add(id);
                    }
                }

                foreach (var id in prunedIds)
                {
                    _loggedTeardownFailedEnvironmentIds.Remove(id);
                    _alertedTeardownFailedEnvironmentIds.Remove(id);
                    _inFlightAlertGenerations.Remove(id);
                    _episodeGenerations[id] = _episodeGenerations.GetValueOrDefault(id) + 1;
                }

                TrimAlertSetToCap(_loggedTeardownFailedEnvironmentIds);
                TrimAlertSetToCap(_alertedTeardownFailedEnvironmentIds);
                TrimGenerationMapToCap(_episodeGenerations, currentFailedIds);
            }
        }

        private void TrimGenerationMapToCap(Dictionary<int, long> generations, HashSet<int> currentFailedIds)
        {
            if (generations.Count <= MaxTrackedAlertEnvironmentIds)
            {
                return;
            }

            var excessCount = generations.Count - MaxTrackedAlertEnvironmentIds;
            foreach (var id in generations.Keys
                         .Where(id => !currentFailedIds.Contains(id) && !_inFlightAlertGenerations.ContainsKey(id))
                         .OrderBy(x => x)
                         .Take(excessCount)
                         .ToList())
            {
                generations.Remove(id);
            }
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
    }
}
