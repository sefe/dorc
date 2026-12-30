using Dorc.ApiModel.MonitorRunnerApi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dorc.ApiModel
{
    /// <summary>
    /// Collects sensitive property values and redacts them from runner output
    /// without corrupting unrelated identifiers (such as variable names) when a
    /// sensitive value is a plain word like "password".
    /// </summary>
    public static class SensitiveValueRedactor
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

        public static IReadOnlyList<string> CollectFromProperties(
            IDictionary<string, VariableValue> properties,
            IEnumerable<string> explicitSensitivePropertyNames)
        {
            if (properties == null || properties.Count == 0)
                return Array.Empty<string>();

            var explicitNames = new HashSet<string>(
                explicitSensitivePropertyNames ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kvp in properties)
            {
                if (string.IsNullOrEmpty(kvp.Key))
                    continue;

                var isExplicitlySensitive = explicitNames.Contains(kvp.Key);
                var matchesKeyNameHeuristic = explicitNames.Count == 0
                    && MatchesSensitiveKeyHeuristic(kvp.Key);
                if (!isExplicitlySensitive && !matchesKeyNameHeuristic)
                    continue;

                var value = kvp.Value?.Value;
                if (value == null)
                    continue;

                if (value is IEnumerable<string> arrayElements)
                {
                    foreach (var element in arrayElements)
                    {
                        if (!string.IsNullOrWhiteSpace(element)
                            && (isExplicitlySensitive || PassesHeuristicValueFilter(element)))
                        {
                            values.Add(element);
                        }
                    }
                    continue;
                }

                var raw = value.ToString();
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                if (!isExplicitlySensitive && !PassesHeuristicValueFilter(raw))
                    continue;

                values.Add(raw);
                if (raw.TrimStart().StartsWith("[", StringComparison.Ordinal))
                {
                    TryCollectJsonStringArrayElements(raw, values);
                }
            }

            return values
                .OrderByDescending(v => v.Length)
                .ToList();
        }

        public static string Redact(string text, IEnumerable<string> sensitiveValues)
        {
            if (string.IsNullOrEmpty(text) || sensitiveValues == null)
                return text;

            var redacted = text;
            foreach (var secret in sensitiveValues)
            {
                if (string.IsNullOrEmpty(secret)
                    || string.Equals(secret, RequestPropertyRedaction.Marker, StringComparison.Ordinal))
                {
                    continue;
                }

                if (IsPlainWord(secret))
                {
                    redacted = Regex.Replace(
                        redacted,
                        "(?<![A-Za-z0-9_])" + Regex.Escape(secret) + "(?![A-Za-z0-9_])",
                        RequestPropertyRedaction.Marker,
                        RegexOptions.CultureInvariant,
                        RegexTimeout);
                }
                else
                {
                    redacted = redacted.Replace(secret, RequestPropertyRedaction.Marker);
                }
            }

            return redacted;
        }

        private static bool MatchesSensitiveKeyHeuristic(string key)
        {
            return key.IndexOf("Password", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("Secret", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("Token", StringComparison.OrdinalIgnoreCase) >= 0
                || key.IndexOf("ApiKey", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool PassesHeuristicValueFilter(string value)
        {
            return value.Length >= 4 && !long.TryParse(value, out _);
        }

        private static void TryCollectJsonStringArrayElements(string raw, HashSet<string> values)
        {
            try
            {
                var elements = JsonSerializer.Deserialize<string[]>(raw);
                foreach (var element in elements)
                {
                    if (!string.IsNullOrWhiteSpace(element))
                    {
                        values.Add(element);
                    }
                }
            }
            catch (JsonException)
            {
                // Value is not a JSON string array; full string is already collected
            }
        }

        private static bool IsPlainWord(string value)
        {
            foreach (var c in value)
            {
                var isAsciiLetter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                if (!isAsciiLetter)
                    return false;
            }
            return true;
        }
    }
}
