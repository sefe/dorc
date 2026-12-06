using System.Globalization;
using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class VariableResolutionEnhancementsTests
    {
        [TestMethod]
        [DataRow("de-DE")]
        [DataRow("tr-TR")]
        [DataRow("en-US")]
        public async Task SafeExpressionPreviewEvaluator_MatchesCSharpScriptAcrossCultures(string cultureName)
        {
            var originalCulture = CultureInfo.CurrentCulture;
            var originalUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                var culture = CultureInfo.GetCultureInfo(cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                var expressions = new[]
                {
                    "1 + 2 * 3",
                    "-2147483648",
                    "'c'",
                    "\"istanbul\".ToUpper()",
                    "\"Endur\".StartsWith(\"End\", System.StringComparison.Ordinal)",
                    "System.Math.Max(int.Parse(\"10\"), 4 * 5) - System.Math.Abs(-2)"
                };

                var evaluator = new SafeExpressionPreviewEvaluator();
                foreach (var expr in expressions)
                {
                    var preview = evaluator.Evaluate("fn:" + expr);
                    Assert.AreEqual(ExpressionPreviewStatus.Evaluated, preview.Status, $"Expected Evaluated for '{expr}' under {cultureName}");

                    var runtimeValue = await CSharpScript.EvaluateAsync(expr);
                    Assert.AreEqual(runtimeValue, preview.Value, $"Preview/runtime mismatch for '{expr}' under {cultureName}");
                }

                // Culture-sensitive 1-arg StartsWith must be deferred instead of diverging from runtime
                var deferredStartsWith = evaluator.Evaluate("fn:\"abc\".StartsWith(\"a\")");
                Assert.AreEqual(ExpressionPreviewStatus.Deferred, deferredStartsWith.Status);

                // Compile errors (constant div-by-zero, missing System. namespace) must return CompileError
                Assert.AreEqual(ExpressionPreviewStatus.CompileError, evaluator.Evaluate("fn:10 / 0").Status);
                Assert.AreEqual(ExpressionPreviewStatus.CompileError, evaluator.Evaluate("fn:Math.Max(1, 2)").Status);
            }
            finally
            {
                CultureInfo.CurrentCulture = originalCulture;
                CultureInfo.CurrentUICulture = originalUiCulture;
            }
        }

        [TestMethod]
        public void TagTokenNamer_NormalizesBuildsAndHandlesCollisions()
        {
            Assert.AreEqual("Web_Tier", TagTokenNamer.NormalizeTag("  Web Tier  "));
            Assert.AreEqual(string.Empty, TagTokenNamer.NormalizeTag(null!));
            Assert.AreEqual("ServerNames_Web_Tier", TagTokenNamer.BuildTokenName("ServerNames_", "Web Tier"));

            var items = new (string? Name, IEnumerable<string> Tags)[]
            {
                (null, new[] { "Ignored" }),
                ("   ", new[] { "Ignored" }),
                ("SRV-1", new[] { " ", "Web Tier", "App" }),
                ("SRV-2", new[] { "Web Tier" })
            };

            var groups = TagTokenNamer.GroupByNormalizedTag("ServerNames_", items, throwOnCollision: true)
                .ToDictionary(g => g.TokenName, StringComparer.OrdinalIgnoreCase);

            Assert.AreEqual(2, groups.Count);
            CollectionAssert.AreEquivalent(new[] { "SRV-1", "SRV-2" }, groups["ServerNames_Web_Tier"].Values.ToArray());
            Assert.IsNull(groups["ServerNames_Web_Tier"].CollisionDiagnostic);

            var colliding = new (string? Name, IEnumerable<string> Tags)[]
            {
                ("SRV-1", new[] { "A B" }),
                ("SRV-2", new[] { "A_B" })
            };

            Assert.Throws<InvalidOperationException>(() =>
                TagTokenNamer.GroupByNormalizedTag("ServerNames_", colliding, throwOnCollision: true));

            var nonThrowing = TagTokenNamer.GroupByNormalizedTag("ServerNames_", colliding, throwOnCollision: false);
            Assert.AreEqual(1, nonThrowing.Count);
            Assert.IsNotNull(nonThrowing[0].CollisionDiagnostic);
            StringAssert.Contains(nonThrowing[0].CollisionDiagnostic, "ServerNames_A_B");

            // Tags containing characters disallowed in variable tokens (e.g. '/') are skipped in
            // deployment mode and reported with a diagnostic in preview mode.
            var unsupportedTag = new (string? Name, IEnumerable<string> Tags)[]
            {
                ("SRV-1", new[] { "Web/API" })
            };
            Assert.AreEqual(0, TagTokenNamer.GroupByNormalizedTag("ServerNames_", unsupportedTag, throwOnCollision: true).Count);
            var unsupportedPreview = TagTokenNamer.GroupByNormalizedTag("ServerNames_", unsupportedTag, throwOnCollision: false);
            Assert.AreEqual(1, unsupportedPreview.Count);
            Assert.AreEqual(0, unsupportedPreview[0].Values.Count);
            Assert.IsNotNull(unsupportedPreview[0].CollisionDiagnostic);
            StringAssert.Contains(unsupportedPreview[0].CollisionDiagnostic, "Web/API");
        }

        [TestMethod]
        public void PreviewSnapshotCache_HandlesGetSetExpiryTypeMismatchAndInvalidation()
        {
            var cache = new PreviewSnapshotCache();

            // Null or non-positive TTL are ignored
            cache.Set<string>("k-null", null!, TimeSpan.FromMinutes(1));
            cache.Set("k-zero", "val", TimeSpan.Zero);
            Assert.IsFalse(cache.TryGet<string>("k-null", out _));
            Assert.IsFalse(cache.TryGet<string>("k-zero", out _));

            // Normal get/set and wrong-type miss
            cache.Set("env:DEV|props", "dev-val", TimeSpan.FromMinutes(1));
            cache.Set("env:QA", "qa-val", TimeSpan.FromMinutes(1));
            cache.Set("global:props", "global-val", TimeSpan.FromMinutes(1));

            Assert.IsTrue(cache.TryGet<string>("env:DEV|props", out var devVal));
            Assert.AreEqual("dev-val", devVal);

            // Wrong type returns false without evicting the valid entry
            Assert.IsFalse(cache.TryGet<int>("env:DEV|props", out _));
            Assert.IsTrue(cache.TryGet<string>("env:DEV|props", out var stillThere));
            Assert.AreEqual("dev-val", stillThere);

            // Versioned SetIfVersion skips stale writes after InvalidateAll
            var vBefore = cache.Version;
            cache.InvalidateAll();
            cache.SetIfVersion("env:STALE|props", "stale-val", TimeSpan.FromMinutes(1), vBefore);
            Assert.IsFalse(cache.TryGet<string>("env:STALE|props", out _));
            cache.SetIfVersion("env:FRESH|props", "fresh-val", TimeSpan.FromMinutes(1), cache.Version);
            Assert.IsTrue(cache.TryGet<string>("env:FRESH|props", out var freshVal));
            Assert.AreEqual("fresh-val", freshVal);

            // InvalidateEnvironment conservatively clears all snapshots (including descendant environments)
            cache.Set("env:DEV|props", "dev-val", TimeSpan.FromMinutes(1));
            cache.InvalidateEnvironment("DEV");
            Assert.IsFalse(cache.TryGet<string>("env:DEV|props", out _));
            Assert.IsFalse(cache.TryGet<string>("global:props", out _));
            Assert.IsFalse(cache.TryGet<string>("env:QA", out _));

            // InvalidateEnvironment with null/whitespace clears all
            cache.Set("env:QA", "qa-val", TimeSpan.FromMinutes(1));
            cache.InvalidateEnvironment("   ");
            Assert.IsFalse(cache.TryGet<string>("env:QA", out _));

            // Expired entry returns false
            cache.Set("short", "v", TimeSpan.FromMilliseconds(1));
            Thread.Sleep(15);
            Assert.IsFalse(cache.TryGet<string>("short", out _));

            // Bounded capacity evicts oldest/expired entries
            var bounded = new PreviewSnapshotCache(maxEntries: 2);
            bounded.Set("k1", "v1", TimeSpan.FromSeconds(10));
            bounded.Set("k2", "v2", TimeSpan.FromSeconds(20));
            bounded.Set("k3", "v3", TimeSpan.FromSeconds(30));
            Assert.IsFalse(bounded.TryGet<string>("k1", out _));
            Assert.IsTrue(bounded.TryGet<string>("k2", out _));
            Assert.IsTrue(bounded.TryGet<string>("k3", out _));
        }

        [TestMethod]
        public void VariableDependencyFinder_ScansPagesSkipsSecretsAndReportsIncompleteOnError()
        {
            var propsSource = Substitute.For<IPropertiesPersistentSource>();
            var valuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            var logger = Substitute.For<ILogger<VariableDependencyFinder>>();
            var finder = new VariableDependencyFinder(propsSource, valuesSource, logger);
            var user = new ClaimsPrincipal(new ClaimsIdentity("Test"));

            // Non-existent property
            propsSource.GetProperty("Missing").Returns((PropertyApiModel?)null);
            var missing = finder.FindDependents("Missing", user);
            Assert.IsFalse(missing.PropertyExists);
            Assert.IsTrue(missing.Response.IsComplete);
            Assert.AreEqual(0, missing.Response.Items.Count);

            // Existing property with multiple pages, secure skip, escaped $$, and snippet truncation
            propsSource.GetProperty("DbHost").Returns(new PropertyApiModel { Name = "DbHost" });
            var longPrefix = new string('x', 130);
            valuesSource.GetNonSecurePropertyValuesAfterId(0, 500, "DbHost").Returns(new[]
            {
                new PropertyValueDto { Id = 1, Property = null!, Value = "$DbHost$" },
                new PropertyValueDto { Id = 2, Property = new PropertyApiModel { Name = "Blank", Secure = false }, Value = "   " },
                new PropertyValueDto { Id = 3, Property = new PropertyApiModel { Name = "SecretSkipped", Secure = true }, Value = "$DbHost$" },
                new PropertyValueDto { Id = 4, Property = new PropertyApiModel { Name = "Escaped", Secure = false }, Value = "$$DbHost$$" },
                new PropertyValueDto { Id = 5, Property = new PropertyApiModel { Name = "ConnStr", Secure = false }, PropertyValueFilter = null!, Value = "Server=$DbHost$" },
                new PropertyValueDto { Id = 6, Property = new PropertyApiModel { Name = "LongUrl", Secure = false }, PropertyValueFilter = "QA-01", Value = $"{longPrefix}://$DBHOST$/api" },
                new PropertyValueDto { Id = 7, Property = new PropertyApiModel { Name = "FallbackMatch", Secure = false }, PropertyValueFilter = "QA-01", Value = "Cost=$50;Host=$DbHost$" },
                new PropertyValueDto { Id = 8, Property = new PropertyApiModel { Name = "AdjacentFallback", Secure = false }, PropertyValueFilter = "QA-01", Value = "Cost=$50;Host=$DbHost$$Port$" },
                new PropertyValueDto { Id = 9, Property = new PropertyApiModel { Name = "TrailingUnclosed", Secure = false }, PropertyValueFilter = "QA-01", Value = "$DbHost$ $Unclosed" }
            });
            valuesSource.GetNonSecurePropertyValuesAfterId(9, 500, "DbHost").Returns(Array.Empty<PropertyValueDto>());

            var found = finder.FindDependents("  DbHost ", user);
            Assert.IsTrue(found.PropertyExists);
            Assert.IsTrue(found.Response.IsComplete);
            Assert.AreEqual(5, found.Response.Items.Count);
            Assert.IsTrue(found.Response.Items.Any(i => i.PropertyName == "ConnStr" && i.Scope == "Default"));
            Assert.IsTrue(found.Response.Items.Any(i => i.PropertyName == "LongUrl" && i.RawValueSnippet.Length == 120 && i.RawValueSnippet.EndsWith("...")));
            Assert.IsTrue(found.Response.Items.Any(i => i.PropertyName == "FallbackMatch" && i.IsUnparseable));
            Assert.IsTrue(found.Response.Items.Any(i => i.PropertyName == "AdjacentFallback" && i.IsUnparseable));
            Assert.IsTrue(found.Response.Items.Any(i => i.PropertyName == "TrailingUnclosed" && i.IsUnparseable));

            // Exception mid-scan sets IsComplete = false
            valuesSource.GetNonSecurePropertyValuesAfterId(0, 500, "DbHost").Returns(_ => throw new InvalidOperationException("DB timeout"));
            var partial = finder.FindDependents("DbHost", user);
            Assert.IsTrue(partial.PropertyExists);
            Assert.IsFalse(partial.Response.IsComplete);
            Assert.AreEqual(0, partial.Response.Items.Count);
        }

        [TestMethod]
        public void SafeExpressionPreviewEvaluator_ReportsSyntaxErrorsAndDefersFloatLiterals()
        {
            var evaluator = new SafeExpressionPreviewEvaluator();

            var syntaxErr = evaluator.Evaluate("fn:1 + +");
            Assert.AreEqual(ExpressionPreviewStatus.CompileError, syntaxErr.Status);

            var floatDeferred = evaluator.Evaluate("fn:1.5f + 2.0f");
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, floatDeferred.Status);

            var commentDeferred = evaluator.Evaluate("fn:1 + 2 // comment");
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, commentDeferred.Status);
        }

        [TestMethod]
        public void TagTokenNamer_DeduplicatesRepeatedRawTagsOnSameItem()
        {
            var groups = TagTokenNamer.GroupByNormalizedTag(
                "ServerNames_",
                new[] { ("SRV-01", (IEnumerable<string>)new[] { "web", "WEB", "  web  " }) },
                throwOnCollision: true);

            Assert.AreEqual(1, groups.Count);
            Assert.AreEqual(1, groups[0].Values.Count);
            Assert.AreEqual("SRV-01", groups[0].Values[0]);
        }

        [TestMethod]
        public void PropertyResolutionTracer_Hardening_GlobalBuiltInPlaceholder_NullOverride_AndArrayStoppingErrors()
        {
            var propValuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            var scopeResolver = Substitute.For<IVariableScopeOptionsResolver>();
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "tester") }, "Test"));

            propValuesSource.GetGlobalProperties().Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "LoopArray", IsArray = true },
                    Value = "[\"$LoopArray$\"]"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "BigRaw", IsArray = false },
                    Value = new string('z', 300_000)
                }
            });
            scopeResolver.GetGlobalScopeOptionDescriptors(user).Returns(new[]
            {
                new ScopeOptionDescriptorApiModel
                {
                    TokenName = "EnvironmentName",
                    ValueOption = "$EnvironmentName$",
                    Kind = ScopeOptionDescriptorKind.BuiltIn,
                    Category = "Environment",
                    SampleValue = new[] { "SRV-1", "SRV-2" }
                }
            });

            var tracer = new PropertyResolutionTracer(
                propValuesSource,
                scopeResolver);

            var traces = tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    PropertyNames = new List<string> { "EnvironmentName", "LoopArray", "NullOv", "BigRaw" },
                    RequestOverrides = new List<RequestProperty>
                    {
                        null!,
                        new RequestProperty { PropertyName = "NullOv", PropertyValue = null!, IsSensitive = false }
                    }
                },
                environment: null,
                user: user);

            Assert.AreEqual(4, traces.Count);
            Assert.IsTrue(traces[0].IsPlaceholder);
            Assert.AreEqual("SRV-1, SRV-2", traces[0].RawValue);
            Assert.AreEqual(PropertyResolutionDiagnostic.CircularReference, traces[1].Diagnostic);
            Assert.IsNull(traces[1].ResolvedValueJson);
            Assert.AreEqual("\"\"", traces[2].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.ValueTruncated, traces[3].Diagnostic);
        }

        [TestMethod]
        public void SafeExpressionPreviewEvaluator_ReReviewHardening_ScriptDeferralAndNumericPromotion()
        {
            var evaluator = new SafeExpressionPreviewEvaluator();

            // Multi-statement / using-prefixed valid scripts defer instead of CompileError
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, evaluator.Evaluate("fn:using System; Math.Max(1, 2)").Status);
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, evaluator.Evaluate("fn:var x = 1; x + 2").Status);

            // Math.Clamp numeric promotion across all 3 args
            var clampDouble = evaluator.Evaluate("fn:System.Math.Clamp(5, 0.0, 10.0) / 2");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, clampDouble.Status);
            Assert.AreEqual(2.5d, clampDouble.Value);

            var clampDecimal = evaluator.Evaluate("fn:System.Math.Clamp(5, 0m, 10m) / 2");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, clampDecimal.Status);
            Assert.AreEqual(2.5m, clampDecimal.Value);

            var clampLong = evaluator.Evaluate("fn:System.Math.Clamp(5, 0L, 10L)");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, clampLong.Status);
            Assert.AreEqual(5L, clampLong.Value);

            // Conditional ?: numeric promotion
            var ternDouble = evaluator.Evaluate("fn:(true ? 1 : 2.5) / 2");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, ternDouble.Status);
            Assert.AreEqual(0.5d, ternDouble.Value);

            var ternDecimal = evaluator.Evaluate("fn:(true ? 1 : 2.5m) / 2");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, ternDecimal.Status);
            Assert.AreEqual(0.5m, ternDecimal.Value);

            var ternCharInt = evaluator.Evaluate("fn:true ? 'a' : 1");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, ternCharInt.Status);
            Assert.AreEqual(97, ternCharInt.Value);

            var ternLong = evaluator.Evaluate("fn:true ? 1 : 2L");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, ternLong.Status);
            Assert.AreEqual(1L, ternLong.Value);

            // Float ternary defers cleanly
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, evaluator.Evaluate("fn:true ? 1 : 2.0f").Status);
        }

        [TestMethod]
        public void PropertyResolutionTracer_ArrayBudgetBounds_AndScopeResolver_PerEnvServersAndCancellation()
        {
            var propValuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            var scopeResolver = Substitute.For<IVariableScopeOptionsResolver>();
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "dev") }, "Test"));

            var hugeArrayJson = "[" + string.Join(",", Enumerable.Repeat("\"x\"", 2001)) + "]";
            var overEvalBudgetJson = "[" + string.Join(",", Enumerable.Repeat("\"$Missing$\"", 1100)) + "]";
            propValuesSource.GetGlobalProperties().Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "HugeArr", IsArray = true, Secure = false },
                    Value = hugeArrayJson
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "ManyMissing", IsArray = true, Secure = false },
                    Value = overEvalBudgetJson
                }
            });
            scopeResolver.GetGlobalScopeOptionDescriptors(user).Returns(Array.Empty<ScopeOptionDescriptorApiModel>());

            var tracer = new PropertyResolutionTracer(propValuesSource, scopeResolver);
            var traces = tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    PropertyNames = new List<string> { "HugeArr", "ManyMissing" }
                },
                environment: null,
                user: user);

            Assert.AreEqual(PropertyResolutionDiagnostic.BudgetExhausted, traces[0].Diagnostic);
            Assert.IsNull(traces[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.BudgetExhausted, traces[1].Diagnostic);
            Assert.IsNull(traces[1].ResolvedValueJson);

            // Multi-environment server tag scoping: cross-env does NOT collide, within-env DOES collide
            var propsSource = Substitute.For<IPropertiesPersistentSource>();
            var serversSource = Substitute.For<IServersPersistentSource>();
            var daemonsSource = Substitute.For<IDaemonsPersistentSource>();
            var dbsSource = Substitute.For<IDatabasesPersistentSource>();
            var userPermsSource = Substitute.For<IUserPermsPersistentSource>();
            var containersSource = Substitute.For<IContainersPersistentSource>();
            var cloudSource = Substitute.For<ICloudResourcesPersistentSource>();
            var apisSource = Substitute.For<IApiRegistrationsPersistentSource>();
            var envsSource = Substitute.For<IEnvironmentsPersistentSource>();

            envsSource.GetEnvironments(user).Returns(new[]
            {
                new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "ENV-1" },
                new EnvironmentApiModel { EnvironmentId = 2, EnvironmentName = "ENV-2" }
            });
            serversSource.GetServersForEnvId(1).Returns(new[]
            {
                new ServerApiModel { Name = "SRV-1", Tags = new[] { "App Server" } }
            });
            serversSource.GetServersForEnvId(2).Returns(new[]
            {
                new ServerApiModel { Name = "SRV-2", Tags = new[] { "App_Server" } }
            });

            var realScopeResolver = new VariableScopeOptionsResolver(
                propsSource, serversSource, daemonsSource, dbsSource, userPermsSource, containersSource, cloudSource, apisSource, envsSource);

            var descriptors = realScopeResolver.GetGlobalScopeOptionDescriptors(user);
            var appServerDesc = descriptors.Single(d => d.TokenName == "ServerNames_App_Server");
            Assert.IsFalse(appServerDesc.HasCollision);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() =>
                realScopeResolver.GetGlobalScopeOptionDescriptors(user, cts.Token));
        }
    }
}
