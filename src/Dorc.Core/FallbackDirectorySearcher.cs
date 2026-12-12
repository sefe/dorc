using Azure.Identity;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Kiota.Abstractions;

namespace Dorc.Core
{
    // Primary/fallback pair over IActiveDirectorySearcher: every call goes to the primary
    // (Graph) first; the fallback (on-prem AD, Windows-only hosts) is consulted only when
    // the primary fails for AVAILABILITY reasons. A definitive answer from Graph — empty
    // results, or the ArgumentException the searcher contract uses for "no such entity" and
    // for guard-rejected input — is a real answer and must not become an AD query, or the
    // two directories could disagree about who exists depending on transient Graph health
    // (and input that failed the injection guard would be replayed against LDAP).
    public class FallbackDirectorySearcher : IActiveDirectorySearcher
    {
        private readonly IActiveDirectorySearcher _primary;
        private readonly IActiveDirectorySearcher _fallback;
        private readonly ILogger _log;

        public FallbackDirectorySearcher(
            IActiveDirectorySearcher primary,
            IActiveDirectorySearcher fallback,
            ILogger<FallbackDirectorySearcher> log)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
            _log = log;
        }

        public List<UserElementApiModel> Search(string objectName)
            => Invoke(s => s.Search(objectName), nameof(Search));

        public UserElementApiModel GetUserData(string name)
            // Fail closed on identity lookup: on-prem AD GetUserData uses prefix filters and
            // returns the first active match, which could resolve an identity to a different
            // account during a Graph outage (e.g. granting project ownership ACLs to the wrong user).
            => Invoke(
                s => s.GetUserData(name),
                nameof(GetUserData),
                allowFallback: false,
                noFallbackReason: "on-prem AD GetUserData uses prefix matching and can resolve to a different account");

        public UserElementApiModel GetUserDataById(string id)
            => Invoke(
                s => s.GetUserDataById(id),
                nameof(GetUserDataById),
                allowFallback: !Guid.TryParse(id, out _),
                noFallbackReason: "the input identifier is an Entra GUID");

        public List<string> GetSidsForUser(string username)
            // Fail closed on membership expansion: on-prem AD cannot return Entra cloud-group
            // identifiers, so falling back during a Graph outage would drop cloud-group denies
            // while legacy SID allows still matched, and CachedUserGroupReader would cache the
            // incomplete authorization list.
            => Invoke(
                s => s.GetSidsForUser(username),
                nameof(GetSidsForUser),
                allowFallback: false,
                noFallbackReason: "on-prem AD fallback omits Entra cloud-group identifiers required for complete authorization and deny evaluation");

        public string? GetGroupSidIfUserIsMemberRecursive(string userName, string groupName, string domainName)
            => Invoke(s => s.GetGroupSidIfUserIsMemberRecursive(userName, groupName, domainName),
                nameof(GetGroupSidIfUserIsMemberRecursive));

        private T Invoke<T>(
            Func<IActiveDirectorySearcher, T> call,
            string operation,
            bool allowFallback = true,
            string? noFallbackReason = null)
        {
            try
            {
                return call(_primary);
            }
            catch (ArgumentException)
            {
                // The searcher contract throws ArgumentException for "entity not found" and
                // for input rejected by the validation guard. Both are definitive answers,
                // not availability failures — falling back would let who-exists vary with
                // Graph health and replay guard-rejected input against the LDAP path.
                throw;
            }
            catch (Exception primaryEx) when (IsPermissionFailure(primaryEx))
            {
                // Permission/authorization failures (e.g. UnauthorizedAccessException or
                // Graph 401/403 ApiException, including when wrapped in ProviderException)
                // are not transient availability outages and must not be masked by fallback.
                throw;
            }
            catch (Exception primaryEx)
            {
                if (!allowFallback)
                {
                    _log.LogWarning(primaryEx,
                        "{Operation} failed against {Primary}; skipping {Fallback} because {Reason}.",
                        operation, _primary.GetType().Name, _fallback.GetType().Name, noFallbackReason ?? "fallback is disabled for this operation");
                    throw;
                }

                _log.LogWarning(primaryEx,
                    "{Operation} failed against {Primary}; falling back to {Fallback}.",
                    operation, _primary.GetType().Name, _fallback.GetType().Name);

                return call(_fallback);
            }
        }

        internal static bool IsPermissionFailure(Exception ex)
        {
            var pending = new Stack<Exception>();
            pending.Push(ex);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (current is UnauthorizedAccessException or AuthenticationFailedException)
                {
                    return true;
                }

                if (current is ApiException apiEx && apiEx.ResponseStatusCode is 401 or 403)
                {
                    return true;
                }

                if (current is AggregateException agg)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        pending.Push(inner);
                    }
                }
                else if (current.InnerException != null)
                {
                    pending.Push(current.InnerException);
                }
            }

            return false;
        }
    }
}
