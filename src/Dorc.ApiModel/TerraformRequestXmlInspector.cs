using System;
using System.Collections.Generic;
using System.Xml;
using System.Xml.Linq;

namespace Dorc.ApiModel
{
    public static class TerraformRequestXmlInspector
    {
        public static bool IsDestroyRequestXml(string requestDetailsXml)
        {
            var properties = TryReadRequestProperties(requestDetailsXml);
            for (var i = 0; i < properties.Count; i++)
            {
                var pair = properties[i];
                if ((string.Equals(pair.Key, TerraformDestroyOperationConstants.PropertyName, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(pair.Value, TerraformDestroyOperationConstants.DestroyValue, StringComparison.OrdinalIgnoreCase))
                    || (string.Equals(pair.Key, TerraformDestroyOperationConstants.IsDestroyPropertyName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase))
                    || (string.Equals(pair.Key, TerraformDestroyOperationConstants.EphemeralOperationPropertyName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(pair.Value, TerraformDestroyOperationConstants.EphemeralOperationDestroyValue, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasExactPropertyValue(string requestDetailsXml, string propertyName, string expectedValue)
        {
            if (string.IsNullOrWhiteSpace(propertyName) || string.IsNullOrWhiteSpace(expectedValue))
            {
                return false;
            }

            var properties = TryReadRequestProperties(requestDetailsXml);
            for (var i = 0; i < properties.Count; i++)
            {
                var pair = properties[i];
                if (string.Equals(pair.Key, propertyName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pair.Value?.Trim(), expectedValue, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool HasLifecycleTargetStatePropertyXml(string requestDetailsXml)
        {
            var properties = TryReadRequestProperties(requestDetailsXml);
            for (var i = 0; i < properties.Count; i++)
            {
                var name = properties[i].Key;
                if (string.Equals(name, TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, TerraformDestroyOperationConstants.RunValidationRequestPropertyName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsDeferredValidationProvisioningRequestXml(string requestDetailsXml)
        {
            var properties = TryReadRequestProperties(requestDetailsXml);
            for (var i = 0; i < properties.Count; i++)
            {
                var pair = properties[i];
                if (string.Equals(pair.Key, TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(pair.Key, TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(pair.Value, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsValidationOnlyRequestXml(string requestDetailsXml)
        {
            var properties = TryReadRequestProperties(requestDetailsXml);
            for (var i = 0; i < properties.Count; i++)
            {
                var pair = properties[i];
                if (string.Equals(pair.Key, TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(pair.Key, TerraformDestroyOperationConstants.RunValidationRequestPropertyName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(pair.Value, "true", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private static IReadOnlyList<KeyValuePair<string, string>> TryReadRequestProperties(string requestDetailsXml)
        {
            if (string.IsNullOrWhiteSpace(requestDetailsXml))
            {
                return Array.Empty<KeyValuePair<string, string>>();
            }

            try
            {
                var doc = XDocument.Parse(requestDetailsXml);
                var result = new List<KeyValuePair<string, string>>();
                foreach (var pair in doc.Descendants("PropertyPair"))
                {
                    var name = pair.Element("Name")?.Value;
                    if (!string.IsNullOrEmpty(name))
                    {
                        result.Add(new KeyValuePair<string, string>(name, pair.Element("Value")?.Value));
                    }
                }

                return result;
            }
            catch (XmlException)
            {
                return Array.Empty<KeyValuePair<string, string>>();
            }
        }
    }
}
