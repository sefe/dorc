using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Dorc.ApiModel
{
    public static class TerraformDestroyOperationConstants
    {
        public const string PropertyName = "TerraformOperation";
        public const string DestroyValue = "Destroy";
        public const string IsDestroyPropertyName = "IsDestroy";
        public const string IsEphemeralPropertyName = "DOrcIsEphemeral";
        public const string StateStorageAccountPropertyName = "TerraformStateStorageAccount";
        public const string StateContainerNamePropertyName = "TerraformStateContainerName";
        public const string StateKeyPropertyName = "TerraformStateKey";
        public const string DeleteEnvironmentOnSuccessPropertyName = "DeleteEnvironmentOnTeardown";
        public const string DeferredValidationComponentsPropertyName = "DeferredValidationComponents";
        public const string DeferredValidationBuildNumPropertyName = "DeferredValidationBuildNum";
        public const string DeferredValidationBuildUrlPropertyName = "DeferredValidationBuildUrl";
        public const string EphemeralTargetStatePropertyName = "EphemeralTargetState";
        public const string DestroyOrderPreReversedPropertyName = "DOrcDestroyOrderPreReversed";
        public const string DestroyBatchCountPropertyName = "DOrcDestroyBatchCount";
        public const string DestroyBatchCorrelationPropertyName = "DOrcDestroyBatchCorrelationId";
        public const string SiblingDestroyRequestIdsPropertyName = "DOrcSiblingDestroyRequestIds";
        public const string DestroyComponentIdsPropertyName = "DOrcDestroyComponentIds";
        public const string EphemeralEnvironmentIdPropertyName = "EphemeralEnvironmentId";
        public const string RunValidationRequestPropertyName = "RunValidationRequest";
        public const string InheritedSharedHostNamesPropertyName = "DOrcInheritedSharedHostNames";
        public const string ValidationParentRequestIdPropertyName = "DOrcValidationParentRequestId";
        public const string ValidationParentAttemptKeyPropertyName = "DOrcValidationParentAttemptKey";
        public const string TeardownPolicyPropertyName = "TeardownPolicy";
        public const string TeardownPolicyKeepRecordValue = "KeepRecord";
        public const string EphemeralOperationPropertyName = "DOrcEphemeralOperation";
        public const string EphemeralOperationProvisionValue = "provision";
        public const string EphemeralOperationDestroyValue = "destroy";
        public const string EphemeralEnvironmentNamePropertyName = "DOrcEphemeralEnvironmentName";
        public const string EphemeralEnvironmentSlugPropertyName = "DOrcEphemeralEnvironmentSlug";
        public const string EphemeralEnvironmentTierPropertyName = "DOrcEphemeralEnvironmentTier";
        public const string EphemeralBaseEnvironmentNamePropertyName = "DOrcEphemeralBaseEnvironmentName";
        public const string EphemeralExpiresAtUtcPropertyName = "DOrcEphemeralExpiresAtUtc";

        private static readonly HashSet<string> ReservedLifecyclePropertySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            PropertyName,
            IsDestroyPropertyName,
            IsEphemeralPropertyName,
            StateStorageAccountPropertyName,
            StateContainerNamePropertyName,
            StateKeyPropertyName,
            DeleteEnvironmentOnSuccessPropertyName,
            DeferredValidationComponentsPropertyName,
            DeferredValidationBuildNumPropertyName,
            DeferredValidationBuildUrlPropertyName,
            EphemeralTargetStatePropertyName,
            DestroyOrderPreReversedPropertyName,
            DestroyBatchCountPropertyName,
            DestroyBatchCorrelationPropertyName,
            SiblingDestroyRequestIdsPropertyName,
            DestroyComponentIdsPropertyName,
            EphemeralEnvironmentIdPropertyName,
            RunValidationRequestPropertyName,
            InheritedSharedHostNamesPropertyName,
            ValidationParentRequestIdPropertyName,
            ValidationParentAttemptKeyPropertyName,
            EphemeralOperationPropertyName,
            EphemeralEnvironmentNamePropertyName,
            EphemeralEnvironmentSlugPropertyName,
            EphemeralEnvironmentTierPropertyName,
            EphemeralBaseEnvironmentNamePropertyName,
            EphemeralExpiresAtUtcPropertyName
        };

        public static readonly IReadOnlyCollection<string> ReservedLifecycleProperties = ReservedLifecyclePropertySet;

        public static bool IsReservedLifecycleProperty(string propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName))
                return false;
            var trimmed = propertyName.Trim();
            var colonIdx = trimmed.LastIndexOf(':');
            var bare = colonIdx >= 0 ? trimmed.Substring(colonIdx + 1).Trim() : trimmed;
            return ReservedLifecyclePropertySet.Contains(bare);
        }
    }

    public static class EphemeralEnvironmentPolicy
    {
        public const int MinTtlMinutes = 1;
        public const int DefaultTtlMinutes = 240;
        public const int MaxTtlMinutes = 1440;
        public const int AbsoluteMaxTtlMinutes = 10080;

        private static readonly HashSet<string> BlockedProductionTierSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pr",
            "dr",
            "prd",
            "live",
            "prod",
            "production"
        };

        private static readonly HashSet<string> MultiTenantHostNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "traveler-unstable-dev",
            "traveler-non-prod"
        };

        private static readonly HashSet<string> LoopbackHostSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1",
            "::1",
            ".",
            "(local)"
        };

        public static readonly IReadOnlyCollection<string> BlockedProductionTiers = BlockedProductionTierSet;
        public static readonly IReadOnlyCollection<string> MultiTenantHostNames = MultiTenantHostNameSet;

        public static bool IsBlockedProductionTier(string tier) =>
            !string.IsNullOrWhiteSpace(tier) && BlockedProductionTierSet.Contains(tier.Trim());

        public static bool IsMultiTenantHostName(string hostName) =>
            !string.IsNullOrWhiteSpace(hostName) && MultiTenantHostNameSet.Contains(hostName.Trim());

        public static string FormatSlug(string environmentName)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
                return "ephemeral";

            var normalizedInput = environmentName.Trim().ToLowerInvariant();
            var sb = new StringBuilder(normalizedInput.Length);
            var previousWasDash = false;
            for (var i = 0; i < normalizedInput.Length; i++)
            {
                var ch = normalizedInput[i];
                var isAsciiAlphaNum = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
                if (isAsciiAlphaNum)
                {
                    sb.Append(ch);
                    previousWasDash = false;
                }
                else if (sb.Length > 0 && !previousWasDash)
                {
                    sb.Append('-');
                    previousWasDash = true;
                }
            }

            var collapsed = sb.ToString().Trim('-');
            if (collapsed.Length == 0)
                return "ephemeral";

            if (collapsed.Length <= 48)
                return collapsed;

            var prefix = collapsed.Substring(0, 41).TrimEnd('-');
            if (prefix.Length == 0)
                prefix = "e";

            return prefix + "-" + ComputeShortSha256Hex(normalizedInput);
        }

        public static string NormalizeHostIdentity(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var candidate = ExtractHostBeforePath(raw.Trim());
            candidate = StripSqlInstanceAndPort(candidate);
            candidate = StripHostPortOrBrackets(candidate).Trim();
            if (candidate.Length > 1)
                candidate = candidate.TrimEnd('.');

            return candidate.ToLowerInvariant();
        }

        public static bool IsLoopbackHost(string host)
        {
            var normalized = NormalizeHostIdentity(host);
            return normalized.Length > 0 && LoopbackHostSet.Contains(normalized);
        }

        public static bool MatchesInheritedSharedHost(string candidateValue, IReadOnlyCollection<string> sharedHosts)
        {
            if (string.IsNullOrWhiteSpace(candidateValue) || sharedHosts == null || sharedHosts.Count == 0)
                return false;

            var normalizedShared = new List<string>(sharedHosts.Count);
            foreach (var shared in sharedHosts)
            {
                var norm = NormalizeHostIdentity(shared);
                if (norm.Length > 0)
                    normalizedShared.Add(norm);
            }

            if (normalizedShared.Count == 0)
                return false;

            var tokens = candidateValue.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var candidateHost = NormalizeHostIdentity(token);
                if (candidateHost.Length == 0)
                    continue;

                foreach (var sharedHost in normalizedShared)
                {
                    if (HostIdentitiesMatch(candidateHost, sharedHost))
                        return true;
                }
            }

            return false;
        }

        private static string ComputeShortSha256Hex(string input)
        {
            using (var sha256 = SHA256.Create())
            {
                var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input));
                return string.Concat(
                    bytes[0].ToString("x2", CultureInfo.InvariantCulture),
                    bytes[1].ToString("x2", CultureInfo.InvariantCulture),
                    bytes[2].ToString("x2", CultureInfo.InvariantCulture));
            }
        }

        private static string ExtractHostBeforePath(string candidate)
        {
            if (candidate.IndexOf("://", StringComparison.Ordinal) >= 0 &&
                Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }

            if (candidate.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
                candidate = candidate.Substring(4).Trim();

            var slashIdx = candidate.IndexOf('/');
            if (slashIdx >= 0)
                candidate = candidate.Substring(0, slashIdx);

            var queryIdx = candidate.IndexOf('?');
            if (queryIdx >= 0)
                candidate = candidate.Substring(0, queryIdx);

            return candidate;
        }

        private static string StripSqlInstanceAndPort(string candidate)
        {
            var backslashIdx = candidate.IndexOf('\\');
            if (backslashIdx >= 0)
                candidate = candidate.Substring(0, backslashIdx);

            var commaIdx = candidate.IndexOf(',');
            if (commaIdx >= 0)
                candidate = candidate.Substring(0, commaIdx);

            return candidate;
        }

        private static string StripHostPortOrBrackets(string candidate)
        {
            if (candidate.StartsWith("[", StringComparison.Ordinal))
            {
                var closeBracket = candidate.IndexOf(']');
                return closeBracket > 1 ? candidate.Substring(1, closeBracket - 1) : candidate;
            }

            var firstColon = candidate.IndexOf(':');
            var lastColon = candidate.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
                return candidate.Substring(0, firstColon);

            return candidate;
        }

        private static bool HostIdentitiesMatch(string candidateHost, string sharedHost)
        {
            if (string.Equals(candidateHost, sharedHost, StringComparison.OrdinalIgnoreCase))
                return true;

            if (IPAddress.TryParse(candidateHost, out _) || IPAddress.TryParse(sharedHost, out _))
                return false;

            var candidateDot = candidateHost.IndexOf('.');
            var sharedDot = sharedHost.IndexOf('.');
            if ((candidateDot >= 0) == (sharedDot >= 0))
                return false;

            var candidateShort = candidateDot >= 0 ? candidateHost.Substring(0, candidateDot) : candidateHost;
            var sharedShort = sharedDot >= 0 ? sharedHost.Substring(0, sharedDot) : sharedHost;
            return candidateShort.Length > 0 &&
                string.Equals(candidateShort, sharedShort, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class EphemeralTeardownSentinels
    {
        public static readonly DateTime RetainMetadataExpiryUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static readonly DateTime DeleteMetadataExpiryUtc = RetainMetadataExpiryUtc.AddSeconds(1);
        public static readonly DateTime RetainWithForceDeleteNoComponentsExpiryUtc = RetainMetadataExpiryUtc.AddSeconds(2);

        public static bool IsDeferredTeardownSentinel(DateTime? expiresAtUtc) =>
            expiresAtUtc.HasValue && expiresAtUtc.Value <= RetainWithForceDeleteNoComponentsExpiryUtc;

        public static bool ShouldRetainMetadataForDeferredTeardown(DateTime? expiresAtUtc) =>
            expiresAtUtc.HasValue
            && (expiresAtUtc.Value == RetainMetadataExpiryUtc
                || expiresAtUtc.Value == RetainWithForceDeleteNoComponentsExpiryUtc);

        public static bool ShouldForceDeleteOnNoComponentsForDeferredTeardown(DateTime? expiresAtUtc) =>
            expiresAtUtc.HasValue && expiresAtUtc.Value == RetainWithForceDeleteNoComponentsExpiryUtc;

        public static DateTime GetDeferredTeardownSentinel(bool retainMetadata, bool forceDeleteOnNoComponents) =>
            !retainMetadata
                ? DeleteMetadataExpiryUtc
                : (forceDeleteOnNoComponents ? RetainWithForceDeleteNoComponentsExpiryUtc : RetainMetadataExpiryUtc);
    }

    public static class EphemeralEnvironmentStates
    {
        public const string Provisioning = "Provisioning";
        public const string Ready = "Ready";
        public const string Testing = "Testing";
        public const string TearingDown = "TearingDown";
        public const string TornDown = "TornDown";
        public const string TeardownFailed = "TeardownFailed";
        public const string ProvisionFailed = "ProvisionFailed";
        public const string ValidationFailed = "ValidationFailed";

        public static readonly IReadOnlyList<string> All = new[]
        {
            Provisioning,
            Ready,
            Testing,
            TearingDown,
            TornDown,
            TeardownFailed,
            ProvisionFailed,
            ValidationFailed
        };

        public static bool IsValid(string state)
        {
            return state == Provisioning
                || state == Ready
                || state == Testing
                || state == TearingDown
                || state == TornDown
                || state == TeardownFailed
                || state == ProvisionFailed
                || state == ValidationFailed;
        }
    }

    public class EphemeralEnvironmentProvisionRequestApiModel
    {
        public int ProjectId { get; set; }
        public int? TemplateId { get; set; }
        public string EnvironmentName { get; set; }
        public string EnvironmentTier { get; set; }
        public int? TtlMinutes { get; set; }
        public int? BaseEnvironmentId { get; set; }
        public Dictionary<string, string> ParameterOverrides { get; set; } = new Dictionary<string, string>();
        public bool RunValidationComponents { get; set; }
        public string BuildNum { get; set; }
        public string BuildUrl { get; set; }
        public string BuildText { get; set; }
    }

    public class EphemeralEnvironmentProvisionResponseApiModel
    {
        public EnvironmentApiModel Environment { get; set; }
        public List<int> ProvisionRequestIds { get; set; } = new List<int>();
        public List<int> ValidationRequestIds { get; set; } = new List<int>();
        public Dictionary<string, Dictionary<string, string>> SeededComponentInputs { get; set; } = new Dictionary<string, Dictionary<string, string>>();
    }

    public class EphemeralEnvironmentTeardownRequestApiModel
    {
        public string Reason { get; set; }
        public bool ForceDeleteMetadataOnNoComponents { get; set; }
        public bool RetainMetadataAfterTeardown { get; set; }
    }

    public class EphemeralEnvironmentTeardownResponseApiModel
    {
        public string EnvironmentName { get; set; }
        public string EphemeralState { get; set; }
        public List<int> CancelledRequestIds { get; set; } = new List<int>();
        public int? DestroyRequestId { get; set; }
        public List<int> DestroyRequestIds { get; set; } = new List<int>();
        public bool EnvironmentDeleted { get; set; }
    }

    public class EphemeralEnvironmentExtendTtlRequestApiModel
    {
        public int? AdditionalMinutes { get; set; }
        public DateTime? NewExpiresAtUtc { get; set; }
    }

    public class EphemeralEnvironmentTierPreviewRequestApiModel
    {
        public int ProjectId { get; set; }
        public int? TemplateId { get; set; }
        public string EnvironmentName { get; set; }
        public string EnvironmentTier { get; set; }
        public int? BaseEnvironmentId { get; set; }
        public Dictionary<string, string> ParameterOverrides { get; set; } = new Dictionary<string, string>();
    }

    public class EphemeralEnvironmentTierPreviewResponseApiModel
    {
        public string EnvironmentTier { get; set; }
        public bool IsEphemeral { get; set; }
        public List<EphemeralComponentParameterPreviewApiModel> ComponentPreviews { get; set; } = new List<EphemeralComponentParameterPreviewApiModel>();
    }

    public class EphemeralComponentParameterPreviewApiModel
    {
        public int ComponentId { get; set; }
        public string ComponentName { get; set; }
        public string TemplateName { get; set; }
        public bool IsSharedService { get; set; }
        public Dictionary<string, string> ResolvedParameters { get; set; } = new Dictionary<string, string>();
        public Dictionary<string, string> ForcedInvariants { get; set; } = new Dictionary<string, string>();
    }

    public class EnvironmentBlueprintDefinitionApiModel
    {
        public string SchemaVersion { get; set; } = "1.0";
        public string ProjectName { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string DefaultTier { get; set; } = "ephemeral";
        public string BaseEnvironmentName { get; set; }
        public int DefaultTtlMinutes { get; set; } = EphemeralEnvironmentPolicy.DefaultTtlMinutes;
        public int MaxTtlMinutes { get; set; } = EphemeralEnvironmentPolicy.MaxTtlMinutes;
        public List<string> ProvisionComponentNames { get; set; } = new List<string>();
        public List<string> ValidationComponentNames { get; set; } = new List<string>();
        public List<string> TeardownComponentNames { get; set; } = new List<string>();
        public Dictionary<string, string> GlobalParameterOverrides { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, string>> TierParameterOverrides { get; set; } = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    }

    public class EnvironmentBlueprintImportRequestApiModel
    {
        public int? ProjectId { get; set; }
        public string ProjectName { get; set; }
        public List<EnvironmentBlueprintDefinitionApiModel> Blueprints { get; set; } = new List<EnvironmentBlueprintDefinitionApiModel>();
    }

    public class EnvironmentBlueprintImportResponseApiModel
    {
        public List<EnvironmentTemplateApiModel> ImportedTemplates { get; set; } = new List<EnvironmentTemplateApiModel>();
        public int CreatedCount { get; set; }
        public int UpdatedCount { get; set; }
    }

    public class EnvironmentBlueprintCloneRequestApiModel
    {
        public string NewName { get; set; }
        public string Description { get; set; }
    }

    public class EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel
    {
        public int ProjectId { get; set; }
        public int BaseEnvironmentId { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string DefaultTier { get; set; } = "ephemeral";
        public int DefaultTtlMinutes { get; set; } = EphemeralEnvironmentPolicy.DefaultTtlMinutes;
        public int MaxTtlMinutes { get; set; } = EphemeralEnvironmentPolicy.MaxTtlMinutes;
        public bool IncludeBaseEnvironmentSavedInputsAsOverrides { get; set; }
    }

    public class EnvironmentBlueprintParameterSchemaApiModel
    {
        public string Name { get; set; }
        public string Type { get; set; }
        public string Description { get; set; }
        public bool Required { get; set; }
        public bool Sensitive { get; set; }
        public bool IsLockedSafetyInvariant { get; set; }
        public string DefaultValue { get; set; }
        public string BaseEnvironmentValue { get; set; }
        public List<string> AllowedValues { get; set; } = new List<string>();
        public Dictionary<string, string> TierSuggestedValues { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public class EnvironmentBlueprintComponentSchemaApiModel
    {
        public int ComponentId { get; set; }
        public string ComponentName { get; set; }
        public string ComponentType { get; set; }
        public bool IsEnabled { get; set; }
        public bool IsCatalogTerraform { get; set; }
        public string TerraformTemplateName { get; set; }
        public string TerraformTemplateVersion { get; set; }
        public bool ManifestResolved { get; set; }
        public List<EnvironmentBlueprintParameterSchemaApiModel> Parameters { get; set; } = new List<EnvironmentBlueprintParameterSchemaApiModel>();
    }

    public class EnvironmentBlueprintHealthStatusApiModel
    {
        public int TemplateId { get; set; }
        public string TemplateName { get; set; }
        public bool IsHealthy { get; set; }
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public class EnvironmentBlueprintSchemaContextApiModel
    {
        public int ProjectId { get; set; }
        public string ProjectName { get; set; }
        public int? BaseEnvironmentId { get; set; }
        public List<string> SupportedTiers { get; set; } = new List<string>();
        public List<EnvironmentBlueprintComponentSchemaApiModel> Components { get; set; } = new List<EnvironmentBlueprintComponentSchemaApiModel>();
        public List<EnvironmentBlueprintHealthStatusApiModel> TemplateHealth { get; set; } = new List<EnvironmentBlueprintHealthStatusApiModel>();
    }
}
