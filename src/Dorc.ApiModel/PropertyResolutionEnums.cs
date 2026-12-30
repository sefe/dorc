using System.Text.Json.Serialization;

namespace Dorc.ApiModel
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PropertyResolutionSource
    {
        Unresolved,
        RequestOverride,
        EnvironmentScope,
        AncestorEnvironmentScope,
        GlobalDefault,
        ConfigValue,
        BuiltInScopeOption,
        RuntimeOnly
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PropertyResolutionDiagnostic
    {
        Ok,
        FallbackToDefault,
        MissingInScope,
        RuntimeOnly,
        CircularReference,
        DepthLimitExceeded,
        BudgetExhausted,
        UnclosedToken,
        ExpressionDeferred,
        ExpressionBlockedByOverride,
        ExpressionCompileError,
        NonStringInConcatenation,
        ValueTruncated,
        ScopeResolutionError,
        Redacted
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum PropertyResolutionValueType
    {
        String,
        StringArray,
        Array,
        Int32,
        Int64,
        Double,
        Decimal,
        Number,
        Boolean,
        Char,
        Object,
        Null
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ScopeOptionDescriptorKind
    {
        BuiltIn,
        ComponentTag,
        RuntimeOnly,
        Placeholder,
        EnvironmentValue,
        Collision
    }
}
