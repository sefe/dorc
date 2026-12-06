using System.Security.Claims;
using System.Text.RegularExpressions;
using Dorc.ApiModel;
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

        private readonly IPropertiesPersistentSource _propertiesPersistentSource;
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly ILogger<VariableDependencyFinder> _logger;
        private readonly PropertyParser _parser = new();

        public VariableDependencyFinder(
            IPropertiesPersistentSource propertiesPersistentSource,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            ILogger<VariableDependencyFinder> logger)
        {
            _propertiesPersistentSource = propertiesPersistentSource;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _logger = logger;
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

            var tokenRegex = new Regex(
                $@"(?<!\$)\${Regex.Escape(targetPropertyName)}\$(?!\$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));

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
                        targetPropertyName);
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

                    var candidateName = prop.Property?.Name;
                    if (string.IsNullOrWhiteSpace(candidateName) || string.IsNullOrWhiteSpace(prop.Value))
                    {
                        continue;
                    }

                    // Defense-in-depth: never inspect or leak secure values even if a mock returns one.
                    if (prop.Property?.Secure == true)
                    {
                        continue;
                    }

                    bool matched;
                    bool isUnparseable;
                    try
                    {
                        (matched, isUnparseable) = MatchesPropertyToken(prop.Value, targetPropertyName, tokenRegex);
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

                    var trimmedScope = string.IsNullOrWhiteSpace(prop.PropertyValueFilter)
                        ? string.Empty
                        : prop.PropertyValueFilter.Trim();
                    var normalizedScope = string.IsNullOrEmpty(trimmedScope) ? "Default" : trimmedScope;
                    var dedupKey = $"{candidateName.Trim()}|{normalizedScope}";
                    if (!seen.Add(dedupKey))
                    {
                        continue;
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

                if (page.Length < DefaultPageSize)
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

        private (bool Matched, bool IsUnparseable) MatchesPropertyToken(
            string rawValue,
            string targetPropertyName,
            Regex tokenRegex)
        {
            try
            {
                foreach (var token in _parser.Parse(rawValue))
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
                // Unclosed/malformed $ token: fall back to regex match and flag row as unparseable.
                var withoutEscapedDollarPairs = rawValue.Replace("$$", "\u0000");
                var regexMatched = tokenRegex.IsMatch(withoutEscapedDollarPairs);
                return (regexMatched, regexMatched);
            }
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
