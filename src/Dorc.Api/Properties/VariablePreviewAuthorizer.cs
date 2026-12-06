using System.Collections.Concurrent;
using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;

namespace Dorc.Api.Properties
{
    public interface IVariablePreviewRateLimiter
    {
        bool TryAcquirePreviewPermit(ClaimsPrincipal user);
    }

    public sealed class VariablePreviewRateLimiter : IVariablePreviewRateLimiter
    {
        private const int MaxRequestsPerWindow = 60;
        private const int PruneThreshold = 256;
        private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);

        private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _userBuckets =
            new(StringComparer.OrdinalIgnoreCase);
        private long _lastPruneTicks;

        public bool TryAcquirePreviewPermit(ClaimsPrincipal user)
        {
            var identityKey =
                user?.FindFirst("oid")?.Value
                ?? user?.FindFirst("sub")?.Value
                ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? user?.Identity?.Name;
            if (string.IsNullOrWhiteSpace(identityKey))
            {
                identityKey = "anonymous";
            }

            var now = DateTimeOffset.UtcNow;
            var cutoff = now - WindowDuration;
            PruneIdleBucketsIfNeeded(now, cutoff);

            var bucket = _userBuckets.GetOrAdd(identityKey, _ => new Queue<DateTimeOffset>());

            lock (bucket)
            {
                while (bucket.Count > 0 && bucket.Peek() <= cutoff)
                {
                    bucket.Dequeue();
                }

                if (bucket.Count >= MaxRequestsPerWindow)
                {
                    return false;
                }

                bucket.Enqueue(now);
                return true;
            }
        }

        private void PruneIdleBucketsIfNeeded(DateTimeOffset now, DateTimeOffset cutoff)
        {
            if (_userBuckets.Count <= PruneThreshold)
            {
                return;
            }

            var lastTicks = Interlocked.Read(ref _lastPruneTicks);
            if (now.UtcTicks - lastTicks < WindowDuration.Ticks)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastPruneTicks, now.UtcTicks, lastTicks) != lastTicks)
            {
                return;
            }

            foreach (var kvp in _userBuckets)
            {
                var shouldRemove = false;
                lock (kvp.Value)
                {
                    while (kvp.Value.Count > 0 && kvp.Value.Peek() <= cutoff)
                    {
                        kvp.Value.Dequeue();
                    }

                    shouldRemove = kvp.Value.Count == 0;
                }

                if (shouldRemove)
                {
                    _userBuckets.TryRemove(new KeyValuePair<string, Queue<DateTimeOffset>>(kvp.Key, kvp.Value));
                }
            }
        }
    }

    public interface IVariablePreviewAuthorizer
    {
        bool CanAccessEnvironmentForPreview(ClaimsPrincipal user, EnvironmentApiModel? environment);

        bool TryAcquirePreviewPermit(ClaimsPrincipal user);
    }

    /// <summary>
    /// Shared authorization and per-user rate-limiting gate for variable preview and scope endpoints.
    /// </summary>
    public sealed class VariablePreviewAuthorizer : IVariablePreviewAuthorizer
    {
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IVariablePreviewRateLimiter _rateLimiter;

        public VariablePreviewAuthorizer(
            ISecurityPrivilegesChecker securityPrivilegesChecker,
            IVariablePreviewRateLimiter? rateLimiter = null)
        {
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _rateLimiter = rateLimiter ?? new VariablePreviewRateLimiter();
        }

        public bool CanAccessEnvironmentForPreview(ClaimsPrincipal user, EnvironmentApiModel? environment)
        {
            if (environment == null || string.IsNullOrWhiteSpace(environment.EnvironmentName))
            {
                return false;
            }

            var envName = environment.EnvironmentName;
            return environment.UserEditable ||
                   environment.IsOwner ||
                   _securityPrivilegesChecker.CanModifyEnvironment(user, envName) ||
                   _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(user, envName) ||
                   _securityPrivilegesChecker.CanReadSecrets(user, envName);
        }

        public bool TryAcquirePreviewPermit(ClaimsPrincipal user)
        {
            return _rateLimiter.TryAcquirePreviewPermit(user);
        }
    }
}
