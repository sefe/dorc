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

        private sealed class UserBucket
        {
            public Queue<DateTimeOffset> Timestamps { get; } = new();
            public bool Detached { get; set; }
        }

        private readonly ConcurrentDictionary<string, UserBucket> _userBuckets =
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

            while (true)
            {
                var bucket = _userBuckets.GetOrAdd(identityKey, _ => new UserBucket());

                lock (bucket)
                {
                    if (bucket.Detached)
                    {
                        _userBuckets.TryRemove(new KeyValuePair<string, UserBucket>(identityKey, bucket));
                        continue;
                    }

                    while (bucket.Timestamps.Count > 0 && bucket.Timestamps.Peek() <= cutoff)
                    {
                        bucket.Timestamps.Dequeue();
                    }

                    if (bucket.Timestamps.Count >= MaxRequestsPerWindow)
                    {
                        return false;
                    }

                    bucket.Timestamps.Enqueue(now);
                    return true;
                }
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
                var bucket = kvp.Value;
                var detached = false;
                lock (bucket)
                {
                    if (bucket.Detached)
                    {
                        continue;
                    }

                    while (bucket.Timestamps.Count > 0 && bucket.Timestamps.Peek() <= cutoff)
                    {
                        bucket.Timestamps.Dequeue();
                    }

                    if (bucket.Timestamps.Count == 0)
                    {
                        bucket.Detached = true;
                        detached = true;
                    }
                }

                if (detached)
                {
                    _userBuckets.TryRemove(new KeyValuePair<string, UserBucket>(kvp.Key, bucket));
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
