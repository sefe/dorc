using System.Collections.Concurrent;
using Dorc.ApiModel.MonitorRunnerApi;

namespace Dorc.Core.VariableResolution
{
    public class BundledRequestVariableResolver : IVariableResolver
    {
        private readonly IPropertyEvaluator _evaluator;
        private readonly IPropertyExpressionEvaluator _expressionEvaluator;

        private readonly ConcurrentDictionary<string, VariableValue?> localProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, VariableValue?> _requestSuppliedValues = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pinnedProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ThreadLocal<HashSet<string>> _activeResolutionPath =
            new(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        private readonly RequestSuppliedPropertyTracker _requestSuppliedProperties = new();
        private readonly IBundledRequestVariableLoader _bundledRequestVariableLoader;

        public BundledRequestVariableResolver(IBundledRequestVariableLoader bundledRequestVariableLoader,
            IPropertyExpressionEvaluator propertyExpressionEvaluator, IPropertyEvaluator propertyEvaluator)
        {
            _bundledRequestVariableLoader = bundledRequestVariableLoader;
            _evaluator = propertyEvaluator;
            _expressionEvaluator = propertyExpressionEvaluator;
        }

        public IDictionary<string, VariableValue> LoadProperties()
        {
            foreach (var existingKey in localProperties.Keys.Where(existingKey => !_pinnedProperties.ContainsKey(existingKey)).ToList())
            {
                localProperties.TryRemove(existingKey, out _);
            }

            foreach (var propertyValuePair in _bundledRequestVariableLoader.GetVariables()
                .Where(p => !_pinnedProperties.ContainsKey(p.PropertyName)
                    && !_requestSuppliedValues.ContainsKey(p.PropertyName)))
            {
                SetUnpinnedPropertyValue(propertyValuePair.PropertyName, propertyValuePair.PropertyValue);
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

        public void SetPropertyValue(string property, VariableValue? value)
        {
            _pinnedProperties[property] = 0;
            if (_requestSuppliedValues.ContainsKey(property))
            {
                _requestSuppliedValues[property] = value;
                return;
            }

            SetUnpinnedPropertyValue(property, value);
        }

        private void SetUnpinnedPropertyValue(string property, VariableValue? value)
        {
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

        private void SetUnpinnedPropertyValue(string property, string value)
        {
            value ??= string.Empty;
            var variableValue = new VariableValue { Value = value, Type = value.GetType() };

            SetUnpinnedPropertyValue(property, variableValue);
        }

        public void SetRequestSuppliedPropertyValue(string property, string value)
        {
            _requestSuppliedProperties.Mark(property);
            _pinnedProperties[property] = 0;
            value ??= string.Empty;
            var variableValue = new VariableValue { Value = value, Type = value.GetType() };
            localProperties.TryRemove(property, out _);
            _requestSuppliedValues[property] = variableValue;
        }

        public VariableValue? GetPropertyValue(string property)
        {
            if (string.IsNullOrEmpty(property))
            {
                return null;
            }

            var resolutionPath = _activeResolutionPath.Value!;
            if (!resolutionPath.Add(property))
            {
                return null;
            }

            try
            {
                if (_requestSuppliedValues.TryGetValue(property, out var requestSuppliedValue))
                {
                    return EvaluatePropertyValue(requestSuppliedValue);
                }

                if (!localProperties.TryGetValue(property, out var localProperty))
                {
                    return null;
                }

                // As in VariableResolver: expression evaluation compiles and runs C#, so it is
                // applied only where no request-supplied text can reach the evaluated string.
                if (_requestSuppliedProperties.IsInfluenced(property, RawValueOf))
                {
                    return EvaluatePropertyValue(localProperty);
                }

                var propertyValue = EvaluateTrustedPropertyValue(localProperty);
                var o = _expressionEvaluator.Evaluate(propertyValue!.Value);
                return new VariableValue { Value = o, Type = o.GetType() };
            }
            finally
            {
                resolutionPath.Remove(property);
            }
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

        private string? RawValueOf(string property)
        {
            if (_requestSuppliedValues.TryGetValue(property, out var requestStored) && requestStored?.Value is string reqRaw)
            {
                return reqRaw;
            }

            return localProperties.TryGetValue(property, out var stored) && stored?.Value is string raw
                ? raw
                : null;
        }

        private VariableValue? EvaluatePropertyValue(VariableValue? value)
        {
            if (!(value?.Value is string s)) return value;

            return _evaluator.Evaluate(this, s);
        }

        private VariableValue? EvaluateTrustedPropertyValue(VariableValue? value)
        {
            if (!(value?.Value is string s)) return value;

            var trustedResolver = new TrustedOnlyVariableResolver(
                localProperties,
                _evaluator,
                _expressionEvaluator,
                _activeResolutionPath);
            return _evaluator.Evaluate(trustedResolver, s);
        }

        private sealed class TrustedOnlyVariableResolver : IVariableResolver
        {
            private readonly ConcurrentDictionary<string, VariableValue?> _localProperties;
            private readonly IPropertyEvaluator _evaluator;
            private readonly IPropertyExpressionEvaluator _expressionEvaluator;
            private readonly ThreadLocal<HashSet<string>> _activeResolutionPath;

            public TrustedOnlyVariableResolver(
                ConcurrentDictionary<string, VariableValue?> localProperties,
                IPropertyEvaluator evaluator,
                IPropertyExpressionEvaluator expressionEvaluator,
                ThreadLocal<HashSet<string>> activeResolutionPath)
            {
                _localProperties = localProperties;
                _evaluator = evaluator;
                _expressionEvaluator = expressionEvaluator;
                _activeResolutionPath = activeResolutionPath;
            }

            public VariableValue? GetPropertyValue(string property)
            {
                if (string.IsNullOrEmpty(property))
                {
                    return null;
                }

                var resolutionPath = _activeResolutionPath.Value!;
                if (!resolutionPath.Add(property))
                {
                    return null;
                }

                try
                {
                    if (!_localProperties.TryGetValue(property, out var localProperty))
                    {
                        return null;
                    }

                    var evaluated = localProperty?.Value is string s
                        ? _evaluator.Evaluate(this, s)
                        : localProperty;
                    if (evaluated == null)
                    {
                        return null;
                    }

                    var o = _expressionEvaluator.Evaluate(evaluated.Value);
                    return new VariableValue { Value = o, Type = o.GetType() };
                }
                finally
                {
                    resolutionPath.Remove(property);
                }
            }

            public bool PropertiesLoaded() => true;

            public IDictionary<string, VariableValue> LoadProperties() => new Dictionary<string, VariableValue>();

            public IDictionary<string, VariableValue> LocalProperties() => new Dictionary<string, VariableValue>();

            public void SetPropertyValue(string property, VariableValue? value) => throw new NotSupportedException();

            public void SetPropertyValue(string property, string value) => throw new NotSupportedException();

            public void SetRequestSuppliedPropertyValue(string property, string value) => throw new NotSupportedException();
        }
    }
}
