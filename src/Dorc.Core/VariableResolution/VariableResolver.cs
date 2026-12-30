using System.Collections.Concurrent;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.Core.VariableResolution
{
    public class VariableResolver : IVariableResolver
    {
        private readonly PropertyExpressionEvaluator _expressionEvaluator;

        private readonly ConcurrentDictionary<string, VariableValue?> localProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, VariableValue?> _requestSuppliedValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> _arrayProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ThreadLocal<HashSet<string>> _activeResolutionPath =
            new(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        private readonly RequestSuppliedPropertyTracker _requestSuppliedProperties = new();
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly IPropertyEvaluator _propertyEvaluator;
        private readonly ILogger _logger;

        public VariableResolver(IPropertyValuesPersistentSource propertyValuesPersistentSource, ILoggerFactory loggerFactory, IPropertyEvaluator propertyEvaluator)
        {
            _propertyEvaluator = propertyEvaluator;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            
            _expressionEvaluator = new PropertyExpressionEvaluator(loggerFactory.CreateLogger<PropertyExpressionEvaluator>());
            _logger = loggerFactory.CreateLogger<VariableResolver>();
        }

        public bool PropertiesLoaded()
        {
            return localProperties.Any() || _requestSuppliedValues.Any();
        }

        public IDictionary<string, VariableValue> LocalProperties()
        {
            return localProperties.Keys
                .Concat(_requestSuppliedValues.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .AsParallel()
                .ToDictionary(x => x, x => GetPropertyValue(x)!);
        }

        public IDictionary<string, VariableValue> LoadProperties()
        {
            foreach (var propertyValuePair in _propertyValuesPersistentSource.LoadAllPropertiesIntoCache())
            {
                if (propertyValuePair.Value.Property is { IsArray: true })
                {
                    _arrayProperties[propertyValuePair.Key] = true;
                }

                if (!localProperties.ContainsKey(propertyValuePair.Key)
                    && !_requestSuppliedValues.ContainsKey(propertyValuePair.Key))
                {
                    SetPropertyValue(propertyValuePair.Key, propertyValuePair.Value.Value);
                }
            }

            var dictionary = localProperties.Keys
                .Concat(_requestSuppliedValues.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .AsParallel()
                .Select(x => new { Key = x, Value = GetPropertyValue(x) })
                .Where(x => x.Value != null)
                .ToDictionary(x => x.Key, x => x.Value!);

            return dictionary;
        }

        public VariableValue? GetPropertyValue(string property)
        {
            if (string.IsNullOrEmpty(property))
            {
                return null;
            }

            if (_requestSuppliedValues.TryGetValue(property, out var requestSuppliedValue))
            {
                return ResolveWithoutExpressionEvaluation(
                    property,
                    requestSuppliedValue,
                    _propertyValuesPersistentSource.IsCachedPropertySecure(property),
                    IsArrayProperty(property));
            }

            // Expression evaluation compiles and runs C#. It is applied only to values
            // whose content is administrator-curated: a request-supplied value, or a
            // curated value that interpolates one, would otherwise let anyone able to
            // submit a deployment request execute code inside the Monitor process.
            if (_requestSuppliedProperties.IsInfluenced(property, RawValueOf))
            {
                if (!TryGetTrustedRawValue(property, out var rawValue, out var isSecure, out var isArray))
                {
                    return null;
                }

                return ResolveWithoutExpressionEvaluation(property, rawValue, isSecure, isArray);
            }

            return GetTrustedOnlyPropertyValue(property);
        }

        private VariableValue? GetTrustedOnlyPropertyValue(string property)
        {
            if (string.IsNullOrEmpty(property))
            {
                return null;
            }

            var resolutionPath = _activeResolutionPath.Value!;
            if (!resolutionPath.Add(property))
            {
                _logger.LogError("Detected circular property reference during variable evaluation.");
                return null;
            }

            try
            {
                if (!TryGetTrustedRawValue(property, out var rawValue, out var isSecure, out var isArray))
                {
                    return null;
                }

                if (isArray)
                {
                    return ResolveArrayPropertyValue(rawValue!, isSecure, EvaluateTrustedElement);
                }

                if (isSecure)
                {
                    return rawValue;
                }

                var propertyValue = EvaluateTrustedPropertyValue(rawValue);
                if (propertyValue == null)
                {
                    return null;
                }

                var o = _expressionEvaluator.Evaluate(propertyValue.Value);
                return new VariableValue { Value = o, Type = o.GetType() };
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to evaluate property '{Property}': {ErrorMessage}",
                    SanitizeForLog(property),
                    SanitizeForLog(ex.Message));
                return null;
            }
            finally
            {
                resolutionPath.Remove(property);
            }
        }

        private VariableValue? ResolveWithoutExpressionEvaluation(
            string property,
            VariableValue? rawValue,
            bool isSecure,
            bool isArray)
        {
            var resolutionPath = _activeResolutionPath.Value!;
            if (!resolutionPath.Add(property))
            {
                _logger.LogError("Detected circular property reference during variable evaluation.");
                return null;
            }

            try
            {
                if (isArray)
                {
                    return ResolveArrayPropertyValue(rawValue!, isSecure, EvaluateUntrustedElement);
                }

                if (isSecure)
                {
                    return rawValue;
                }

                return EvaluatePropertyValue(rawValue);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to evaluate property '{Property}': {ErrorMessage}",
                    SanitizeForLog(property),
                    SanitizeForLog(ex.Message));
                return null;
            }
            finally
            {
                resolutionPath.Remove(property);
            }
        }

        private bool TryGetTrustedRawValue(
            string property,
            out VariableValue? rawValue,
            out bool isSecure,
            out bool isArray)
        {
            if (localProperties.TryGetValue(property, out var localValue))
            {
                rawValue = localValue;
                isSecure = _propertyValuesPersistentSource.IsCachedPropertySecure(property);
                isArray = IsArrayProperty(property);
                return true;
            }

            var repositoryValue = _propertyValuesPersistentSource.GetCachedPropertyValue(property);
            if (repositoryValue == null)
            {
                rawValue = null;
                isSecure = false;
                isArray = false;
                return false;
            }

            rawValue = new VariableValue { Value = repositoryValue.Value, Type = repositoryValue.Value.GetType() };
            isSecure = repositoryValue.Property?.Secure ?? false;
            isArray = repositoryValue.Property is { IsArray: true } || IsArrayProperty(property);
            return true;
        }

        private static string SanitizeForLog(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value
                .Replace("\r", string.Empty, StringComparison.Ordinal)
                .Replace("\n", string.Empty, StringComparison.Ordinal);
        }

        private bool IsArrayProperty(string property)
        {
            return _arrayProperties.ContainsKey(property)
                || _propertyValuesPersistentSource.IsCachedPropertyArray(property);
        }

        private static VariableValue ResolveArrayPropertyValue(
            VariableValue rawVariableValue,
            bool isSecure,
            Func<VariableValue, object> evaluateElement)
        {
            if (rawVariableValue.Value is string[] existingStringArray)
            {
                return new VariableValue { Value = existingStringArray, Type = typeof(string[]) };
            }

            var rawString = Convert.ToString(rawVariableValue.Value)!;
            if (TryParseJsonStringArray(rawString, out var parsedElements))
            {
                if (isSecure)
                {
                    return new VariableValue { Value = parsedElements, Type = typeof(string[]) };
                }

                var resolvedElements = new List<string>(parsedElements.Length);
                foreach (var element in parsedElements)
                {
                    var elementVar = new VariableValue { Value = element, Type = typeof(string) };
                    var elementObject = evaluateElement(elementVar);

                    if (elementObject is string[] nestedStrings)
                    {
                        resolvedElements.AddRange(nestedStrings);
                    }
                    else
                    {
                        resolvedElements.Add(Convert.ToString(elementObject)!);
                    }
                }

                var resolvedArray = resolvedElements.ToArray();
                return new VariableValue { Value = resolvedArray, Type = typeof(string[]) };
            }

            if (isSecure)
            {
                return new VariableValue { Value = new[] { rawString }, Type = typeof(string[]) };
            }

            var evaluatedObject = evaluateElement(rawVariableValue);
            if (evaluatedObject is string[] resolvedStringArray)
            {
                return new VariableValue { Value = resolvedStringArray, Type = typeof(string[]) };
            }

            var singleElement = new[] { Convert.ToString(evaluatedObject)! };
            return new VariableValue { Value = singleElement, Type = typeof(string[]) };
        }

        private object EvaluateTrustedElement(VariableValue element)
        {
            return _expressionEvaluator.Evaluate(EvaluateTrustedPropertyValue(element)!.Value);
        }

        private object EvaluateUntrustedElement(VariableValue element)
        {
            return EvaluatePropertyValue(element)!.Value;
        }

        private static bool TryParseJsonStringArray(string value, out string[] elements)
        {
            elements = Array.Empty<string>();
            if (!value.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                elements = JsonSerializer.Deserialize<string[]>(value)!;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public void SetPropertyValue(string property, VariableValue? value)
        {
            if (_requestSuppliedValues.ContainsKey(property))
            {
                _requestSuppliedValues[property] = value;
                return;
            }

            if (localProperties.TryAdd(property, value))
            {
                return;
            }

            localProperties[property] = value;
        }

        public void SetPropertyValue(string property, string value)
        {
            value ??= string.Empty;
            var variableValue = new VariableValue { Value = value, Type = value.GetType() };

            SetPropertyValue(property, variableValue);
        }

        public void SetRequestSuppliedPropertyValue(string property, string value)
        {
            // The mark is applied before the value is stored, so a concurrent reader can see
            // the property marked but not yet set, never set but not yet marked.
            _requestSuppliedProperties.Mark(property);
            value ??= string.Empty;
            var variableValue = new VariableValue { Value = value, Type = value.GetType() };
            localProperties.TryRemove(property, out _);
            _requestSuppliedValues[property] = variableValue;
        }

        /// <summary>
        /// The stored, uninterpolated string value of a property, or null when it holds no
        /// string or is not present. Supplied to the tracker so reference-following happens
        /// on raw values, before any interpolation or evaluation.
        /// </summary>
        private string? RawValueOf(string property)
        {
            if (_requestSuppliedValues.TryGetValue(property, out var requestStored) && requestStored?.Value is string reqRaw)
            {
                return reqRaw;
            }

            if (localProperties.TryGetValue(property, out var stored) && stored?.Value is string raw)
            {
                return raw;
            }

            return _propertyValuesPersistentSource.GetCachedPropertyValue(property)?.Value;
        }

        private VariableValue? EvaluatePropertyValue(VariableValue? value)
        {
            if (!(value?.Value is string s)) return value;

            if (!PropertiesLoaded())
            {
                LoadProperties();
            }

            return _propertyEvaluator.Evaluate(GetPropertyValue, s);
        }

        private VariableValue? EvaluateTrustedPropertyValue(VariableValue? value)
        {
            if (!(value?.Value is string s)) return value;

            if (!PropertiesLoaded())
            {
                LoadProperties();
            }

            return _propertyEvaluator.Evaluate(GetTrustedOnlyPropertyValue, s);
        }
    }
}