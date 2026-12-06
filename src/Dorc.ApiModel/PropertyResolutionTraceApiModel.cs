using System.Collections.Generic;

namespace Dorc.ApiModel
{
    public class PropertyResolutionTraceApiModel
    {
        public string PropertyName { get; set; } = string.Empty;
        public string RawValue { get; set; }
        public string ResolvedValueJson { get; set; }
        public PropertyResolutionValueType ValueType { get; set; } = PropertyResolutionValueType.String;
        public PropertyResolutionSource Source { get; set; } = PropertyResolutionSource.Unresolved;
        public string ScopeName { get; set; }
        public List<string> ResolutionChain { get; set; } = new List<string>();
        public bool IsSecure { get; set; }
        public bool IsPlaceholder { get; set; }
        public PropertyResolutionDiagnostic Diagnostic { get; set; } = PropertyResolutionDiagnostic.Ok;
        public string ScopeResolutionError { get; set; }
    }
}
