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
                new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "ENV-1", UserEditable = true },
                new EnvironmentApiModel { EnvironmentId = 2, EnvironmentName = "ENV-2", UserEditable = true }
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

        [TestMethod]
        public void FiveModelHardening_Evaluator_Tracer_DependencyFinder_AndScopeAuth()
        {
            // 1. SafeExpressionPreviewEvaluator: doubled braces, raw interpolated strings,
            //    Convert.ToString(null), unhandled unary/conditional target type, cancellation.
            var evaluator = new SafeExpressionPreviewEvaluator();
            var braceRes = evaluator.Evaluate("fn:$\"{{{1}}}\"");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, braceRes.Status);
            Assert.AreEqual("{1}", braceRes.Value);

            var rawInterpRes = evaluator.Evaluate("fn:$\"\"\"hello\"\"\"");
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, rawInterpRes.Status);

            var nullConvertRes = evaluator.Evaluate("fn:System.Convert.ToString((object)null) == null");
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, nullConvertRes.Status);

            var coerceDeferredRes = evaluator.Evaluate("fn:~(true ? 1 : 2u)");
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, coerceDeferredRes.Status);

            using (var cancelledCts = new CancellationTokenSource())
            {
                cancelledCts.Cancel();
                Assert.ThrowsExactly<OperationCanceledException>(() =>
                    evaluator.Evaluate("fn:1+1", cancelledCts.Token));
            }

            // 2. VariableResolver.RawLocalProperties returns raw fn: values without invoking CSharpScript
            var rawResolver = new VariableResolver(
                Substitute.For<IPropertyValuesPersistentSource>(),
                Substitute.For<ILoggerFactory>(),
                Substitute.For<IPropertyEvaluator>());
            rawResolver.SetPropertyValue("DangerousFn", new Dorc.ApiModel.MonitorRunnerApi.VariableValue { Value = "fn:System.Environment.Exit(1)", Type = typeof(string) });
            var rawProps = rawResolver.RawLocalProperties();
            Assert.IsTrue(rawProps.TryGetValue("DangerousFn", out var dangerousFnValue));
            Assert.AreEqual("fn:System.Environment.Exit(1)", dangerousFnValue.Value);

            // 3. PropertyResolutionTracer: prod config first-match wins, EnvOwnerEmails overlay
            //    doesn't poison cache, and per-request expression cap defers after 32 distinct expressions.
            var propValuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            var scopeResolver = Substitute.For<IVariableScopeOptionsResolver>();
            var configSource = Substitute.For<IConfigValuesPersistentSource>();
            var roleChecker = Substitute.For<Dorc.PersistentData.IRolePrivilegesChecker>();
            var snapshotCache = new PreviewSnapshotCache();
            var adminUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "admin") }, "Test"));
            roleChecker.IsAdmin(adminUser).Returns(true);

            var exprProps = new List<PropertyValueDto>();
            var propNames = new List<string> { "SharedCfg", PropertyValueScopeOptionsFixed.EnvOwnerEmails };
            for (var i = 0; i < 34; i++)
            {
                var pName = $"Expr_{i}";
                propNames.Add(pName);
                exprProps.Add(new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = pName, Secure = false, IsArray = false },
                    Value = $"fn:{i}+1"
                });
            }
            // Add a duplicate expression to exercise cache hit
            propNames.Add("Expr_Dup");
            exprProps.Add(new PropertyValueDto
            {
                Property = new PropertyApiModel { Name = "Expr_Dup", Secure = false, IsArray = false },
                Value = "fn:0+1"
            });

            propValuesSource.GetGlobalProperties().Returns(Array.Empty<PropertyValueDto>());
            propValuesSource.GetEnvironmentProperties("PROD-1", null).Returns(exprProps.ToArray());
            configSource.GetAllConfigValues(false).Returns(new[]
            {
                new ConfigValueApiModel { Key = "SharedCfg", Value = "first-wins", IsForProd = null },
                new ConfigValueApiModel { Key = "SharedCfg", Value = "second-ignored", IsForProd = true }
            });

            var tracer = new PropertyResolutionTracer(
                propValuesSource,
                scopeResolver,
                configSource,
                securityPrivilegesChecker: null,
                propertyEncryptor: null,
                rolePrivilegesChecker: roleChecker,
                snapshotCache: snapshotCache);

            var envWithoutOwners = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "PROD-1",
                EnvironmentIsProd = true,
                Details = new EnvironmentDetailsApiModel()
            };
            var firstTrace = tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel { EnvironmentName = "PROD-1", PropertyNames = propNames },
                envWithoutOwners,
                adminUser).ToDictionary(t => t.PropertyName, StringComparer.OrdinalIgnoreCase);

            Assert.AreEqual("\"first-wins\"", firstTrace["SharedCfg"].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, firstTrace["Expr_0"].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, firstTrace["Expr_Dup"].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, firstTrace["Expr_33"].Diagnostic);

            // Request 2 with enriched owner emails must NOT be poisoned by request 1's cached base snapshot
            var envWithOwners = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "PROD-1",
                EnvironmentIsProd = true,
                Details = new EnvironmentDetailsApiModel
                {
                    EnvironmentOwnerEmails = new List<string> { "owner@sefe.eu" }
                }
            };
            var secondTrace = tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    EnvironmentName = "PROD-1",
                    PropertyNames = new List<string> { PropertyValueScopeOptionsFixed.EnvOwnerEmails }
                },
                envWithOwners,
                adminUser);
            Assert.AreEqual("\"owner@sefe.eu\"", secondTrace[0].ResolvedValueJson);

            // 4. VariableDependencyFinder: "Default" env vs global scope dedup, JSON array unicode escape,
            //    unauthorized env filtering, and MaxReferences cap.
            var propsSource = Substitute.For<IPropertiesPersistentSource>();
            propsSource.GetProperty("DbHost").Returns(new PropertyApiModel { Name = "DbHost" });
            var envsSource = Substitute.For<IEnvironmentsPersistentSource>();
            var secChecker = Substitute.For<Dorc.Core.Interfaces.ISecurityPrivilegesChecker>();
            var nonAdminUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "dev") }, "Test"));
            roleChecker.IsAdmin(nonAdminUser).Returns(false);

            envsSource.GetEnvironments(nonAdminUser).Returns(new[]
            {
                new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "Default", UserEditable = true },
                new EnvironmentApiModel { EnvironmentId = 2, EnvironmentName = "SecretProd", UserEditable = false, IsOwner = false }
            });
            secChecker.CanModifyEnvironment(nonAdminUser, "SecretProd").Returns(false);

            var allValues = new[]
            {
                new PropertyValueDto
                {
                    Id = 1,
                    Property = new PropertyApiModel { Name = "ConnStr", Secure = false, IsArray = false },
                    PropertyValueFilter = "",
                    Value = "$DbHost$"
                },
                new PropertyValueDto
                {
                    Id = 2,
                    Property = new PropertyApiModel { Name = "ConnStr", Secure = false, IsArray = false },
                    PropertyValueFilter = "Default",
                    Value = "$DbHost$"
                },
                new PropertyValueDto
                {
                    Id = 3,
                    Property = new PropertyApiModel { Name = "JsonArr", Secure = false, IsArray = true },
                    PropertyValueFilter = "",
                    Value = "[\"\\u0024DbHost\\u0024\"]"
                },
                new PropertyValueDto
                {
                    Id = 4,
                    Property = new PropertyApiModel { Name = "HiddenRef", Secure = false, IsArray = false },
                    PropertyValueFilter = "SecretProd",
                    Value = "$DbHost$"
                }
            };
            propValuesSource.GetNonSecurePropertyValuesAfterId(0, 500, "DbHost").Returns(allValues);
            propValuesSource.GetNonSecurePropertyValuesAfterId(4, 500, "DbHost").Returns(Array.Empty<PropertyValueDto>());

            var finder = new VariableDependencyFinder(
                propsSource,
                propValuesSource,
                Substitute.For<ILogger<VariableDependencyFinder>>(),
                envsSource,
                secChecker,
                roleChecker);
            var depResult = finder.FindDependents("DbHost", nonAdminUser);
            Assert.IsTrue(depResult.Response.IsComplete);
            // Both global ConnStr and "Default"-env ConnStr are preserved, plus JsonArr; SecretProd is filtered out
            Assert.HasCount(3, depResult.Response.Items);
            Assert.IsFalse(depResult.Response.Items.Any(r => r.PropertyName == "HiddenRef"));
            Assert.IsTrue(depResult.Response.Items.Any(r => r.PropertyName == "JsonArr"));

            // MaxReferences cap sets IsComplete = false
            var page1 = Enumerable.Range(1, 500).Select(i => new PropertyValueDto
            {
                Id = i,
                Property = new PropertyApiModel { Name = $"Many_{i}", Secure = false, IsArray = false },
                PropertyValueFilter = "",
                Value = "$DbHost$"
            }).ToArray();
            var page2 = Enumerable.Range(501, 500).Select(i => new PropertyValueDto
            {
                Id = i,
                Property = new PropertyApiModel { Name = $"Many_{i}", Secure = false, IsArray = false },
                PropertyValueFilter = "",
                Value = "$DbHost$"
            }).ToArray();
            var page3 = Enumerable.Range(1001, 5).Select(i => new PropertyValueDto
            {
                Id = i,
                Property = new PropertyApiModel { Name = $"Many_{i}", Secure = false, IsArray = false },
                PropertyValueFilter = "",
                Value = "$DbHost$"
            }).ToArray();
            propValuesSource.GetNonSecurePropertyValuesAfterId(0, 500, "DbHost").Returns(page1);
            propValuesSource.GetNonSecurePropertyValuesAfterId(500, 500, "DbHost").Returns(page2);
            propValuesSource.GetNonSecurePropertyValuesAfterId(1000, 500, "DbHost").Returns(page3);
            var capped = finder.FindDependents("DbHost", nonAdminUser);
            Assert.IsFalse(capped.Response.IsComplete);
            Assert.HasCount(1000, capped.Response.Items);

            // 5. VariableScopeOptionsResolver excludes unauthorized environments
            var serversSource = Substitute.For<IServersPersistentSource>();
            serversSource.GetServersForEnvId(1).Returns(new[] { new ServerApiModel { Name = "ALLOWED-1", Tags = new[] { "AllowedTag" } } });
            serversSource.GetServersForEnvId(2).Returns(new[] { new ServerApiModel { Name = "SECRET-1", Tags = new[] { "SecretTag" } } });
            var scopeResolverWithAuth = new VariableScopeOptionsResolver(
                propsSource,
                serversSource,
                Substitute.For<IDaemonsPersistentSource>(),
                Substitute.For<IDatabasesPersistentSource>(),
                Substitute.For<IUserPermsPersistentSource>(),
                Substitute.For<IContainersPersistentSource>(),
                Substitute.For<ICloudResourcesPersistentSource>(),
                Substitute.For<IApiRegistrationsPersistentSource>(),
                envsSource,
                secChecker,
                roleChecker);
            var scopedDescs = scopeResolverWithAuth.GetGlobalScopeOptionDescriptors(nonAdminUser)
                .Select(d => d.TokenName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("ServerNames_AllowedTag", scopedDescs);
            Assert.DoesNotContain("ServerNames_SecretTag", scopedDescs);

            // 6. Round 4 convergence hardening:
            //    a) string.Concat(null) and string.Join(",", null) defer instead of returning ""
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, evaluator.Evaluate("fn:string.Concat(null)").Status);
            Assert.AreEqual(ExpressionPreviewStatus.Deferred, evaluator.Evaluate("fn:string.Join(\",\", null)").Status);

            //    b) fn:$"api-{1+1}" (C# interpolated string) evaluates in PropertyResolutionTracer
            //       and array ConfigValue preserves StringArray type
            var r4PropsSource = Substitute.For<IPropertyValuesPersistentSource>();
            var r4ConfigSource = Substitute.For<IConfigValuesPersistentSource>();
            r4PropsSource.GetGlobalProperties().Returns(Array.Empty<PropertyValueDto>());
            r4PropsSource.GetEnvironmentProperties("R4-ENV", null).Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "InterpExpr", Secure = false, IsArray = false },
                    Value = "fn:$\"api-{1+1}\""
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "Regions", Secure = false, IsArray = true },
                    Value = "[\"north\"]"
                }
            });
            r4ConfigSource.GetAllConfigValues(false).Returns(new[]
            {
                new ConfigValueApiModel { Key = "Regions", Value = "[\"east\",\"west\"]", IsForProd = false }
            });
            var r4Tracer = new PropertyResolutionTracer(
                r4PropsSource, scopeResolver, r4ConfigSource, null, null, roleChecker, new PreviewSnapshotCache());
            var r4Traces = r4Tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    EnvironmentName = "R4-ENV",
                    PropertyNames = new List<string> { "InterpExpr", "Regions" }
                },
                new EnvironmentApiModel { EnvironmentName = "R4-ENV", EnvironmentIsProd = false },
                adminUser).ToDictionary(t => t.PropertyName, StringComparer.OrdinalIgnoreCase);
            Assert.AreEqual("\"api-2\"", r4Traces["InterpExpr"].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionValueType.StringArray, r4Traces["Regions"].ValueType);
            Assert.AreEqual("[\"east\",\"west\"]", r4Traces["Regions"].ResolvedValueJson);

            //    c) Global preview snapshot cache keys by stable oid/sub, not display Name
            var sharedCache = new PreviewSnapshotCache();
            var globalScopeResolver = Substitute.For<IVariableScopeOptionsResolver>();
            var userA = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "Alex Lee"),
                new Claim("oid", "oid-alex-1")
            }, "Test"));
            var userB = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "Alex Lee"),
                new Claim("oid", "oid-alex-2")
            }, "Test"));
            var anonUser = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "Alex Lee")
            }, "Test"));
            globalScopeResolver.GetGlobalScopeOptionDescriptors(userA).Returns(new[]
            {
                new ScopeOptionDescriptorApiModel { TokenName = "ServerNames_Web", SampleValue = "web-01" }
            });
            globalScopeResolver.GetGlobalScopeOptionDescriptors(userB).Returns(Array.Empty<ScopeOptionDescriptorApiModel>());
            globalScopeResolver.GetGlobalScopeOptionDescriptors(anonUser).Returns(Array.Empty<ScopeOptionDescriptorApiModel>());
            var globalTracer = new PropertyResolutionTracer(
                r4PropsSource, globalScopeResolver, null, null, null, roleChecker, sharedCache);
            var traceA = globalTracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel { PropertyNames = new List<string> { "ServerNames_Web" } },
                null,
                userA);
            var traceB = globalTracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel { PropertyNames = new List<string> { "ServerNames_Web" } },
                null,
                userB);
            var traceAnon = globalTracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel { PropertyNames = new List<string> { "ServerNames_Web" } },
                null,
                anonUser);
            Assert.AreEqual("\"web-01\"", traceA[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionSource.Unresolved, traceB[0].Source);
            Assert.AreEqual(PropertyResolutionSource.Unresolved, traceAnon[0].Source);
        }

        [TestMethod]
        public void Round5ConvergenceHardening_CacheCaseSensitivity_MetadataOverlays_FnParity_AndOverloadDispatch()
        {
            // 1. PreviewSnapshotCache compares principal keys with Ordinal (case-sensitive subjects)
            var cache = new PreviewSnapshotCache();
            var upperSub = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "AbC") }, "Test"));
            var lowerSub = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "abc") }, "Test"));
            var keyUpper = PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(upperSub, isAdmin: false)!;
            var keyLower = PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(lowerSub, isAdmin: false)!;
            cache.Set(keyUpper, "upper-val", TimeSpan.FromMinutes(1));
            Assert.IsFalse(cache.TryGet<string>(keyLower, out _));
            Assert.IsTrue(cache.TryGet<string>(keyUpper, out var hit) && hit == "upper-val");

            // 2. SafeExpressionPreviewEvaluator: Join slice/generic overloads defer; Math.Min/Max preserve CLR tie semantics
            var evaluator = new SafeExpressionPreviewEvaluator();
            Assert.AreEqual(
                ExpressionPreviewStatus.Deferred,
                evaluator.Evaluate("fn:string.Join(\",\", (string[]?)null, 0, 1)").Status);
            Assert.AreEqual(
                ExpressionPreviewStatus.Deferred,
                evaluator.Evaluate("fn:string.Join<char>(\"-\", \"abc\")").Status);
            var decMin = evaluator.Evaluate("fn:System.Math.Min(1.00m, 1.0m).ToString()");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, decMin.Status);
            Assert.AreEqual("1.0", decMin.Value);
            var dblMax = evaluator.Evaluate("fn:System.Math.Max(-0.0, 0.0).ToString()");
            Assert.AreEqual(ExpressionPreviewStatus.Evaluated, dblMax.Status);
            Assert.AreEqual("0", dblMax.Value);

            // 3. PropertyResolutionTracer:
            //    - ConfigValue overlay over Secure DB property stays redacted even for admin
            //    - Built-in overlay over IsArray DB property wraps scalar into string[]
            //    - Child compile error keeps parent literal token instead of interpolating broken source
            //    - Missing token inside fn: still evaluates the fn: expression while keeping MissingInScope diagnostic
            var propsSource = Substitute.For<IPropertyValuesPersistentSource>();
            propsSource.GetGlobalProperties().Returns(Array.Empty<PropertyValueDto>());
            propsSource.GetEnvironmentProperties("R5-ENV", null).Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "SecretCfg", Secure = true, IsArray = false },
                    PropertyValueFilter = "R5-ENV",
                    Value = "enc"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "EnvironmentName", Secure = false, IsArray = true },
                    PropertyValueFilter = "R5-ENV",
                    Value = "[\"fallback\"]"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "Broken", Secure = false, IsArray = false },
                    PropertyValueFilter = "R5-ENV",
                    Value = "fn:1 +"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "ParentOfBroken", Secure = false, IsArray = false },
                    PropertyValueFilter = "R5-ENV",
                    Value = "prefix-$Broken$"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "MissingInFn", Secure = false, IsArray = false },
                    PropertyValueFilter = "R5-ENV",
                    Value = "fn:\"$DoesNotExist$\""
                }
            });

            var configSource = Substitute.For<IConfigValuesPersistentSource>();
            configSource.GetAllConfigValues(false).Returns(new[]
            {
                new ConfigValueApiModel { Key = "SecretCfg", Value = "fn:1+1", Secure = false, IsForProd = null }
            });

            var roleChecker = Substitute.For<Dorc.PersistentData.IRolePrivilegesChecker>();
            var adminUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("oid", "r5-admin") }, "Test"));
            roleChecker.IsAdmin(adminUser).Returns(true);

            var scopeResolver = Substitute.For<IVariableScopeOptionsResolver>();
            var tracer = new PropertyResolutionTracer(
                propsSource, scopeResolver, configSource, null, null, roleChecker, new PreviewSnapshotCache());

            var traces = tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    EnvironmentName = "R5-ENV",
                    PropertyNames = new List<string>
                    {
                        "SecretCfg",
                        "EnvironmentName",
                        "ParentOfBroken",
                        "MissingInFn"
                    }
                },
                new EnvironmentApiModel { EnvironmentName = "R5-ENV", EnvironmentIsProd = false },
                adminUser).ToDictionary(t => t.PropertyName, StringComparer.OrdinalIgnoreCase);

            Assert.IsTrue(traces["SecretCfg"].IsSecure);
            Assert.AreEqual(PropertyResolutionDiagnostic.Redacted, traces["SecretCfg"].Diagnostic);
            Assert.AreEqual($"\"{RequestPropertyRedaction.Marker}\"", traces["SecretCfg"].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionValueType.StringArray, traces["EnvironmentName"].ValueType);
            Assert.AreEqual("[\"R5-ENV\"]", traces["EnvironmentName"].ResolvedValueJson);

            Assert.AreEqual("\"prefix-$Broken$\"", traces["ParentOfBroken"].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionCompileError, traces["ParentOfBroken"].Diagnostic);

            Assert.AreEqual("\"$DoesNotExist$\"", traces["MissingInFn"].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, traces["MissingInFn"].Diagnostic);

            // 4. Round 6 edge cases:
            //    - Untrimmed subjects "alpha" vs "alpha " produce distinct principal keys
            var subAlpha = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "alpha") }, "Test"));
            var subAlphaSpace = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "alpha ") }, "Test"));
            Assert.AreNotEqual(
                PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(subAlpha, false),
                PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(subAlphaSpace, false));

            //    - Enriched EnvOwnerEmails preserves Secure + IsArray metadata; array element compile error fails whole array;
            //      nested fn: evaluates on broken child and preserves literal parent when inner fn: fails compilation
            var r6PropsSource = Substitute.For<IPropertyValuesPersistentSource>();
            r6PropsSource.GetGlobalProperties().Returns(Array.Empty<PropertyValueDto>());
            r6PropsSource.GetEnvironmentProperties("R6-ENV", null).Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = PropertyValueScopeOptionsFixed.EnvOwnerEmails, Secure = true, IsArray = true },
                    PropertyValueFilter = "R6-ENV",
                    Value = "enc"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "Broken", Secure = false, IsArray = false },
                    PropertyValueFilter = "R6-ENV",
                    Value = "fn:1 +"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "LenOfBroken", Secure = false, IsArray = false },
                    PropertyValueFilter = "R6-ENV",
                    Value = "fn:\"$Broken$\".Length"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "BadFn", Secure = false, IsArray = false },
                    PropertyValueFilter = "R6-ENV",
                    Value = "fn:\"$Missing$\" +"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "OuterOfBadFn", Secure = false, IsArray = false },
                    PropertyValueFilter = "R6-ENV",
                    Value = "outer-$BadFn$"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "ArrWithBroken", Secure = false, IsArray = true },
                    PropertyValueFilter = "R6-ENV",
                    Value = "[\"ok\",\"fn:1 +\"]"
                },
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "ParentOfArr", Secure = false, IsArray = false },
                    PropertyValueFilter = "R6-ENV",
                    Value = "parent-$ArrWithBroken$"
                }
            });
            var r6Tracer = new PropertyResolutionTracer(
                r6PropsSource, scopeResolver, null, null, null, roleChecker, new PreviewSnapshotCache());
            var r6Env = new EnvironmentApiModel
            {
                EnvironmentName = "R6-ENV",
                Details = new EnvironmentDetailsApiModel { EnvironmentOwnerEmails = new List<string> { "owner@example.test" } }
            };
            var r6Traces = r6Tracer.TraceProperties(
                new PropertyResolutionPreviewRequestApiModel
                {
                    EnvironmentName = "R6-ENV",
                    PropertyNames = new List<string>
                    {
                        PropertyValueScopeOptionsFixed.EnvOwnerEmails,
                        "LenOfBroken",
                        "OuterOfBadFn",
                        "ArrWithBroken",
                        "ParentOfArr"
                    }
                },
                r6Env,
                adminUser).ToDictionary(t => t.PropertyName, StringComparer.OrdinalIgnoreCase);

            Assert.IsTrue(r6Traces[PropertyValueScopeOptionsFixed.EnvOwnerEmails].IsSecure);
            Assert.AreEqual(PropertyResolutionDiagnostic.Redacted, r6Traces[PropertyValueScopeOptionsFixed.EnvOwnerEmails].Diagnostic);
            Assert.AreEqual("8", r6Traces["LenOfBroken"].ResolvedValueJson);
            Assert.AreEqual("\"outer-$BadFn$\"", r6Traces["OuterOfBadFn"].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionCompileError, r6Traces["ArrWithBroken"].Diagnostic);
            Assert.AreEqual("\"parent-$ArrWithBroken$\"", r6Traces["ParentOfArr"].ResolvedValueJson);
        }
    }
}
