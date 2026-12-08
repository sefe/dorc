using System.Text.Json;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.PersistentData.Model;

namespace Dorc.Monitor.Terraform;

internal static class TerraformCatalogRequestSnapshot
{
    internal static IDictionary<string, VariableValue> Apply(
        ComponentApiModel component,
        IDictionary<string, VariableValue> inherited,
        string? requestDetails,
        CatalogRequestInputs? snapshot,
        IEnumerable<RequestProperty>? fallbackRequestProperties = null,
        string? receiptEffectiveInputsJson = null)
    {
        if (snapshot is not null)
        {
            if (snapshot.ComponentId != component.ComponentId)
                throw new InvalidOperationException("Catalog input snapshot belongs to another component.");
            component.ComponentType = ComponentType.Terraform;
            component.TerraformSourceType = TerraformSourceType.Catalog;
            component.TerraformTemplateName = snapshot.TemplateName;
            component.TerraformTemplateVersion = snapshot.TemplateVersion;
        }

        var properties = new Dictionary<string, VariableValue>(inherited, StringComparer.Ordinal);
        var explicitNames = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(requestDetails))
        {
            foreach (var prop in new DeploymentRequestDetailSerializer().Deserialize(requestDetails).Properties)
                ApplyRequestProperty(component.ComponentName, prop.Name, prop.Value, properties, explicitNames, setUnqualifiedValue: false, markExplicit: fallbackRequestProperties is null);
        }

        if (fallbackRequestProperties is not null)
        {
            foreach (var prop in fallbackRequestProperties)
                ApplyRequestProperty(component.ComponentName, prop.PropertyName, prop.PropertyValue, properties, explicitNames, setUnqualifiedValue: true, markExplicit: true);
        }

        if (snapshot is not null)
        {
            foreach (var input in JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot.InputsJson)!)
                if (!explicitNames.Contains(input.Key))
                    properties[input.Key] = new VariableValue { Value = input.Value, Type = typeof(string) };
        }

        // Apply the receipt's resolved non-sensitive values last so they win over
        // unresolved placeholder strings in request properties (e.g. $ApplicationCode$_db).
        if (!string.IsNullOrWhiteSpace(receiptEffectiveInputsJson))
        {
            var effectiveInputs = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(receiptEffectiveInputsJson);
            if (effectiveInputs is not null)
            {
                foreach (var input in effectiveInputs)
                {
                    if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(input.Key))
                        continue;

                    if (input.Value.ValueKind == JsonValueKind.String)
                    {
                        properties[input.Key] = new VariableValue { Value = input.Value.GetString() ?? string.Empty, Type = typeof(string) };
                    }
                    else if (input.Value.ValueKind == JsonValueKind.Array)
                    {
                        var items = input.Value.EnumerateArray()
                            .Select(e => e.ValueKind == JsonValueKind.String
                                ? e.GetString() ?? string.Empty
                                : e.GetRawText())
                            .ToArray();
                        properties[input.Key] = new VariableValue { Value = items, Type = typeof(string[]) };
                    }
                }
            }
        }

        return properties;
    }

    internal static string? CaptureEffectiveNonSensitiveInputsJson(
        IDictionary<string, VariableValue> properties,
        IEnumerable<string>? sensitivePropertyNames,
        IEnumerable<string>? allowedNonSensitiveParameterNames)
    {
        if (allowedNonSensitiveParameterNames is null)
        {
            return null;
        }

        var allowed = new HashSet<string>(allowedNonSensitiveParameterNames, StringComparer.Ordinal);
        var sensitive = new HashSet<string>(sensitivePropertyNames ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var captured = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var kvp in properties)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) ||
                !allowed.Contains(kvp.Key) ||
                TerraformDestroyOperationConstants.IsReservedLifecycleProperty(kvp.Key) ||
                sensitive.Contains(kvp.Key))
            {
                continue;
            }

            if (kvp.Value?.Value is string stringValue)
            {
                captured[kvp.Key] = stringValue;
            }
            else if (kvp.Value?.Value is bool or int or long or double or decimal)
            {
                captured[kvp.Key] = Convert.ToString(kvp.Value.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            }
            else if (kvp.Value?.Value is string[] stringArray)
            {
                captured[kvp.Key] = stringArray;
            }
            else if (kvp.Value?.Value is IEnumerable<string> stringEnumerable)
            {
                captured[kvp.Key] = stringEnumerable.ToArray();
            }
        }

        return captured.Count > 0 ? JsonSerializer.Serialize(captured) : null;
    }

    private static void ApplyRequestProperty(
        string? componentName,
        string propertyName,
        string propertyValue,
        IDictionary<string, VariableValue> properties,
        ISet<string> explicitNames,
        bool setUnqualifiedValue,
        bool markExplicit)
    {
        if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(propertyName))
            return;

        var colonIndex = propertyName.LastIndexOf(':');
        if (colonIndex >= 0)
        {
            var targetComponent = propertyName[..colonIndex];
            var paramName = propertyName[(colonIndex + 1)..];
            if (string.Equals(targetComponent, componentName, StringComparison.OrdinalIgnoreCase))
            {
                properties[paramName] = new VariableValue { Value = propertyValue, Type = typeof(string) };
                if (markExplicit)
                    explicitNames.Add(paramName);
            }
            return;
        }

        if (setUnqualifiedValue)
            properties[propertyName] = new VariableValue { Value = propertyValue, Type = typeof(string) };
        if (markExplicit)
            explicitNames.Add(propertyName);
    }
}
