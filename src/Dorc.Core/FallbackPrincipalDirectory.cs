using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Kiota.Abstractions;

namespace Dorc.Core
{
    // Primary/fallback pair over IPrincipalDirectory: every call goes to the primary
    // (Graph) first; the fallback (on-prem AD, Windows-only hosts) is consulted only when
    // the primary fails for AVAILABILITY reasons. A definitive answer from Graph — empty
    // results, or the ArgumentException the searcher contract uses for "no such entity" and
    // for guard-rejected input — is a real answer and must not become an AD query, or the
    // two directories could disagree about who exists depending on transient Graph health
    // (and input that failed the injection guard would be replayed against LDAP).
    public class FallbackPrincipalDirectory : IPrincipalDirectory
    {
        private readonly IPrincipalDirectory _primary;
        private readonly IPrincipalDirectory _fallback;
        private readonly ILogger _log;

        public FallbackPrincipalDirectory(
            IPrincipalDirectory primary,
            IPrincipalDirectory fallback,
            ILogger<FallbackPrincipalDirectory> log)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
            _fallback = fallback ?? throw new ArgumentNullException(nameof(fallback));
            _log = log;
        }

        public List<DirectoryPrincipalApiModel> Search(string objectName)
            => Invoke(d => d.Search(objectName), nameof(Search));

        public DirectoryPrincipalApiModel FindByName(string name)
            // Fail closed on identity lookup: on-prem AD FindByName uses prefix filters and
            // returns the first active match, which could resolve an identity to a different
            // account during a Graph outage (e.g. granting project ownership ACLs to the wrong user).
            => Invoke(
                d => d.FindByName(name),
                nameof(FindByName),
                allowFallback: false,
                noFallbackReason: "on-prem AD FindByName uses prefix matching and can resolve to a different account");

        public DirectoryPrincipalApiModel FindById(string id)
            => Invoke(
                d => d.FindById(id),
                nameof(FindById),
                allowFallback: !Guid.TryParse(id, out _),
                noFallbackReason: "the input identifier is an Entra GUID");

        public List<string> GetIdentifiersForUser(string username)
            // Fail closed on membership expansion: on-prem AD cannot return Entra cloud-group
            // identifiers, so falling back during a Graph outage would drop cloud-group denies
            // while legacy SID allows still matched, and CachedPrincipalReader would cache the
            // incomplete authorization list.
            => Invoke(
                d => d.GetIdentifiersForUser(username),
                nameof(GetIdentifiersForUser),
                allowFallback: false,
                noFallbackReason: "on-prem AD fallback omits Entra cloud-group identifiers required for complete authorization and deny evaluation");

        public string? FindGroupIfMember(string userName, string groupName, string domainName)
            => Invoke(d => d.FindGroupIfMember(userName, groupName, domainName), nameof(FindGroupIfMember));

        private T Invoke<T>(
            Func<IPrincipalDirectory, T> call,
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
            catch (Exception primaryEx) when (IsCallerCancellation(primaryEx))
            {
                // Caller cancellation is the caller giving up, not the primary failing — retrying
                // the same work against AD would outlive the request that asked for it.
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

        internal static bool IsCallerCancellation(Exception ex)
        {
            if (ex is not OperationCanceledException oce)
            {
                return false;
            }

            // HttpClient timeouts surface as TaskCanceledException wrapping TimeoutException
            // (or with an unsignaled token). Treat those as availability failures so fallback runs.
            if (oce is TaskCanceledException tce && (tce.InnerException is TimeoutException || !tce.CancellationToken.IsCancellationRequested))
            {
                return false;
            }

            return true;
        }

        internal static bool IsPermissionFailure(Exception ex)
        {
            var pending = new Stack<Exception>();
            pending.Push(ex);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (current is UnauthorizedAccessException)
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
