namespace Dorc.ApiModel
{
    public class ScopeOptionDescriptorApiModel
    {
        public string TokenName { get; set; } = string.Empty;
        public string ValueOption { get; set; } = string.Empty;
        public ScopeOptionDescriptorKind Kind { get; set; } = ScopeOptionDescriptorKind.BuiltIn;
        public string Category { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public object SampleValue { get; set; }
        public bool HasCollision { get; set; }
        public string CollisionDiagnostic { get; set; }
    }
}
