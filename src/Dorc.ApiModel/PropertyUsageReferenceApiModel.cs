using System.Collections.Generic;

namespace Dorc.ApiModel
{
    public class PropertyUsageReferenceApiModel
    {
        public string PropertyName { get; set; } = string.Empty;
        public string Scope { get; set; } = "Default";
        public string PropertyValueFilter { get; set; } = string.Empty;
        public string RawValueSnippet { get; set; } = string.Empty;
        public bool IsSecure { get; set; }
        public bool IsUnparseable { get; set; }
    }

    public class PropertyUsageResponseApiModel
    {
        public List<PropertyUsageReferenceApiModel> Items { get; set; } = new List<PropertyUsageReferenceApiModel>();
        public bool IsComplete { get; set; } = true;
    }
}
