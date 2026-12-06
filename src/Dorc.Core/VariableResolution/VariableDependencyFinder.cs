using System.Security.Claims;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.Core.VariableResolution
{
    public interface IVariableDependencyFinder
    {
        VariableDependencyLookupResult FindDependents(
            string propertyName,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed record VariableDependencyLookupResult(
        bool PropertyExists,
        PropertyUsageResponseApiModel Response);

    /// <summary>
    /// Scans non-secure property values via keyset paging to find references to an existing property
    /// ("Where Used"). Never decrypts secure property values and never logs raw property content.
    /// </summary>
    public sealed class VariableDependencyFinder : IVariableDependencyFinder
    {
        private const int DefaultPageSize = 500;
        private const int MaxSnippetLength = 120;
        private const int MaxReferences = 1000;

        private readonly IPropertiesPersistentSource _propertiesPersistentSource;
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly ILogger<VariableDependencyFinder> _logger;
        private readonly IEnvironmentsPersistentSource? _environmentsPersistentSource;
        private readonly ISecurityPrivilegesChecker? _securityPrivilegesChecker;
        private readonly IRolePrivilegesChecker? _rolePrivilegesChecker;
        private readonly PropertyParser _parser = new();

        public VariableDependencyFinder(
            IPropertiesPersistentSource propertiesPersistentSource,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            ILogger<VariableDependencyFinder> logger,
            IEnvironmentsPersistentSource? environmentsPersistentSource = null,
            ISecurityPrivilegesChecker? securityPrivilegesChecker = null,
            IRolePrivilegesChecker? rolePrivilegesChecker = null)
        {
            _propertiesPersistentSource = propertiesPersistentSource;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _rolePrivilegesChecker = rolePrivilegesChecker;
        }

        public VariableDependencyLookupResult FindDependents(
            string propertyName,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var targetPropertyName = propertyName.Trim();
            var existingProperty = _propertiesPersistentSource.GetProperty(targetPropertyName);
            if (existingProperty == null)
            {
                return new VariableDependencyLookupResult(
                    false,
                    new PropertyUsageResponseApiModel { IsComplete = true });
            }

            var references = new List<PropertyUsageReferenceApiModel>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var isComplete = true;

            var requiresScopeAuth = _environmentsPersistentSource != null &&
                                    !(_rolePrivilegesChecker?.IsAdmin(user) ?? false);
            Dictionary<string, EnvironmentApiModel>? environmentsByName = null;
            Dictionary<string, bool>? scopeAuthCache = requiresScopeAuth
                ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                : null;

            bool IsScopeAuthorized(string scopeName)
            {
                if (!requiresScopeAuth || string.IsNullOrEmpty(scopeName))
                {
                    return true;
                }

                if (scopeAuthCache!.TryGetValue(scopeName, out var cachedAllowed))
                {
                    return cachedAllowed;
                }

                if (environmentsByName == null)
                {
                    environmentsByName = new Dictionary<string, EnvironmentApiModel>(StringComparer.OrdinalIgnoreCase);
                    foreach (var env in _environmentsPersistentSource!.GetEnvironments(user) ?? Enumerable.Empty<EnvironmentApiModel>())
                    {
                        if (!string.IsNullOrWhiteSpace(env.EnvironmentName))
                        {
                            environmentsByName[env.EnvironmentName.Trim()] = env;
                        }
                    }
                }

                var allowed = false;
                if (environmentsByName.TryGetValue(scopeName, out var matchedEnv))
                {
                    allowed = matchedEnv.UserEditable ||
                              matchedEnv.IsOwner ||
                              (_securityPrivilegesChecker != null &&
                               (_securityPrivilegesChecker.CanModifyEnvironment(user, matchedEnv.EnvironmentName) ||
                                _securityPrivilegesChecker.CanReadSecrets(user, matchedEnv.EnvironmentName)));
                }

                scopeAuthCache[scopeName] = allowed;
                return allowed;
            }

            long afterId = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                PropertyValueDto[] page;
                try
                {
                    page = _propertyValuesPersistentSource.GetNonSecurePropertyValuesAfterId(
                        afterId,
                        DefaultPageSize,
                        targetPropertyName);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        ex,
                        "WhereUsed scan halted after PropertyValueId {AfterId} for property '{PropertyName}'.",
                        afterId,
                        SanitizeForLog(targetPropertyName));
                    isComplete = false;
                    break;
                }

                if (page == null || page.Length == 0)
                {
                    break;
                }

                foreach (var prop in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (prop.Id > afterId)
                    {
                        afterId = prop.Id;
                    }

                    var property = prop.Property;
                    var candidateName = property?.Name;
                    if (string.IsNullOrWhiteSpace(candidateName) || string.IsNullOrWhiteSpace(prop.Value))
                    {
                        continue;
                    }

                    // Defense-in-depth: never inspect or leak secure values even if a mock returns one.
                    if (property!.Secure)
                    {
                        continue;
                    }

                    var trimmedScope = string.IsNullOrWhiteSpace(prop.PropertyValueFilter)
                        ? string.Empty
                        : prop.PropertyValueFilter.Trim();

                    bool matched;
                    bool isUnparseable;
                    try
                    {
                        (matched, isUnparseable) = MatchesPropertyValue(prop.Value, property.IsArray, targetPropertyName);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(
                            ex,
                            "WhereUsed failed to inspect PropertyValueId {PropertyValueId}.",
                            prop.Id);
                        isComplete = false;
                        continue;
                    }

                    if (!matched)
                    {
                        continue;
                    }

                    if (!IsScopeAuthorized(trimmedScope))
                    {
                        continue;
                    }

                    var normalizedScope = string.IsNullOrEmpty(trimmedScope) ? "Default" : trimmedScope;
                    // Key by property identity and raw nullable/empty scope filter so global ("") and an
                    // environment literally named "Default" never collide.
                    var identityPrefix = property.Id > 0 ? property.Id.ToString() : candidateName.Trim();
                    var dedupKey = $"{identityPrefix}\0{trimmedScope}";
                    if (!seen.Add(dedupKey))
                    {
                        continue;
                    }

                    if (references.Count >= MaxReferences)
                    {
                        isComplete = false;
                        break;
                    }

                    references.Add(new PropertyUsageReferenceApiModel
                    {
                        PropertyName = candidateName.Trim(),
                        Scope = normalizedScope,
                        PropertyValueFilter = trimmedScope,
                        RawValueSnippet = BuildRawValueSnippet(prop.Value),
                        IsSecure = false,
                        IsUnparseable = isUnparseable
                    });
                }

                if (!isComplete || page.Length < DefaultPageSize)
                {
                    break;
                }
            }

            var ordered = references
                .OrderBy(r => !string.Equals(r.Scope, "Default", StringComparison.OrdinalIgnoreCase))
                .ThenBy(r => r.Scope, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.PropertyName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new VariableDependencyLookupResult(
                true,
                new PropertyUsageResponseApiModel
                {
                    Items = ordered,
                    IsComplete = isComplete
                });
        }

        private (bool Matched, bool IsUnparseable) MatchesPropertyValue(
            string rawValue,
            bool isArray,
            string targetPropertyName)
        {
            if (isArray && rawValue.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                try
                {
                    var elements = JsonSerializer.Deserialize<string[]>(rawValue);
                    if (elements != null)
                    {
                        var anyMatched = false;
                        var anyUnparseable = false;
                        foreach (var element in elements)
                        {
                            if (string.IsNullOrEmpty(element))
                            {
                                continue;
                            }

                            var (elemMatched, elemUnparseable) = MatchesPropertyToken(element, targetPropertyName);
                            if (elemMatched)
                            {
                                anyMatched = true;
                                anyUnparseable |= elemUnparseable;
                            }
                        }

                        if (anyMatched)
                        {
                            return (true, anyUnparseable);
                        }
                    }
                }
                catch (JsonException)
                {
                    // Fall through to raw string inspection for malformed JSON arrays.
                }
            }

            return MatchesPropertyToken(rawValue, targetPropertyName);
        }

        private (bool Matched, bool IsUnparseable) MatchesPropertyToken(
            string rawValue,
            string targetPropertyName)
        {
            try
            {
                // Materialize all tokens so trailing malformed tokens (e.g. "$Target$ $Unclosed")
                // are always validated before returning a match.
                var tokens = _parser.Parse(rawValue).ToList();
                foreach (var token in tokens)
                {
                    if (token is PropertyToken propertyToken &&
                        string.Equals(propertyToken.Value, targetPropertyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return (true, false);
                    }
                }

                return (false, false);
            }
            catch (InvalidOperationException)
            {
                // Unclosed/malformed $ token: fall back to token-aware scan so adjacent
                // tokens such as $DbHost$$Port$ remain detectable, and flag row as unparseable.
                var fallbackMatched = FallbackMatchesPropertyToken(rawValue, targetPropertyName);
                return (fallbackMatched, fallbackMatched);
            }
        }

        private static bool FallbackMatchesPropertyToken(string rawValue, string targetPropertyName)
        {
            var i = 0;
            while (i < rawValue.Length)
            {
                if (rawValue[i] != '$')
                {
                    i++;
                    continue;
                }

                // Escaped literal $$ outside a token
                if (i + 1 < rawValue.Length && rawValue[i + 1] == '$')
                {
                    i += 2;
                    continue;
                }

                var closing = FindFallbackClosingDollar(rawValue, i + 1);
                if (closing > i + 1)
                {
                    var candidate = rawValue.Substring(i + 1, closing - (i + 1));
                    if (VariableTokenRules.IsValidTokenName(candidate))
                    {
                        if (string.Equals(candidate, targetPropertyName, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        i = closing + 1;
                        continue;
                    }
                }

                i++;
            }

            return false;
        }

        private static int FindFallbackClosingDollar(string value, int startIndex)
        {
            for (var idx = startIndex; idx < value.Length; idx++)
            {
                var ch = value[idx];
                if (ch == '$')
                {
                    return idx;
                }

                if (!VariableTokenRules.IsValidTokenNameCharacter(ch))
                {
                    return -1;
                }
            }

            return -1;
        }

        private static string SanitizeForLog(string value)
        {
            return value.Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        private static string BuildRawValueSnippet(string rawValue)
        {
            var trimmed = rawValue.Trim();
            return trimmed.Length <= MaxSnippetLength
                ? trimmed
                : trimmed.Substring(0, MaxSnippetLength - 3) + "...";
        }
    }
}
