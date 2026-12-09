using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.PersistentData.Security;

namespace Dorc.Core.VariableResolution
{
    public class BundledRequestVariableResolver : IVariableResolver
    {
        private readonly IPropertyEvaluator _evaluator;
        private readonly IPropertyExpressionEvaluator _expressionEvaluator;

        private readonly ConcurrentDictionary<string, VariableValue?> localProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> _pinnedProperties = new(StringComparer.OrdinalIgnoreCase);
        private readonly ThreadLocal<HashSet<string>> _activeResolutionPath =
            new(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        private readonly RequestSuppliedPropertyTracker _requestSuppliedProperties = new();
        private readonly IBundledRequestVariableLoader _bundledRequestVariableLoader;
        private readonly IScriptScopeConfigValues? _scriptScopeConfigValues;

        public BundledRequestVariableResolver(
            IBundledRequestVariableLoader bundledRequestVariableLoader,
            IPropertyExpressionEvaluator propertyExpressionEvaluator,
            IPropertyEvaluator propertyEvaluator)
            : this(bundledRequestVariableLoader, propertyExpressionEvaluator, propertyEvaluator, null)
        {
        }

        public BundledRequestVariableResolver(
            IBundledRequestVariableLoader bundledRequestVariableLoader,
            IPropertyExpressionEvaluator propertyExpressionEvaluator,
            IPropertyEvaluator propertyEvaluator,
            IScriptScopeConfigValues? scriptScopeConfigValues)
        {
            _bundledRequestVariableLoader = bundledRequestVariableLoader;
            _evaluator = propertyEvaluator;
            _expressionEvaluator = propertyExpressionEvaluator;
            _scriptScopeConfigValues = scriptScopeConfigValues;
        }

        private bool IsWithheld(string? property) =>
            _scriptScopeConfigValues != null && _scriptScopeConfigValues.IsWithheld(property);

        public IDictionary<string, VariableValue> LoadProperties()
        {
            foreach (var existingKey in localProperties.Keys.Where(existingKey => !_pinnedProperties.ContainsKey(existingKey)).ToList())
            {
                localProperties.TryRemove(existingKey, out _);
            }

            foreach (var propertyValuePair in _bundledRequestVariableLoader.GetVariables().Where(p => !_pinnedProperties.ContainsKey(p.PropertyName)))
            {
                if (IsWithheld(propertyValuePair.PropertyName))
                {
                    continue;
                }

                SetUnpinnedPropertyValue(propertyValuePair.PropertyName, propertyValuePair.PropertyValue);
            }

            try
            {
                var dictionary = localProperties.Keys.AsParallel()
                    .Where(x => !IsWithheld(x))
                    .Select(x => new { Key = x, Value = GetPropertyValue(x) })
                    .Where(x => x.Value != null)
                    .ToDictionary(x => x.Key, x => x.Value!);

                return dictionary;
            }
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.OfType<PropertyExpressionEvaluationException>().FirstOrDefault() is { } evaluationException)
            {
                ExceptionDispatchInfo.Capture(evaluationException).Throw();
                throw;
            }
        }

        public void SetPropertyValue(string property, VariableValue? value)
        {
            if (IsWithheld(property))
            {
                return;
            }

            _pinnedProperties[property] = 0;
            SetUnpinnedPropertyValue(property, value);
        }

        private void SetUnpinnedPropertyValue(string property, VariableValue? value)
        {
            if (IsWithheld(property))
            {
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
            if (IsWithheld(property))
            {
                return;
            }

            _pinnedProperties[property] = 0;
            SetUnpinnedPropertyValue(property, value);
        }

        private void SetUnpinnedPropertyValue(string property, string value)
        {
            if (IsWithheld(property))
            {
                return;
            }

            value ??= string.Empty;
            var variableValue = new VariableValue { Value = value, Type = value.GetType() };

            SetUnpinnedPropertyValue(property, variableValue);
        }

        public void SetRequestSuppliedPropertyValue(string property, string value)
        {
            if (IsWithheld(property))
            {
                return;
            }

            _requestSuppliedProperties.Mark(property);
            SetPropertyValue(property, value);
        }

        public VariableValue? GetPropertyValue(string property)
        {
            if (string.IsNullOrEmpty(property) || IsWithheld(property))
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
                VariableValue? propertyValue;
                if (localProperties.TryGetValue(property, out var localProperty))
                {
                    propertyValue = EvaluatePropertyValue(localProperty);
                }
                else
                {
                    return null;
                }

                if (propertyValue?.Value == null)
                {
                    return propertyValue;
                }

                // As in VariableResolver: expression evaluation is applied only to
                // administrator-curated values, where no request-supplied text can reach the
                // evaluated string.
                if (_requestSuppliedProperties.IsInfluenced(property, RawValueOf))
                {
                    return propertyValue;
                }

                var o = _expressionEvaluator.Evaluate(propertyValue.Value);
                return new VariableValue { Value = o, Type = o.GetType() };
            }
            finally
            {
                resolutionPath.Remove(property);
            }
        }

        public bool PropertiesLoaded()
        {
            return localProperties.Any();
        }

        public IDictionary<string, VariableValue> LocalProperties()
        {
            try
            {
                return localProperties.Keys.AsParallel()
                    .Where(x => !IsWithheld(x))
                    .Select(x => new { Key = x, Value = GetPropertyValue(x) })
                    .Where(x => x.Value != null)
                    .ToDictionary(x => x.Key, x => x.Value!);
            }
            catch (AggregateException ex) when (ex.Flatten().InnerExceptions.OfType<PropertyExpressionEvaluationException>().FirstOrDefault() is { } evaluationException)
            {
                ExceptionDispatchInfo.Capture(evaluationException).Throw();
                throw;
            }
        }

        private string? RawValueOf(string property)
        {
            return localProperties.TryGetValue(property, out var stored) && stored?.Value is string raw
                ? raw
                : null;
        }

        private VariableValue? EvaluatePropertyValue(VariableValue? value)
        {
            if (!(value?.Value is string s)) return value;

            return _evaluator.Evaluate(this, s);
        }
    }
}
