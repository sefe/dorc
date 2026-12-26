using Dorc.ApiModel;
using Dorc.Terraform.Catalog;

namespace Dorc.Terraform.Catalog.Tests
{
    [TestClass]
    public class ParameterValidatorTests
    {
        private readonly ParameterValidator validator = new();

        private static TerraformTemplateManifest Manifest(params TerraformTemplateParameter[] parameters)
            => new(
                Name: "vnet",
                Version: "1.0.0",
                Source: new TerraformTemplateSource("git", "https://example/repo", "v1.0.0"),
                Parameters: parameters,
                Outputs: Array.Empty<TerraformTemplateOutput>(),
                Description: null,
                Tags: Array.Empty<string>(),
                Category: null,
                RequiredProviders: new Dictionary<string, string>(),
                RequiredTerraformVersion: ">= 1.5.0",
                Owner: null,
                Deprecated: false,
                DeprecationReason: null);

        private static TerraformTemplateParameter Param(
            string name,
            TerraformParameterType type = TerraformParameterType.String,
            bool required = true,
            IReadOnlyList<string>? allowedValues = null,
            string? pattern = null,
            decimal? min = null,
            decimal? max = null,
            bool sensitive = false)
            => new(name, type, required, null, null, allowedValues, pattern, min, max, sensitive);

        [TestMethod]
        public void Validate_AllRequiredSupplied_ReturnsValid()
        {
            var manifest = Manifest(Param("name", required: true));
            var supplied = new Dictionary<string, string?> { ["name"] = "alpha" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsTrue(result.IsValid);
            Assert.AreEqual(0, result.Errors.Count);
        }

        [TestMethod]
        public void Validate_RequiredMissing_ReportsMissing()
        {
            var manifest = Manifest(Param("name", required: true));
            var supplied = new Dictionary<string, string?>();

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(1, result.Errors.Count);
            Assert.AreEqual(ParameterValidationErrorKind.Missing, result.Errors[0].Kind);
            Assert.AreEqual("name", result.Errors[0].ParameterName);
        }

        [TestMethod]
        public void Validate_OptionalScalarsDistinguishOmissionFromBlank()
        {
            foreach (var type in new[] { TerraformParameterType.Number, TerraformParameterType.Bool })
            {
                foreach (var defaultValue in new[] { null, type == TerraformParameterType.Number ? "2" : "true" })
                {
                    var manifest = Manifest(Param("value", type, required: false) with { Default = defaultValue });
                    Assert.IsTrue(validator.Validate(manifest, new Dictionary<string, string?>()).IsValid);
                    foreach (var blank in new[] { null, "", " ", "\t" })
                    {
                        var result = validator.Validate(manifest,
                            new Dictionary<string, string?> { ["value"] = blank });
                        Assert.IsFalse(result.IsValid, $"{type} must reject an explicitly blank value");
                        Assert.HasCount(1, result.Errors);
                        Assert.AreEqual(ParameterValidationErrorKind.TypeMismatch, result.Errors[0].Kind);
                    }
                }
            }
        }

        [TestMethod]
        public void Validate_RequiredBlanksRemainMissingAndOptionalStringsMayBeEmpty()
        {
            foreach (var type in new[] { TerraformParameterType.String, TerraformParameterType.Number, TerraformParameterType.Bool })
            {
                foreach (var blank in new[] { null, "" })
                {
                    var result = validator.Validate(Manifest(Param("value", type)),
                        new Dictionary<string, string?> { ["value"] = blank });
                    Assert.HasCount(1, result.Errors);
                    Assert.AreEqual(ParameterValidationErrorKind.Missing, result.Errors[0].Kind);
                }
            }
            var optional = Manifest(Param("value", required: false) with { Default = "fallback" });
            Assert.IsTrue(validator.Validate(optional, new Dictionary<string, string?> { ["value"] = "" }).IsValid);
        }

        [TestMethod]
        public void Validate_ConflictChecksDoNotReplaceExplicitEmptyStringWithDefault()
        {
            var manifest = Manifest(
                Param("name", required: false) with { Default = "defaultdb" },
                Param("create", TerraformParameterType.Bool, required: false) with { Default = "true" })
                with
                {
                    ParameterConflicts = new[]
                    {
                        new TerraformParameterConflict("name", "defaultdb", "create", "true", "conflict")
                    }
                };
            Assert.IsFalse(validator.Validate(manifest, new Dictionary<string, string?>()).IsValid);
            Assert.IsTrue(validator.Validate(manifest, new Dictionary<string, string?> { ["name"] = "" }).IsValid);
        }

        [TestMethod]
        public void Validate_TypeMismatchOnNumber_ReportsTypeMismatch()
        {
            var manifest = Manifest(Param("count", TerraformParameterType.Number));
            var supplied = new Dictionary<string, string?> { ["count"] = "not-a-number" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.TypeMismatch, result.Errors[0].Kind);
            Assert.IsFalse(ParameterValidator.TryParseNumberExact("1e30", out _));
        }

        [TestMethod]
        public void Validate_BoolTypeAcceptsTrueFalse()
        {
            var manifest = Manifest(Param("flag", TerraformParameterType.Bool));
            foreach (var v in new[] { "true", "false" })
            {
                var supplied = new Dictionary<string, string?> { ["flag"] = v };
                Assert.IsTrue(validator.Validate(manifest, supplied).IsValid, $"value '{v}' should be a valid bool");
            }
        }

        [TestMethod]
        public void Validate_RejectsDotNetOnlyBoolAndNumberRepresentations()
        {
            foreach (var value in new[] { "TRUE", "False", " true", "false " })
                Assert.IsFalse(validator.Validate(Manifest(Param("value", TerraformParameterType.Bool)),
                    new Dictionary<string, string?> { ["value"] = value }).IsValid, value);
            foreach (var value in new[] { "1,000", "1 000", "1 ", "+1", ".5", "01", "NaN",
                         "1e-30", "1.12345678901234567890123456789012345" })
                Assert.IsFalse(validator.Validate(Manifest(Param("value", TerraformParameterType.Number)),
                    new Dictionary<string, string?> { ["value"] = value }).IsValid, value);
            foreach (var value in new[] { "1000", "-1", "2.5", "2e2", "1.5E-2" })
                Assert.IsTrue(validator.Validate(Manifest(Param("value", TerraformParameterType.Number)),
                    new Dictionary<string, string?> { ["value"] = value }).IsValid, value);
        }

        [TestMethod]
        public void Validate_IntegerConstraintRejectsFractionButAcceptsWholeExponent()
        {
            var manifest = Manifest(Param("partitions", TerraformParameterType.Number) with { Integer = true });
            foreach (var value in new[] { "2", "2.0", "2e1" })
                Assert.IsTrue(validator.Validate(manifest,
                    new Dictionary<string, string?> { ["partitions"] = value }).IsValid, value);
            Assert.IsFalse(validator.Validate(manifest,
                new Dictionary<string, string?> { ["partitions"] = "2.5" }).IsValid);
        }

        [TestMethod]
        public void Validate_AllowedValuesEnforced()
        {
            var manifest = Manifest(Param("env", allowedValues: new[] { "dev", "prod" }));
            var supplied = new Dictionary<string, string?> { ["env"] = "staging" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.NotAllowed, result.Errors[0].Kind);
        }

        [TestMethod]
        public void Validate_PatternEnforced()
        {
            var manifest = Manifest(Param("server_name", pattern: "^[a-z][a-z0-9-]+$"));
            var supplied = new Dictionary<string, string?> { ["server_name"] = "BadName!" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.PatternMismatch, result.Errors[0].Kind);
        }

        // ReDoS guard: a manifest pattern with catastrophic backtracking run
        // against a long non-matching value must yield a PatternMismatch
        // validation error instead of hanging the request thread. Depending on
        // the runtime's regex optimisations the engine either times out (the
        // 1s RegexMatchTimeout converts the hang into an error) or completes
        // with a non-match; both surface as PatternMismatch, so the assertion
        // is deliberately tolerant of which path fires.
        [TestMethod]
        public void Validate_CatastrophicBacktrackingPattern_ReportsPatternMismatchInsteadOfHanging()
        {
            var manifest = Manifest(Param("host_name", pattern: "^(a+)+$"));
            var supplied = new Dictionary<string, string?>
            {
                ["host_name"] = new string('a', 40) + "!"
            };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.IsTrue(result.Errors.Any(e =>
                e.Kind == ParameterValidationErrorKind.PatternMismatch && e.ParameterName == "host_name"),
                "A PatternMismatch error must be recorded for the pathological pattern.");
        }

        [TestMethod]
        public void Validate_NumericRangeEnforced()
        {
            var manifest = Manifest(Param("size", TerraformParameterType.Number, min: 1, max: 100));
            var supplied = new Dictionary<string, string?> { ["size"] = "200" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.OutOfRange, result.Errors[0].Kind);
        }

        [TestMethod]
        public void Validate_UnknownParameter_Reported()
        {
            var manifest = Manifest(Param("known"));
            var supplied = new Dictionary<string, string?>
            {
                ["known"] = "ok",
                ["unknown"] = "x",
            };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.IsTrue(result.Errors.Any(e =>
                e.Kind == ParameterValidationErrorKind.UnknownParameter && e.ParameterName == "unknown"));
        }

        // ---------- Sensitive-value redaction in error messages ----------

        [TestMethod]
        public void Validate_SensitiveNumberTypeMismatch_RedactsValueInMessage()
        {
            var manifest = Manifest(Param("secret_count", TerraformParameterType.Number, sensitive: true));
            var supplied = new Dictionary<string, string?> { ["secret_count"] = "hunter2-not-a-number" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.TypeMismatch, result.Errors[0].Kind);
            StringAssert.Contains(result.Errors[0].Message, "[REDACTED]",
                "Sensitive parameter's error message must carry the redaction marker.");
            Assert.IsFalse(result.Errors[0].Message.Contains("hunter2-not-a-number"),
                "Sensitive parameter's raw value must never appear in a validation error message.");
        }

        [TestMethod]
        public void Validate_SensitivePatternMismatch_RedactsValueInMessage()
        {
            var manifest = Manifest(Param("api_key", pattern: "^[a-z0-9]+$", sensitive: true));
            var supplied = new Dictionary<string, string?> { ["api_key"] = "Secret-Value!" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.PatternMismatch, result.Errors[0].Kind);
            StringAssert.Contains(result.Errors[0].Message, "[REDACTED]",
                "Sensitive parameter's error message must carry the redaction marker.");
            Assert.IsFalse(result.Errors[0].Message.Contains("Secret-Value!"),
                "Sensitive parameter's raw value must never appear in a validation error message.");
        }

        [TestMethod]
        public void Validate_SensitiveNumberBelowMin_RedactsValueInMessage()
        {
            var manifest = Manifest(Param("secret_size", TerraformParameterType.Number, min: 10, sensitive: true));
            var supplied = new Dictionary<string, string?> { ["secret_size"] = "3" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.OutOfRange, result.Errors[0].Kind);
            StringAssert.Contains(result.Errors[0].Message, "[REDACTED]",
                "Sensitive parameter's error message must carry the redaction marker.");
            Assert.IsFalse(result.Errors[0].Message.Contains("3"),
                "Sensitive parameter's raw value must never appear in a validation error message.");
        }

        [TestMethod]
        public void Validate_NonSensitivePatternMismatch_ShowsValueInMessage()
        {
            var manifest = Manifest(Param("server_name", pattern: "^[a-z][a-z0-9-]+$"));
            var supplied = new Dictionary<string, string?> { ["server_name"] = "BadName!" };

            var result = validator.Validate(manifest, supplied);

            Assert.IsFalse(result.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.PatternMismatch, result.Errors[0].Kind);
            StringAssert.Contains(result.Errors[0].Message, "'BadName!'",
                "Non-sensitive parameter's value is still interpolated (quoted) for diagnosability.");
            Assert.IsFalse(result.Errors[0].Message.Contains("[REDACTED]"),
                "Non-sensitive parameters must not be redacted.");
        }

        [TestMethod]
        public void Validate_NullManifest_Throws()
        {
            Assert.ThrowsExactly<ArgumentNullException>(
                () => validator.Validate(null!, new Dictionary<string, string?>()));
        }

        [TestMethod]
        public void Validate_NullSupplied_Throws()
        {
            var manifest = Manifest();
            Assert.ThrowsExactly<ArgumentNullException>(
                () => validator.Validate(manifest, null!));
        }

        [TestMethod]
        public void Validate_EphemeralInvariants_RejectsProdAndTerminationProtectionTrue()
        {
            var manifest = Manifest(
                Param("termination_protection", TerraformParameterType.Bool, required: false),
                Param("service_termination_protection", TerraformParameterType.Bool, required: false));

            // 1. Ephemeral + IsProd == true is always rejected with "$environment" error.
            var prodResult = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["termination_protection"] = "false",
                    ["service_termination_protection"] = "false",
                },
                isEphemeral: true,
                isProd: true);
            Assert.IsFalse(prodResult.IsValid);
            Assert.IsTrue(prodResult.Errors.Any(e =>
                e.ParameterName == "$environment"
                && e.Kind == ParameterValidationErrorKind.NotAllowed
                && e.Message == "Ephemeral environments are never allowed when IsProd is true."));

            // 2. Ephemeral + termination_protection = true (case-insensitive) is rejected.
            var tpTrueResult = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["termination_protection"] = "true",
                    ["service_termination_protection"] = "True",
                },
                isEphemeral: true,
                isProd: false);
            Assert.IsFalse(tpTrueResult.IsValid);
            Assert.IsTrue(tpTrueResult.Errors.Any(e =>
                e.ParameterName == "termination_protection" && e.Kind == ParameterValidationErrorKind.NotAllowed));
            Assert.IsTrue(tpTrueResult.Errors.Any(e =>
                e.ParameterName == "service_termination_protection" && e.Kind == ParameterValidationErrorKind.NotAllowed));

            // 3. Ephemeral + termination_protection = false (and service_termination_protection omitted) is valid.
            var validEphResult = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["termination_protection"] = "false",
                },
                isEphemeral: true,
                isProd: false);
            Assert.IsTrue(validEphResult.IsValid);
        }

        [TestMethod]
        public void EnforceEphemeralInvariants_ForcesProtectionParametersToFalseWhenEphemeral()
        {
            var manifest = Manifest(
                Param("name"),
                Param("termination_protection", TerraformParameterType.Bool, required: false));
            var supplied = new Dictionary<string, string?>
            {
                ["name"] = "db1",
                ["termination_protection"] = "true",
                ["service_termination_protection"] = "true",
            };

            var nonEphemeral = validator.EnforceEphemeralInvariants(manifest, supplied, isEphemeral: false);
            Assert.AreEqual("true", nonEphemeral["termination_protection"]);
            Assert.AreEqual("true", nonEphemeral["service_termination_protection"]);

            var ephemeral = validator.EnforceEphemeralInvariants(manifest, supplied, isEphemeral: true);
            Assert.AreEqual("false", ephemeral["termination_protection"]);
            Assert.AreEqual("false", ephemeral["service_termination_protection"]);

            // Preserves declared mixed-case parameter spelling (and normalizes differently-cased supplied keys)
            // without leaving an undeclared duplicate key that would fail ordinal ValidateUnknown checks.
            var mixedCaseManifest = Manifest(
                Param("name"),
                Param("Termination_Protection", TerraformParameterType.Bool, required: false));
            var mixedCaseEnforced = validator.EnforceEphemeralInvariants(
                mixedCaseManifest,
                new Dictionary<string, string?> { ["name"] = "db1", ["termination_protection"] = "true" },
                isEphemeral: true);
            Assert.AreEqual("false", mixedCaseEnforced["Termination_Protection"]);
            Assert.IsFalse(mixedCaseEnforced.ContainsKey("termination_protection"));
            Assert.IsTrue(validator.Validate(mixedCaseManifest, mixedCaseEnforced, isEphemeral: true).IsValid);

            var exactMixedCaseEnforced = validator.EnforceEphemeralInvariants(
                mixedCaseManifest,
                new Dictionary<string, string?> { ["name"] = "db1", ["Termination_Protection"] = "true" },
                isEphemeral: true);
            Assert.AreEqual("false", exactMixedCaseEnforced["Termination_Protection"]);
            Assert.IsTrue(validator.Validate(mixedCaseManifest, exactMixedCaseEnforced, isEphemeral: true).IsValid);

            var mixedCaseInvalid = validator.Validate(
                mixedCaseManifest,
                new Dictionary<string, string?> { ["name"] = "db1", ["Termination_Protection"] = "true" },
                isEphemeral: true);
            Assert.IsFalse(mixedCaseInvalid.IsValid);
            Assert.IsTrue(mixedCaseInvalid.Errors.Any(e =>
                e.ParameterName == "Termination_Protection" && e.Kind == ParameterValidationErrorKind.NotAllowed));

            // Manifest without protection parameters does not inject keys that weren't supplied.
            var minimalManifest = Manifest(Param("name"));
            var minimalResult = validator.EnforceEphemeralInvariants(
                minimalManifest,
                new Dictionary<string, string?> { ["name"] = "db1" },
                isEphemeral: true);
            Assert.IsFalse(minimalResult.ContainsKey("termination_protection"));

            Assert.ThrowsExactly<ArgumentNullException>(() =>
                validator.EnforceEphemeralInvariants(null!, supplied, isEphemeral: true));
            Assert.ThrowsExactly<ArgumentNullException>(() =>
                validator.EnforceEphemeralInvariants(manifest, null!, isEphemeral: true));
        }

        [TestMethod]
        public void Validate_AdditionalTypeRangeAndPatternBranches_Covered()
        {
            // Non-sensitive below min and sensitive above max.
            var minManifest = Manifest(Param("size", TerraformParameterType.Number, min: 10, max: 100));
            var belowMin = validator.Validate(minManifest, new Dictionary<string, string?> { ["size"] = "5" });
            Assert.IsFalse(belowMin.IsValid);
            StringAssert.Contains(belowMin.Errors[0].Message, "'5'");

            var sensitiveMaxManifest = Manifest(Param("secret_size", TerraformParameterType.Number, min: 1, max: 10, sensitive: true));
            var aboveMax = validator.Validate(sensitiveMaxManifest, new Dictionary<string, string?> { ["secret_size"] = "50" });
            Assert.IsFalse(aboveMax.IsValid);
            StringAssert.Contains(aboveMax.Errors[0].Message, "[REDACTED]");

            // Valid pattern match, invalid regex in manifest pattern, and guaranteed RegexMatchTimeoutException.
            var validPatternManifest = Manifest(Param("host", pattern: "^[a-z0-9-]+$"));
            Assert.IsTrue(validator.Validate(validPatternManifest, new Dictionary<string, string?> { ["host"] = "alpha-01" }).IsValid);

            var invalidRegexManifest = Manifest(Param("host", pattern: "[unclosed"));
            var invalidRegexResult = validator.Validate(invalidRegexManifest, new Dictionary<string, string?> { ["host"] = "abc" });
            Assert.IsFalse(invalidRegexResult.IsValid);
            StringAssert.Contains(invalidRegexResult.Errors[0].Message, "invalid regex pattern");

            var timeoutManifest = Manifest(Param("host", pattern: "^(([a-z])+.)+[A-Z]([a-z])+$"));
            var timeoutResult = validator.Validate(timeoutManifest, new Dictionary<string, string?> { ["host"] = new string('a', 80) + "!" });
            Assert.IsFalse(timeoutResult.IsValid);
            StringAssert.Contains(timeoutResult.Errors[0].Message, "time limit");

            // Complex parameter types (List, Map, Object) and unknown enum value.
            foreach (var complexType in new[] { TerraformParameterType.List, TerraformParameterType.Map, TerraformParameterType.Object })
            {
                var complexManifest = Manifest(Param("complex", complexType));
                Assert.IsTrue(validator.Validate(complexManifest, new Dictionary<string, string?> { ["complex"] = "[\"a\"]" }).IsValid);
            }

            var unknownTypeManifest = Manifest(Param("weird", (TerraformParameterType)999));
            var unknownTypeResult = validator.Validate(unknownTypeManifest, new Dictionary<string, string?> { ["weird"] = "val" });
            Assert.IsFalse(unknownTypeResult.IsValid);
            Assert.AreEqual(ParameterValidationErrorKind.TypeMismatch, unknownTypeResult.Errors[0].Kind);

            // NumberSyntax timeout branch in TryParseNumberExact
            var originalNumberSyntax = ParameterValidator.NumberSyntax;
            try
            {
                ParameterValidator.NumberSyntax = new System.Text.RegularExpressions.Regex(
                    @"^(a+)+$",
                    System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromTicks(1));
                var numManifest = Manifest(Param("count", TerraformParameterType.Number));
                var numTimeoutResult = validator.Validate(
                    numManifest,
                    new Dictionary<string, string?> { ["count"] = new string('a', 60) + "!" });
                Assert.IsFalse(numTimeoutResult.IsValid);
                Assert.AreEqual(ParameterValidationErrorKind.TypeMismatch, numTimeoutResult.Errors[0].Kind);
            }
            finally
            {
                ParameterValidator.NumberSyntax = originalNumberSyntax;
            }
        }

        [TestMethod]
        public void Validate_HostIsolation_RejectsCreateServiceTrueAgainstMultiTenantHosts()
        {
            var manifest = Manifest(
                Param("create_service", TerraformParameterType.Bool, required: false) with { Default = "true" },
                Param("service_name", TerraformParameterType.String, required: false));

            foreach (var host in new[] { "traveler-unstable-dev", "traveler-non-prod", "TRAVELER-UNSTABLE-DEV" })
            {
                var explicitTrue = validator.Validate(
                    manifest,
                    new Dictionary<string, string?>
                    {
                        ["create_service"] = "true",
                        ["service_name"] = host,
                    },
                    isEphemeral: true);
                Assert.IsFalse(explicitTrue.IsValid, $"create_service=true against '{host}' must be rejected");
                Assert.IsTrue(explicitTrue.Errors.Any(e =>
                    e.ParameterName == "create_service" && e.Kind == ParameterValidationErrorKind.NotAllowed));

                var nonEphemeral = validator.Validate(
                    manifest,
                    new Dictionary<string, string?>
                    {
                        ["create_service"] = "true",
                        ["service_name"] = host,
                    },
                    isEphemeral: false);
                Assert.IsFalse(nonEphemeral.IsValid, $"create_service=true against '{host}' must be rejected even on dv/non-ephemeral");
            }

            // Omitted create_service inherits manifest default "true" and must still be rejected.
            var defaultTrue = validator.Validate(
                manifest,
                new Dictionary<string, string?> { ["service_name"] = "traveler-unstable-dev" },
                isEphemeral: true);
            Assert.IsFalse(defaultTrue.IsValid);
            Assert.IsTrue(defaultTrue.Errors.Any(e =>
                e.ParameterName == "create_service" && e.Kind == ParameterValidationErrorKind.NotAllowed));

            // create_service = false against a multi-tenant host is allowed.
            var reuseHost = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "false",
                    ["service_name"] = "traveler-unstable-dev",
                },
                isEphemeral: true);
            Assert.IsTrue(reuseHost.IsValid);

            // create_service = true against an ephemeral-scoped dedicated host is allowed on ephemeral environments.
            var dedicatedEphemeralHost = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "true",
                    ["service_name"] = "dedicated-pg-eph-01",
                },
                isEphemeral: true);
            Assert.IsTrue(dedicatedEphemeralHost.IsValid);

            // create_service = true against a non-ephemeral dedicated host is allowed on non-ephemeral higher tiers.
            var dedicatedQaHost = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "true",
                    ["service_name"] = "dedicated-pg-qa-01",
                },
                isEphemeral: false);
            Assert.IsTrue(dedicatedQaHost.IsValid);
        }

        [TestMethod]
        public void ValidateHostIsolation_RejectsInheritedSharedHostsAndNonEphemeralLowTierServiceNames()
        {
            var manifest = Manifest(
                Param("create_service", TerraformParameterType.Bool, required: false) with { Default = "true" },
                Param("service_name", TerraformParameterType.String, required: false),
                Param("environment_tier", TerraformParameterType.String, required: false),
                Param("tier", TerraformParameterType.String, required: false));

            var inheritedHosts = new[] { " ", "parent-aiven-pg-01", "shared-ch-cluster" };

            // Inherited base-environment shared host name rejected (case-insensitive) even when not ephemeral
            var inheritedReject = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "true",
                    ["service_name"] = "PARENT-AIVEN-PG-01",
                },
                isProd: false,
                isEphemeral: false,
                inheritedSharedHostNames: inheritedHosts);
            Assert.IsFalse(inheritedReject.IsValid);
            Assert.IsTrue(inheritedReject.Errors.Any(e =>
                e.ParameterName == "create_service" && e.Kind == ParameterValidationErrorKind.NotAllowed));

            // create_service = false against inherited host is allowed
            var inheritedReuse = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "false",
                    ["service_name"] = "parent-aiven-pg-01",
                },
                isProd: false,
                isEphemeral: true,
                inheritedSharedHostNames: inheritedHosts);
            Assert.IsTrue(inheritedReuse.IsValid);

            // Non-ephemeral dv environments with create_service=true are valid with dedicated or blank service_name
            foreach (var dvServiceName in new string?[] { "ffs-dv-04-pg", "", null })
            {
                var dvInputs = new Dictionary<string, string?>
                {
                    ["create_service"] = "true",
                    ["environment_tier"] = "dv",
                };
                if (dvServiceName is not null)
                {
                    dvInputs["service_name"] = dvServiceName;
                }

                var dvResult = validator.Validate(manifest, dvInputs, isEphemeral: false);
                Assert.IsTrue(dvResult.IsValid, $"Non-ephemeral dv with service_name '{dvServiceName ?? "<omitted>"}' must be valid");
            }

            // Ambiguous bare 'pr' token (production tier) is rejected on ephemeral; PR-numbered tokens are valid
            var prodPrRejected = validator.Validate(
                manifest,
                new Dictionary<string, string?>
                {
                    ["create_service"] = "true",
                    ["service_name"] = "app-pr-pg",
                },
                isEphemeral: true);
            Assert.IsFalse(prodPrRejected.IsValid, "Host 'app-pr-pg' must be rejected on ephemeral environments");

            foreach (var prNumberHost in new[] { "app-pr-123-pg", "app-pr123-pg" })
            {
                var prAllowed = validator.Validate(
                    manifest,
                    new Dictionary<string, string?>
                    {
                        ["create_service"] = "true",
                        ["service_name"] = prNumberHost,
                    },
                    isEphemeral: true);
                Assert.IsTrue(prAllowed.IsValid, $"Host '{prNumberHost}' must be valid on ephemeral environments");
            }

            // Ephemeral tiers reject blank service_name, shared host suffixes, and names without an ephemeral token
            foreach (var ephemeralTier in new[] { "ephemeral", "ephemeral-shared", "ephemeral-s" })
            {
                var missingName = validator.Validate(
                    manifest,
                    new Dictionary<string, string?>
                    {
                        ["create_service"] = "true",
                        ["environment_tier"] = ephemeralTier,
                    },
                    isEphemeral: false);
                Assert.IsFalse(missingName.IsValid, $"Missing service_name should be rejected for tier '{ephemeralTier}'");

                foreach (var badHost in new[] { "pg-shared", "pg-dev", "pg-non-prod", "pg-nonprod", "pg-prod", "pg-uat", "pg-sit", "dedicated-pg-qa-01", "app-pr-pg" })
                {
                    var rejected = validator.Validate(
                        manifest,
                        new Dictionary<string, string?>
                        {
                            ["create_service"] = "true",
                            ["service_name"] = badHost,
                            ["tier"] = ephemeralTier,
                        },
                        isEphemeral: false);
                    Assert.IsFalse(rejected.IsValid, $"Host '{badHost}' should be rejected for tier '{ephemeralTier}'");
                }

                foreach (var goodHost in new[] { "pg-eph-42", "ch-ephemeral-01", "pg-pr-990", "app-pr-123-pg", "svc-sandbox-7" })
                {
                    var allowed = validator.Validate(
                        manifest,
                        new Dictionary<string, string?>
                        {
                            ["create_service"] = "true",
                            ["service_name"] = goodHost,
                            ["environment_tier"] = ephemeralTier,
                        },
                        isProd: false,
                        isEphemeral: true,
                        inheritedSharedHostNames: inheritedHosts);
                    Assert.IsTrue(allowed.IsValid, $"Host '{goodHost}' should be allowed for tier '{ephemeralTier}'");
                }
            }
        }

        [TestMethod]
        public void EphemeralEnvironmentPolicy_AndReservedLifecycleProperties_EnforceExpectedRules()
        {
            var defaultTemplate = new EnvironmentTemplateApiModel();
            Assert.AreEqual(EphemeralEnvironmentPolicy.DefaultTtlMinutes, defaultTemplate.DefaultTtlMinutes);
            Assert.AreEqual(EphemeralEnvironmentPolicy.MaxTtlMinutes, defaultTemplate.MaxTtlMinutes);

            Assert.IsTrue(EphemeralEnvironmentPolicy.IsBlockedProductionTier("pr"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsBlockedProductionTier(" PRODUCTION "));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsBlockedProductionTier("qa"));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsBlockedProductionTier(" "));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsBlockedProductionTier(null!));
            Assert.Contains("pr", EphemeralEnvironmentPolicy.BlockedProductionTiers);

            Assert.IsTrue(EphemeralEnvironmentPolicy.IsMultiTenantHostName("traveler-unstable-dev"));
            Assert.IsTrue(EphemeralEnvironmentPolicy.IsMultiTenantHostName(" traveler-non-prod "));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsMultiTenantHostName("dedicated-host"));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsMultiTenantHostName(""));
            Assert.IsFalse(EphemeralEnvironmentPolicy.IsMultiTenantHostName(null!));
            Assert.Contains("traveler-unstable-dev", EphemeralEnvironmentPolicy.MultiTenantHostNames);

            Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("DOrcIsEphemeral"));
            Assert.IsTrue(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("Comp:TerraformOperation"));
            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty("NormalProp"));
            Assert.IsFalse(TerraformDestroyOperationConstants.IsReservedLifecycleProperty(" "));
            Assert.Contains(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.ReservedLifecycleProperties);
        }
    }
}
