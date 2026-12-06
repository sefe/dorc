using System.Collections.Concurrent;
using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;

namespace Dorc.Api.Properties
{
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
        private const int MaxRequestsPerWindow = 60;
        private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);

        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _userBuckets =
            new(StringComparer.OrdinalIgnoreCase);

        public VariablePreviewAuthorizer(ISecurityPrivilegesChecker securityPrivilegesChecker)
        {
            _securityPrivilegesChecker = securityPrivilegesChecker;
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
            var identityKey = user?.Identity?.Name;
            if (string.IsNullOrWhiteSpace(identityKey))
            {
                identityKey = "anonymous";
            }

            var now = DateTimeOffset.UtcNow;
            var cutoff = now - WindowDuration;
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
    }
}
