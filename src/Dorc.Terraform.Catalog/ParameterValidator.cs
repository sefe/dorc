using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Dorc.ApiModel;

namespace Dorc.Terraform.Catalog
{
    public sealed class ParameterValidator : IParameterValidator
    {
        // Matches the convention used by Dorc.ApiModel.RequestPropertyRedaction
        // and Dorc.TerraformRunner.Logging.SensitivePropertyRedactor (this
        // assembly references neither, so the marker is duplicated by value).
        private const string RedactedValue = "[REDACTED]";

        // Upper bound on a single manifest-pattern match against a
        // user-supplied value; guards the request thread against ReDoS.
        private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(1);
        internal static Regex NumberSyntax { get; set; } = new(
            @"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z",
            RegexOptions.CultureInvariant,
            RegexMatchTimeout);

        // Decimal.TryParse can succeed after rounding/underflow. Reject those
        // values so normalizing a property cannot change the Terraform input.
        public static bool TryParseNumberExact(string raw, out decimal value)
        {
            try
            {
                if (!NumberSyntax.IsMatch(raw))
                {
                    value = 0m;
                    return false;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                value = 0m;
                return false;
            }

            return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && NumberIdentity(raw) == NumberIdentity(value.ToString(CultureInfo.InvariantCulture));
        }

        private static (bool Negative, string Digits, BigInteger Exponent) NumberIdentity(string raw)
        {
            var parts = raw.TrimStart('-').Split(new[] { 'e', 'E' }, 2);
            var exponent = parts.Length == 2
                ? BigInteger.Parse(parts[1], CultureInfo.InvariantCulture) : BigInteger.Zero;
            var dot = parts[0].IndexOf('.');
            if (dot >= 0) exponent -= parts[0].Length - dot - 1;
            var digits = parts[0].Replace(".", "").TrimStart('0');
            if (digits.Length == 0) return (false, "0", BigInteger.Zero);
            var significant = digits.TrimEnd('0');
            exponent += digits.Length - significant.Length;
            return (raw.StartsWith('-'), significant, exponent);
        }

        private static readonly HashSet<string> EphemeralOrLowTierNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "dv",
            "ephemeral",
            "ephemeral-shared",
            "ephemeral-s",
        };

        private static readonly string[] NonEphemeralSharedHostSuffixes =
        {
            "-shared",
            "-dev",
            "-non-prod",
            "-nonprod",
            "-prod",
            "-uat",
            "-sit",
        };

        private static readonly Regex EphemeralHostTokenPattern = new(
            @"(?:^|[-_])(eph|ephemeral|pr|tmp|sandbox)(?:[-_0-9]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexMatchTimeout);

        public ParameterValidationResult Validate(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> suppliedValues) =>
            Validate(manifest, suppliedValues, isEphemeral: false, isProd: false, inheritedSharedHostNames: null);

        public ParameterValidationResult Validate(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> suppliedValues,
            bool isEphemeral,
            bool isProd = false) =>
            Validate(manifest, suppliedValues, isEphemeral, isProd, inheritedSharedHostNames: null);

        public ParameterValidationResult Validate(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> suppliedValues,
            bool isEphemeral,
            bool isProd,
            IReadOnlyCollection<string>? inheritedSharedHostNames)
        {
            if (manifest is null) throw new ArgumentNullException(nameof(manifest));
            if (suppliedValues is null) throw new ArgumentNullException(nameof(suppliedValues));

            var errors = new List<ParameterValidationError>();

            if (isEphemeral)
            {
                ValidateEphemeralInvariants(suppliedValues, isProd, errors);
            }

            ValidateHostIsolation(manifest, suppliedValues, isEphemeral, inheritedSharedHostNames, errors);
            ValidateRequired(manifest, suppliedValues, errors);
            ValidateValues(manifest, suppliedValues, errors);
            ValidateUnknown(manifest, suppliedValues, errors);
            ValidateConflicts(manifest, suppliedValues, errors);

            return new ParameterValidationResult(errors.Count == 0, errors);
        }

        public IReadOnlyDictionary<string, string?> EnforceEphemeralInvariants(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> suppliedValues,
            bool isEphemeral)
        {
            if (manifest is null) throw new ArgumentNullException(nameof(manifest));
            if (suppliedValues is null) throw new ArgumentNullException(nameof(suppliedValues));

            var result = new Dictionary<string, string?>(suppliedValues, StringComparer.Ordinal);
            if (!isEphemeral)
            {
                return result;
            }

            foreach (var parameter in manifest.Parameters)
            {
                if (TierSizingProfileResolver.IsTerminationProtectionParameter(parameter.Name))
                {
                    foreach (var staleKey in result.Keys
                        .Where(k => string.Equals(k, parameter.Name, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(k, parameter.Name, StringComparison.Ordinal))
                        .ToList())
                    {
                        result.Remove(staleKey);
                    }

                    result[parameter.Name] = "false";
                }
            }

            foreach (var key in result.Keys.Where(TierSizingProfileResolver.IsTerminationProtectionParameter).ToList())
            {
                result[key] = "false";
            }

            return result;
        }

        private static void ValidateEphemeralInvariants(
            IReadOnlyDictionary<string, string?> supplied,
            bool isProd,
            List<ParameterValidationError> errors)
        {
            if (isProd)
            {
                errors.Add(new ParameterValidationError(
                    "$environment",
                    ParameterValidationErrorKind.NotAllowed,
                    "Ephemeral environments are never allowed when IsProd is true."));
            }

            foreach (var entry in supplied)
            {
                if (TierSizingProfileResolver.IsTerminationProtectionParameter(entry.Key)
                    && string.Equals(entry.Value, "true", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(new ParameterValidationError(
                        entry.Key,
                        ParameterValidationErrorKind.NotAllowed,
                        $"Ephemeral environments require termination_protection = false and service_termination_protection = false; '{entry.Key}' cannot be true."));
                }
            }
        }

        private static void ValidateHostIsolation(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            bool isEphemeral,
            IReadOnlyCollection<string>? inheritedSharedHostNames,
            List<ParameterValidationError> errors)
        {
            var createService = ResolveEffectiveParameterValue(manifest, supplied, "create_service");
            if (!string.Equals(createService, "true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var serviceName = ResolveEffectiveParameterValue(manifest, supplied, "service_name")?.Trim();
            if (EphemeralEnvironmentPolicy.IsMultiTenantHostName(serviceName))
            {
                errors.Add(new ParameterValidationError(
                    "create_service",
                    ParameterValidationErrorKind.NotAllowed,
                    $"Cannot set create_service = true when targeting multi-tenant host '{serviceName}'."));
                return;
            }

            if (!string.IsNullOrWhiteSpace(serviceName)
                && inheritedSharedHostNames is not null
                && inheritedSharedHostNames.Any(host =>
                    !string.IsNullOrWhiteSpace(host)
                    && string.Equals(host.Trim(), serviceName, StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add(new ParameterValidationError(
                    "create_service",
                    ParameterValidationErrorKind.NotAllowed,
                    $"Cannot set create_service = true when targeting inherited shared host '{serviceName}'."));
                return;
            }

            var effectiveTier = ResolveEffectiveParameterValue(manifest, supplied, "environment_tier")
                ?? ResolveEffectiveParameterValue(manifest, supplied, "tier");
            var isEphemeralOrLowTier = isEphemeral
                || (!string.IsNullOrWhiteSpace(effectiveTier) && EphemeralOrLowTierNames.Contains(effectiveTier.Trim()));

            if (!isEphemeralOrLowTier)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(serviceName))
            {
                errors.Add(new ParameterValidationError(
                    "create_service",
                    ParameterValidationErrorKind.NotAllowed,
                    "Cannot set create_service = true for ephemeral or low-tier environments without an ephemeral-scoped service_name."));
                return;
            }

            var matchesSharedSuffix = NonEphemeralSharedHostSuffixes.Any(suffix =>
                serviceName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            var hasEphemeralToken = EphemeralHostTokenPattern.IsMatch(serviceName);
            if (!hasEphemeralToken || matchesSharedSuffix)
            {
                errors.Add(new ParameterValidationError(
                    "create_service",
                    ParameterValidationErrorKind.NotAllowed,
                    $"Cannot set create_service = true for ephemeral or low-tier environments with non-ephemeral or shared service_name '{serviceName}'."));
            }
        }

        private static string? ResolveEffectiveParameterValue(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            string parameterName)
        {
            foreach (var entry in supplied)
            {
                if (string.Equals(entry.Key, parameterName, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Value;
                }
            }

            var declared = manifest.Parameters.FirstOrDefault(
                p => string.Equals(p.Name, parameterName, StringComparison.OrdinalIgnoreCase));
            return declared?.Default;
        }

        private static void ValidateConflicts(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            List<ParameterValidationError> errors)
        {
            string? EffectiveValue(string name) =>
                supplied.TryGetValue(name, out var value)
                    ? value : manifest.Parameters.First(p => p.Name == name).Default;
            foreach (var conflict in manifest.ParameterConflicts ?? Array.Empty<TerraformParameterConflict>())
            {
                if (EffectiveValue(conflict.Parameter) == conflict.Value
                    && EffectiveValue(conflict.WhenParameter) == conflict.WhenValue)
                    errors.Add(new ParameterValidationError(
                        conflict.Parameter, ParameterValidationErrorKind.NotAllowed, conflict.Message));
            }
        }

        private static void ValidateRequired(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            List<ParameterValidationError> errors)
        {
            // Iterate only over required parameters that the caller failed to
            // supply (or supplied as empty). The two conditions live in the
            // sequence expression so the loop body is purely the side effect
            // of recording the error.
            var missing = manifest.Parameters
                .Where(p => p.Required)
                .Where(p => !supplied.TryGetValue(p.Name, out var v) || string.IsNullOrEmpty(v));
            foreach (var p in missing)
            {
                errors.Add(new ParameterValidationError(
                    p.Name,
                    ParameterValidationErrorKind.Missing,
                    $"required parameter '{p.Name}' was not supplied"));
            }
        }

        private static void ValidateValues(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            List<ParameterValidationError> errors)
        {
            foreach (var p in manifest.Parameters)
            {
                if (!supplied.TryGetValue(p.Name, out var suppliedValue)) continue;
                // Required blanks are already reported as Missing. Optional
                // strings retain intentional empty values, but a present blank
                // scalar cannot fall back to a default in the runner.
                if (string.IsNullOrEmpty(suppliedValue)
                    && (p.Required || p.Type is not (TerraformParameterType.Number or TerraformParameterType.Bool)))
                    continue;
                var raw = suppliedValue ?? string.Empty;

                // Validation errors travel back in HTTP 400 bodies and are
                // rendered in the deploy wizard, so a Sensitive parameter's
                // value must never be interpolated into a message.
                var displayValue = p.Sensitive ? RedactedValue : $"'{raw}'";

                if (!TryCoerceType(raw, p.Type))
                {
                    errors.Add(new ParameterValidationError(
                        p.Name,
                        ParameterValidationErrorKind.TypeMismatch,
                        $"parameter '{p.Name}' value {displayValue} is not a valid {p.Type}"));
                    continue;
                }
                if (p.Integer && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var integer)
                    && integer != decimal.Truncate(integer))
                {
                    errors.Add(new ParameterValidationError(p.Name, ParameterValidationErrorKind.TypeMismatch,
                        $"parameter '{p.Name}' must be an integer"));
                    continue;
                }

                if (p.AllowedValues is { Count: > 0 } && !p.AllowedValues.Contains(raw))
                {
                    errors.Add(new ParameterValidationError(
                        p.Name,
                        ParameterValidationErrorKind.NotAllowed,
                        $"parameter '{p.Name}' value {displayValue} is not in the allowed-values list"));
                    continue;
                }

                var patternError = ValidatePattern(p, raw, displayValue);
                if (patternError is not null)
                {
                    errors.Add(patternError);
                    continue;
                }

                if ((p.Min is not null || p.Max is not null)
                    && p.Type == TerraformParameterType.Number
                    && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                {
                    if (p.Min is not null && n < p.Min)
                    {
                        errors.Add(new ParameterValidationError(
                            p.Name,
                            ParameterValidationErrorKind.OutOfRange,
                            $"parameter '{p.Name}' value {(p.Sensitive ? RedactedValue : $"'{n}'")} is below minimum {p.Min}"));
                    }
                    if (p.Max is not null && n > p.Max)
                    {
                        errors.Add(new ParameterValidationError(
                            p.Name,
                            ParameterValidationErrorKind.OutOfRange,
                            $"parameter '{p.Name}' value {(p.Sensitive ? RedactedValue : $"'{n}'")} is above maximum {p.Max}"));
                    }
                }
            }
        }

        private static ParameterValidationError? ValidatePattern(
            TerraformTemplateParameter parameter, string raw, string displayValue)
        {
            if (string.IsNullOrEmpty(parameter.Pattern)) return null;
            string message;
            try
            {
                var regex = new Regex(parameter.Pattern, RegexOptions.CultureInvariant, RegexMatchTimeout);
                if (regex.IsMatch(raw)) return null;
                message = $"parameter '{parameter.Name}' value {displayValue} does not match required pattern";
            }
            catch (ArgumentException)
            {
                message = $"parameter '{parameter.Name}' has an invalid regex pattern in the manifest";
            }
            catch (RegexMatchTimeoutException)
            {
                message = $"parameter '{parameter.Name}' could not be validated against its pattern within the time limit";
            }
            return new ParameterValidationError(
                parameter.Name, ParameterValidationErrorKind.PatternMismatch, message);
        }

        private static void ValidateUnknown(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string?> supplied,
            List<ParameterValidationError> errors)
        {
            var declared = new HashSet<string>(manifest.Parameters.Select(p => p.Name), StringComparer.Ordinal);
            foreach (var name in supplied.Keys.Where(n => !declared.Contains(n)))
            {
                errors.Add(new ParameterValidationError(
                    name,
                    ParameterValidationErrorKind.UnknownParameter,
                    $"parameter '{name}' is not declared by manifest '{manifest.Name}@{manifest.Version}'"));
            }
        }

        private static bool TryCoerceType(string raw, TerraformParameterType type)
        {
            switch (type)
            {
                case TerraformParameterType.String:
                    return true;
                case TerraformParameterType.Number:
                    return TryParseNumberExact(raw, out _);
                case TerraformParameterType.Bool:
                    return raw is "true" or "false";
                case TerraformParameterType.List:
                case TerraformParameterType.Map:
                case TerraformParameterType.Object:
                    // For complex types we accept any non-empty string at validation
                    // time and defer structural correctness to terraform itself.
                    return !string.IsNullOrEmpty(raw);
                default:
                    return false;
            }
        }
    }
}
