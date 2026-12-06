using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Interfaces;
using Dorc.Core.Lamar;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class PropertyResolutionTracerTests
    {
        private IPropertyValuesPersistentSource _propertyValuesSource = null!;
        private IVariableScopeOptionsResolver _scopeOptionsResolver = null!;
        private IConfigValuesPersistentSource _configValuesSource = null!;
        private ISecurityPrivilegesChecker _securityChecker = null!;
        private IPropertyEncryptor _propertyEncryptor = null!;
        private IRolePrivilegesChecker _roleChecker = null!;
        private PropertyResolutionTracer _tracer = null!;
        private ClaimsPrincipal _user = null!;

        [TestInitialize]
        public void Setup()
        {
            _propertyValuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            _scopeOptionsResolver = Substitute.For<IVariableScopeOptionsResolver>();
            _configValuesSource = Substitute.For<IConfigValuesPersistentSource>();
            _securityChecker = Substitute.For<ISecurityPrivilegesChecker>();
            _propertyEncryptor = Substitute.For<IPropertyEncryptor>();
            _roleChecker = Substitute.For<IRolePrivilegesChecker>();
            _user = new ClaimsPrincipal(new ClaimsIdentity("TestAuth"));

            _propertyValuesSource.GetGlobalProperties().Returns(Array.Empty<PropertyValueDto>());
            _propertyValuesSource.GetEnvironmentProperties(Arg.Any<string>(), Arg.Any<string>())
                .Returns(Array.Empty<PropertyValueDto>());
            _configValuesSource.GetAllConfigValues(false).Returns(Array.Empty<ConfigValueApiModel>());
            _roleChecker.IsAdmin(_user).Returns(true);

            _tracer = new PropertyResolutionTracer(
                _propertyValuesSource,
                _scopeOptionsResolver,
                _configValuesSource,
                _securityChecker,
                _propertyEncryptor,
                _roleChecker);
        }

        [TestMethod]
        public void TraceProperties_EmptyOrNullPropertyNames_ReturnsEmptyList()
        {
            var twoArgTracer = new PropertyResolutionTracer(_propertyValuesSource, _scopeOptionsResolver);
            Assert.AreEqual(0, twoArgTracer.TraceProperties(null!, null, _user).Count);
            Assert.AreEqual(0, twoArgTracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel { PropertyNames = null! }, null, _user).Count);

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV",
                PropertyNames = new List<string>()
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(0, result.Count);
            Assert.AreEqual("DEV", request.EnvironmentName);
        }

        [TestMethod]
        public void TraceProperties_DeduplicatesCaseInsensitively()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("PropA", "ValA")
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "  PropA ", "PropA", "propa", "", "   " }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("PropA", result[0].PropertyName);
            Assert.AreEqual("ValA", result[0].RawValue);
            Assert.AreEqual("\"ValA\"", result[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionSource.GlobalDefault, result[0].Source);
            Assert.AreEqual("Default", result[0].ScopeName);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[0].Diagnostic);
            Assert.AreEqual(PropertyResolutionValueType.String, result[0].ValueType);
            Assert.IsFalse(result[0].IsSecure);
            Assert.IsTrue(result[0].ResolutionChain.Count > 0);
        }

        [TestMethod]
        public void TraceProperties_GlobalFallbackInEnvironmentContext_MarksFallbackToDefault()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("GlobalOnly", "DefaultVal", isArray: true),
                MakeProperty("SecureGlobal", "CipherText", secure: true)
            });

            var env = new EnvironmentApiModel
            {
                EnvironmentName = "UAT-01",
                EnvironmentSecure = false,
                EnvironmentIsProd = false
            };

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "UAT-01",
                PropertyNames = new List<string> { "GlobalOnly", "SecureGlobal" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(2, result.Count);
            Assert.AreEqual(PropertyResolutionSource.GlobalDefault, result[0].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[0].Diagnostic);
            Assert.AreEqual(PropertyResolutionValueType.StringArray, result[0].ValueType);

            Assert.AreEqual(PropertyResolutionSource.GlobalDefault, result[1].Source);
            Assert.IsTrue(result[1].IsSecure);
            Assert.AreEqual("[REDACTED]", result[1].RawValue);
            Assert.AreEqual("\"[REDACTED]\"", result[1].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_SecureEnvironment_ExcludesGlobalDefaults()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("GlobalProp", "ShouldNotBeLoaded")
            });

            var env = new EnvironmentApiModel
            {
                EnvironmentName = "PROD-SEC",
                EnvironmentSecure = true,
                EnvironmentIsProd = true
            };

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "PROD-SEC",
                PropertyNames = new List<string> { "GlobalProp", "IsProd", "EnvironmentName" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(PropertyResolutionSource.Unresolved, result[0].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, result[0].Diagnostic);
            Assert.IsNull(result[0].ScopeName);

            Assert.AreEqual(PropertyResolutionSource.Unresolved, result[1].Source);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[2].Source);
            Assert.AreEqual("\"PROD-SEC\"", result[2].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_EnvironmentAndAncestorScopes_PrecedenceAndClassification()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("ConnStr", "GlobalConn")
            });
            _propertyValuesSource.GetEnvironmentProperties("QA-CHILD", null).Returns(new[]
            {
                MakeProperty("ConnStr", "ParentConn", filter: "QA-PARENT"),
                MakeProperty("DirectProp", "ChildVal", filter: "QA-CHILD"),
                MakeProperty("NullFilterProp", @"[""plain-item-1"",""plain-item-2""]", filter: null, isArray: true),
                MakeProperty("SecureEnvProp", "Encrypted", filter: "QA-CHILD", secure: true)
            });

            var env = new EnvironmentApiModel { EnvironmentName = "QA-CHILD" };
            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "QA-CHILD",
                PropertyNames = new List<string> { "ConnStr", "DirectProp", "NullFilterProp", "SecureEnvProp" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(PropertyResolutionSource.AncestorEnvironmentScope, result[0].Source);
            Assert.AreEqual("QA-PARENT", result[0].ScopeName);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[0].Diagnostic);

            Assert.AreEqual(PropertyResolutionSource.EnvironmentScope, result[1].Source);
            Assert.AreEqual("QA-CHILD", result[1].ScopeName);

            Assert.AreEqual(PropertyResolutionSource.EnvironmentScope, result[2].Source);
            Assert.AreEqual("QA-CHILD", result[2].ScopeName);
            Assert.AreEqual(PropertyResolutionValueType.StringArray, result[2].ValueType);
            Assert.AreEqual(@"[""plain-item-1"",""plain-item-2""]", result[2].ResolvedValueJson);

            Assert.IsTrue(result[3].IsSecure);
            Assert.AreEqual("[REDACTED]", result[3].RawValue);
        }

        [TestMethod]
        public void TraceProperties_BuiltInScopeOptions_CapturesStringArrayAndComplexObjectsAndHandlesExceptions()
        {
            var serverObj = new VariableValueServers { Name = "srv-01.local", OsName = "Win2022" };
            _scopeOptionsResolver.When(r => r.SetPropertyValues(Arg.Any<IVariableResolver>(), Arg.Any<EnvironmentApiModel>()))
                .Do(call =>
                {
                    var resolver = call.Arg<IVariableResolver>();
                    _ = resolver.PropertiesLoaded();
                    _ = resolver.LocalProperties();
                    _ = resolver.LoadProperties();
                    _ = resolver.GetPropertyValue("Anything");
                    resolver.SetRequestSuppliedPropertyValue("EndurFileShare", @"\\files\share");
                    resolver.SetPropertyValue("ServerNames_App", new VariableValue
                    {
                        Value = new[] { "srv-01", "srv-02" },
                        Type = typeof(string[])
                    });
                    resolver.SetPropertyValue("AllServers", new VariableValue
                    {
                        Value = serverObj,
                        Type = typeof(VariableValueServers)
                    });
                    resolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvOwnerEmails, new VariableValue
                    {
                        Value = new[] { "owner1@dorc.local", "owner2@dorc.local" },
                        Type = typeof(string[])
                    });
                });

            var env = new EnvironmentApiModel { EnvironmentName = "DEV-01" };
            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV-01",
                PropertyNames = new List<string>
                {
                    "EndurFileShare",
                    "ServerNames_App",
                    "AllServers",
                    PropertyValueScopeOptionsFixed.EnvOwnerEmails
                }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[0].Source);
            Assert.AreEqual(PropertyResolutionValueType.String, result[0].ValueType);
            Assert.AreEqual(@"""\\\\files\\share""", result[0].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[1].Source);
            Assert.AreEqual(PropertyResolutionValueType.StringArray, result[1].ValueType);
            Assert.AreEqual(@"[""srv-01"",""srv-02""]", result[1].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[2].Source);
            Assert.AreEqual(PropertyResolutionValueType.Object, result[2].ValueType);
            StringAssert.Contains(result[2].ResolvedValueJson, "srv-01.local");

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[3].Source);
            Assert.AreEqual(PropertyResolutionValueType.String, result[3].ValueType);
            Assert.AreEqual(@"""owner1@dorc.local;owner2@dorc.local""", result[3].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_ScopeOptionsResolverThrows_ContinuesGracefully()
        {
            _scopeOptionsResolver.When(r => r.SetPropertyValues(Arg.Any<IVariableResolver>(), Arg.Any<EnvironmentApiModel>()))
                .Do(_ => throw new InvalidOperationException("Duplicate server tag"));

            var env = new EnvironmentApiModel { EnvironmentName = "BROKEN-ENV" };
            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "BROKEN-ENV",
                PropertyNames = new List<string> { "EnvironmentName", "IsProd" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(2, result.Count);
            Assert.AreEqual("\"BROKEN-ENV\"", result[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[0].Diagnostic);
            Assert.AreEqual("Duplicate server tag", result[0].ScopeResolutionError);

            Assert.AreEqual(PropertyResolutionSource.Unresolved, result[1].Source);
            Assert.AreEqual("Duplicate server tag", result[1].ScopeResolutionError);
        }

        [TestMethod]
        public void TraceProperties_GlobalScopeOptionsWithoutEnvironment_ResolvesDatabaseAndServerTagTokens()
        {
            _scopeOptionsResolver.GetGlobalScopeOptionDescriptors(Arg.Any<ClaimsPrincipal>()).Returns(new[]
            {
                new ScopeOptionDescriptorApiModel { TokenName = "DbServer_Audit_DB", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "SQL-AUDIT-01" },
                new ScopeOptionDescriptorApiModel { TokenName = "DbName_Audit_DB", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "END_DB_AUDIT" },
                new ScopeOptionDescriptorApiModel { TokenName = "ServerNames_App_Tier", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "APP-SRV-01" },
                new ScopeOptionDescriptorApiModel { TokenName = "ContainerNames_edge", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "trade-ingest-worker" },
                new ScopeOptionDescriptorApiModel { TokenName = "CloudResourceNames_messaging", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "sb-trading-ut2" },
                new ScopeOptionDescriptorApiModel { TokenName = "ApiRegistrationNames_rest", Kind = ScopeOptionDescriptorKind.ComponentTag, SampleValue = "trade-capture-api" },
                new ScopeOptionDescriptorApiModel { TokenName = PropertyValueScopeOptionsFixed.EndurFileShare, Kind = ScopeOptionDescriptorKind.Placeholder, Description = "Environment details file share" },
                new ScopeOptionDescriptorApiModel { TokenName = "NonStringGlobalScope", Kind = ScopeOptionDescriptorKind.BuiltIn, SampleValue = new[] { "s1" } },
                new ScopeOptionDescriptorApiModel { TokenName = "ShortBracket", Kind = ScopeOptionDescriptorKind.BuiltIn, SampleValue = "<>" },
                new ScopeOptionDescriptorApiModel { TokenName = "OpenBracketOnly", Kind = ScopeOptionDescriptorKind.BuiltIn, SampleValue = "<notClosed" },
                new ScopeOptionDescriptorApiModel { TokenName = "CloseBracketOnly", Kind = ScopeOptionDescriptorKind.BuiltIn, SampleValue = "notOpened>" }
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = null,
                PropertyNames = new List<string>
                {
                    "DbServer_Audit_DB",
                    "DbName_Audit_DB",
                    "ServerNames_App_Tier",
                    "ContainerNames_edge",
                    "CloudResourceNames_messaging",
                    "ApiRegistrationNames_rest",
                    PropertyValueScopeOptionsFixed.EndurFileShare,
                    "NonStringGlobalScope",
                    "ShortBracket",
                    "OpenBracketOnly",
                    "CloseBracketOnly"
                }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(11, result.Count);
            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[0].Source);
            Assert.AreEqual("Default", result[0].ScopeName);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[0].Diagnostic);
            Assert.IsTrue(result[0].IsPlaceholder);
            Assert.AreEqual("\"SQL-AUDIT-01\"", result[0].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[1].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[1].Diagnostic);
            Assert.AreEqual("\"END_DB_AUDIT\"", result[1].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[2].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[2].Diagnostic);
            Assert.AreEqual("\"APP-SRV-01\"", result[2].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[3].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[3].Diagnostic);
            Assert.AreEqual("\"trade-ingest-worker\"", result[3].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[4].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[4].Diagnostic);
            Assert.AreEqual("\"sb-trading-ut2\"", result[4].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[5].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[5].Diagnostic);
            Assert.AreEqual("\"trade-capture-api\"", result[5].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionSource.BuiltInScopeOption, result[6].Source);
            Assert.AreEqual("Default", result[6].ScopeName);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[6].Diagnostic);

            Assert.AreEqual(PropertyResolutionValueType.String, result[7].ValueType);
            Assert.AreEqual("<>", result[8].RawValue);
            Assert.AreEqual("<notClosed", result[9].RawValue);
            Assert.AreEqual("notOpened>", result[10].RawValue);
        }

        [TestMethod]
        public void TraceProperties_MultiHopInterpolationAndEscapedDollars_ResolvesCorrectly()
        {
            var longText = new string('x', 100);
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("Host", "db.internal"),
                MakeProperty("Port", "1433"),
                MakeProperty("AliasToHost", "$Host$"),
                MakeProperty("JdbcUrl", "jdbc:sqlserver://$AliasToHost$:$Port$;password=$$literal$$"),
                MakeProperty("LongProp", longText)
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "JdbcUrl", "AliasToHost", "LongProp" }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual("\"jdbc:sqlserver://db.internal:1433;password=$literal$\"", result[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[0].Diagnostic);
            Assert.IsTrue(result[0].ResolutionChain.Count >= 3);

            Assert.AreEqual("\"db.internal\"", result[1].ResolvedValueJson);
            StringAssert.EndsWith(result[2].ResolutionChain[0], "...");
        }

        [TestMethod]
        public void TraceProperties_MultiHopFallbackInEnv_MarksFallbackDiagnosticOnSingleTokenAlias()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("GlobalTarget", "TargetVal"),
                MakeProperty("GlobalAlias", "$GlobalTarget$")
            });

            var env = new EnvironmentApiModel { EnvironmentName = "DEV-01" };
            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV-01",
                PropertyNames = new List<string> { "GlobalAlias" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[0].Diagnostic);
            Assert.AreEqual("\"TargetVal\"", result[0].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_SingleTokenAliasToNonString_PreservesChildType()
        {
            _scopeOptionsResolver.When(r => r.SetPropertyValues(Arg.Any<IVariableResolver>(), Arg.Any<EnvironmentApiModel>()))
                .Do(call =>
                {
                    call.Arg<IVariableResolver>().SetPropertyValue("ServerNames_Web", new VariableValue
                    {
                        Value = new[] { "web-1", "web-2" },
                        Type = typeof(string[])
                    });
                    call.Arg<IVariableResolver>().SetPropertyValue("AllServers", new VariableValue
                    {
                        Value = new VariableValueServers { Name = "srv-01" },
                        Type = typeof(VariableValueServers)
                    });
                });

            _propertyValuesSource.GetEnvironmentProperties("DEV-01", null).Returns(new[]
            {
                MakeProperty("MyServers", "$ServerNames_Web$", filter: "DEV-01"),
                MakeProperty("ConcatWithArray", "prefix-$ServerNames_Web$", filter: "DEV-01"),
                MakeProperty("ConcatWithObject", "prefix-$AllServers$", filter: "DEV-01")
            });

            var env = new EnvironmentApiModel { EnvironmentName = "DEV-01" };
            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV-01",
                PropertyNames = new List<string> { "MyServers", "ConcatWithArray", "ConcatWithObject" }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual(PropertyResolutionValueType.StringArray, result[0].ValueType);
            Assert.AreEqual(@"[""web-1"",""web-2""]", result[0].ResolvedValueJson);

            // Runtime PropertyEvaluator joins string[] with "," in concatenation
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[1].Diagnostic);
            Assert.AreEqual("\"prefix-web-1,web-2\"", result[1].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionDiagnostic.NonStringInConcatenation, result[2].Diagnostic);
        }

        [TestMethod]
        public void TraceProperties_TransitiveSecretInInterpolation_RedactsEntireValue()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("DbPassword", "SuperSecret", secure: true),
                MakeProperty("ConnectionString", "Server=myserver;Password=$DbPassword$;")
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "ConnectionString" }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.IsTrue(result[0].IsSecure);
            Assert.AreEqual("[REDACTED]", result[0].RawValue);
            Assert.AreEqual("\"[REDACTED]\"", result[0].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_CircularReferenceAndDepthCap_DetectsCycleWithoutThrowing()
        {
            var props = new List<PropertyValueDto>
            {
                MakeProperty("CycleA", "$CycleB$"),
                MakeProperty("CycleB", "prefix-$CycleA$")
            };

            for (var i = 0; i <= 35; i++)
            {
                props.Add(MakeProperty($"Hop{i}", $"$Hop{i + 1}$"));
            }

            _propertyValuesSource.GetGlobalProperties().Returns(props.ToArray());

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "CycleA", "Hop0" }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(PropertyResolutionDiagnostic.CircularReference, result[0].Diagnostic);
            Assert.IsNull(result[0].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionDiagnostic.DepthLimitExceeded, result[1].Diagnostic);
            Assert.IsNull(result[1].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_ExpressionsAndRequestOverrides_DefersOrBlocksExecution()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("SafeExpr", "fn:System.DateTime.UtcNow.ToString()"),
                MakeProperty("ConcatSafeExpr", "fn:1 + $NormalProp$"),
                MakeProperty("NormalProp", "2"),
                MakeProperty("OverriddenProp", "SafeDefault"),
                MakeProperty("DependentExpr", "fn:Use($OverriddenProp$)"),
                MakeProperty("WrapperAroundExpr", "Result=$SafeExpr$"),
                MakeProperty("ExistingSecret", "Encrypted", secure: true)
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string>
                {
                    "SafeExpr",
                    "ConcatSafeExpr",
                    "DependentExpr",
                    "WrapperAroundExpr",
                    "DirectOverrideExpr",
                    "SensitiveOverride",
                    "ExistingSecret"
                },
                RequestOverrides = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "   ", PropertyValue = "Ignored" },
                    new RequestProperty { PropertyName = "OverriddenProp", PropertyValue = "Injected" },
                    new RequestProperty { PropertyName = "DirectOverrideExpr", PropertyValue = "fn:Evil()" },
                    new RequestProperty { PropertyName = "SensitiveOverride", PropertyValue = "TopSecret", IsSensitive = true },
                    new RequestProperty { PropertyName = "ExistingSecret", PropertyValue = "NewSecret", IsSensitive = false }
                }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[0].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.Ok, result[1].Diagnostic);
            Assert.AreEqual("3", result[1].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionValueType.Int32, result[1].ValueType);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionBlockedByOverride, result[2].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[3].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionBlockedByOverride, result[4].Diagnostic);
            Assert.AreEqual(PropertyResolutionSource.RequestOverride, result[4].Source);

            Assert.IsTrue(result[5].IsSecure);
            Assert.AreEqual("[REDACTED]", result[5].RawValue);

            Assert.IsTrue(result[6].IsSecure);
            Assert.AreEqual("[REDACTED]", result[6].RawValue);
        }

        [TestMethod]
        public void TraceProperties_SafeExpressionSandboxPreview_EvaluatesPureExpressionsAndDefersUnsafeOnes()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("EnvironmentNameWithUnderscores", "fn:\"$EnvironmentName$\".Replace(\" \",\"_\")"),
                MakeProperty("LowerTrimmedEnv", "fn:\"$EnvironmentName$\".Trim().Replace(\" \",\"-\").ToLower()"),
                MakeProperty("SharePathUsingEvaluatedExpr", @"\\files\$EnvironmentNameWithUnderscores$\drop"),
                MakeProperty("TierLabel", "fn:\"$EnvironmentName$\".StartsWith(\"Endur\", System.StringComparison.Ordinal) ? \"ENDUR\" : \"OTHER\""),
                MakeProperty("StringMethodsExpr", "fn:string.Join(\":\", \"a,b,c\".Split(',')) + \"-\" + \"42\".PadLeft(4, '0')"),
                MakeProperty("MathAndParseExpr", "fn:System.Math.Max(int.Parse(\"10\"), 4 * 5) - System.Math.Abs(-2)"),
                MakeProperty("AliasToMathExpr", "$MathAndParseExpr$"),
                MakeProperty("BlockedSafeLookingExpr", "fn:\"$OverriddenProp$\".ToUpper()"),
                MakeProperty("DeferredReflectionExpr", "fn:\"abc\".GetType().Assembly.Location"),
                MakeProperty("DeferredFileIoExpr", "fn:System.IO.File.ReadAllText(\"C:\\\\temp\\\\secret.txt\")"),
                MakeProperty("DeferredEnvironmentExpr", "fn:System.Environment.GetEnvironmentVariable(\"PATH\")"),
                MakeProperty("DeferredDivideByZeroExpr", "fn:10 / 0"),
                MakeProperty("DeferredOutOfBoundsExpr", "fn:\"abc\".Substring(10)"),
                MakeProperty("DeferredSyntaxErrorExpr", "fn:\"abc\".ToUpper(")
            });

            var env = new EnvironmentApiModel
            {
                EnvironmentName = "Endur DV 10",
                EnvironmentSecure = false,
                EnvironmentIsProd = false
            };

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "Endur DV 10",
                PropertyNames = new List<string>
                {
                    "EnvironmentNameWithUnderscores",
                    "LowerTrimmedEnv",
                    "SharePathUsingEvaluatedExpr",
                    "TierLabel",
                    "StringMethodsExpr",
                    "MathAndParseExpr",
                    "AliasToMathExpr",
                    "BlockedSafeLookingExpr",
                    "DirectBlockedSafeLookingOverride",
                    "DeferredReflectionExpr",
                    "DeferredFileIoExpr",
                    "DeferredEnvironmentExpr",
                    "DeferredDivideByZeroExpr",
                    "DeferredOutOfBoundsExpr",
                    "DeferredSyntaxErrorExpr"
                },
                RequestOverrides = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "OverriddenProp", PropertyValue = "injected" },
                    new RequestProperty { PropertyName = "DirectBlockedSafeLookingOverride", PropertyValue = "fn:\"abc\".ToUpper()" }
                }
            };

            var result = _tracer.TraceProperties(request, env, _user);

            Assert.AreEqual("\"Endur_DV_10\"", result[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionValueType.String, result[0].ValueType);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[0].Diagnostic);

            Assert.AreEqual("\"endur-dv-10\"", result[1].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[1].Diagnostic);

            Assert.AreEqual(@"""\\\\files\\Endur_DV_10\\drop""", result[2].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[2].Diagnostic);

            Assert.AreEqual("\"ENDUR\"", result[3].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[3].Diagnostic);

            Assert.AreEqual("\"a:b:c-0042\"", result[4].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[4].Diagnostic);

            Assert.AreEqual("18", result[5].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionValueType.Int32, result[5].ValueType);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[5].Diagnostic);

            Assert.AreEqual("18", result[6].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionValueType.Int32, result[6].ValueType);
            Assert.AreEqual(PropertyResolutionDiagnostic.FallbackToDefault, result[6].Diagnostic);

            // Request-influenced expressions must still be blocked even when using allowlisted methods
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionBlockedByOverride, result[7].Diagnostic);
            Assert.Contains("injected", result[7].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionBlockedByOverride, result[8].Diagnostic);
            Assert.Contains("ToUpper()", result[8].ResolvedValueJson);

            // Unsafe expressions defer; compile errors report ExpressionCompileError
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[9].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[10].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[11].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionCompileError, result[12].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[13].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, result[14].Diagnostic);
        }

        [TestMethod]
        public void TraceProperties_RuntimeOnlyAndUnclosedAndUnresolvedDependencies_ReportsDiagnostics()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("BrokenSyntax", "Hello $UnclosedToken"),
                MakeProperty("UsesMissing", "Path=$NonExistent$/bin"),
                MakeProperty("UsesRuntime", "$ScriptRoot$/deploy.ps1")
            });

            var request = new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string>
                {
                    "ScriptRoot",
                    "NonExistent",
                    "BrokenSyntax",
                    "UsesMissing",
                    "UsesRuntime"
                }
            };

            var result = _tracer.TraceProperties(request, null, _user);

            Assert.AreEqual(PropertyResolutionSource.RuntimeOnly, result[0].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[0].Diagnostic);

            Assert.AreEqual(PropertyResolutionSource.Unresolved, result[1].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, result[1].Diagnostic);

            Assert.AreEqual(PropertyResolutionDiagnostic.UnclosedToken, result[2].Diagnostic);
            Assert.AreEqual("\"Hello $UnclosedToken\"", result[2].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, result[3].Diagnostic);
            Assert.AreEqual("\"Path=$NonExistent$/bin\"", result[3].ResolvedValueJson);

            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, result[4].Diagnostic);
            Assert.AreEqual("\"$ScriptRoot$/deploy.ps1\"", result[4].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_ReadSecretsPermissionAndConfigValueFallbacks_BehavesCorrectly()
        {
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("GlobalSec", "EncGlobal", secure: true),
                MakeProperty("GlobalSecArray", "[\"EncArr1\",\"EncArr2\"]", secure: true, isArray: true),
                MakeProperty("ExistingProp", "FromGlobal"),
                MakeProperty("BuildNumber", "StoredBuildToIgnore")
            });
            _propertyValuesSource.GetEnvironmentProperties("QA-CHILD", null).Returns(new[]
            {
                MakeProperty("DirectSec", "EncDirect", filter: "QA-CHILD", secure: true),
                MakeProperty("DirectSecWithTokens", "EncSecretWithTokens", filter: "QA-CHILD", secure: true),
                MakeProperty("AncestorSecAllowed", "EncAncestorOk", filter: "QA-PARENT", secure: true),
                MakeProperty("AncestorSecDenied", "EncAncestorNo", filter: "QA-LOCKED-PARENT", secure: true),
                MakeProperty("UsesDecryptedSecret", "conn=$DirectSec$", filter: "QA-CHILD"),
                MakeProperty("SecWithMissingChild", "conn=$DirectSec$-$MissingChild$", filter: "QA-CHILD"),
                MakeProperty("SecSafeExpr", "fn:\"$DirectSec$\".ToUpper()", filter: "QA-CHILD")
            });

            _configValuesSource.GetAllConfigValues(false).Returns(new[]
            {
                new ConfigValueApiModel { Key = "ExistingProp", Value = "ConfigIgnored", IsForProd = null, Secure = false },
                new ConfigValueApiModel { Key = "AnyEnvConfig", Value = "AnyVal", IsForProd = null, Secure = false },
                new ConfigValueApiModel { Key = "NonProdConfig", Value = "NonProdVal", IsForProd = false, Secure = false },
                new ConfigValueApiModel { Key = "ProdOnlyConfig", Value = "ProdVal", IsForProd = true, Secure = false },
                new ConfigValueApiModel { Key = "SecureConfig", Value = "EncryptedCfg", IsForProd = null, Secure = true }
            });

            _securityChecker.CanReadSecrets(_user, "QA-CHILD").Returns(true);
            _securityChecker.CanReadSecrets(_user, "QA-PARENT").Returns(true);
            _securityChecker.CanReadSecrets(_user, "QA-LOCKED-PARENT").Returns(false);

            _propertyEncryptor.DecryptValue("EncGlobal").Returns("PlainGlobal");
            _propertyEncryptor.DecryptValue("EncArr1").Returns("PlainArr1");
            _propertyEncryptor.DecryptValue("EncArr2").Returns("PlainArr2");
            _propertyEncryptor.DecryptValue("EncDirect").Returns("PlainDirect");
            _propertyEncryptor.DecryptValue("EncSecretWithTokens").Returns("fn:$ExistingProp$$$unclosed$");
            _propertyEncryptor.DecryptValue("EncAncestorOk").Returns("PlainAncestor");

            var env = new EnvironmentApiModel
            {
                EnvironmentName = "QA-CHILD",
                EnvironmentIsProd = false
            };

            var req = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "QA-CHILD",
                PropertyNames = new List<string>
                {
                    "GlobalSec",
                    "DirectSec",
                    "AncestorSecAllowed",
                    "AncestorSecDenied",
                    "UsesDecryptedSecret",
                    "ExistingProp",
                    "AnyEnvConfig",
                    "NonProdConfig",
                    "ProdOnlyConfig",
                    "SecureConfig",
                    "GlobalSecArray",
                    "DirectSecWithTokens",
                    "BuildNumber",
                    "DropFolder",
                    "SecWithMissingChild",
                    "SecSafeExpr"
                },
                RequestOverrides = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "DropFolder", PropertyValue = @"\\custom\drop" }
                }
            };

            var res = _tracer.TraceProperties(req, env, _user);

            // Preview always redacts secure properties regardless of CanReadSecrets
            Assert.IsTrue(res[0].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[0].ResolvedValueJson);

            Assert.IsTrue(res[1].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[1].ResolvedValueJson);

            Assert.IsTrue(res[2].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[2].ResolvedValueJson);

            Assert.IsTrue(res[3].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[3].ResolvedValueJson);

            // UsesDecryptedSecret inherits IsSecure = true and redacts both value and ResolutionChain
            Assert.IsTrue(res[4].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[4].ResolvedValueJson);
            Assert.IsFalse(res[4].ResolutionChain.Any(c => c.Contains("PlainDirect")));

            // Runtime parity: ConfigValue takes precedence over DB properties
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, res[5].Source);
            Assert.AreEqual("\"ConfigIgnored\"", res[5].ResolvedValueJson);

            // AnyEnvConfig and NonProdConfig included for non-prod environment when user IsAdmin
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, res[6].Source);
            Assert.AreEqual("\"AnyVal\"", res[6].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, res[7].Source);
            Assert.AreEqual("\"NonProdVal\"", res[7].ResolvedValueJson);

            // ProdOnlyConfig excluded in non-prod environment
            Assert.AreEqual(PropertyResolutionSource.Unresolved, res[8].Source);

            // SecureConfig is redacted
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, res[9].Source);
            Assert.IsTrue(res[9].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[9].ResolvedValueJson);

            // GlobalSecArray stays redacted in preview
            Assert.IsTrue(res[10].IsSecure);
            Assert.AreEqual(PropertyResolutionValueType.StringArray, res[10].ValueType);
            Assert.AreEqual("[REDACTED]", res[10].RawValue);

            // DirectSecWithTokens stays redacted in preview
            Assert.IsTrue(res[11].IsSecure);
            Assert.AreEqual(PropertyResolutionDiagnostic.Redacted, res[11].Diagnostic);
            Assert.AreEqual("\"[REDACTED]\"", res[11].ResolvedValueJson);

            // Stored BuildNumber is ignored in favor of RuntimeOnly when not overridden
            Assert.AreEqual(PropertyResolutionSource.RuntimeOnly, res[12].Source);
            Assert.AreEqual(PropertyResolutionDiagnostic.RuntimeOnly, res[12].Diagnostic);

            // Overridden DropFolder preserves RequestOverride
            Assert.AreEqual(PropertyResolutionSource.RequestOverride, res[13].Source);
            Assert.AreEqual(@"""\\\\custom\\drop""", res[13].ResolvedValueJson);

            // SecWithMissingChild and SecSafeExpr redact secret values
            Assert.IsTrue(res[14].IsSecure);
            Assert.AreEqual(PropertyResolutionDiagnostic.Redacted, res[14].Diagnostic);
            Assert.IsFalse(res[14].ResolutionChain.Any(c => c.Contains("PlainDirect")));

            Assert.IsTrue(res[15].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", res[15].ResolvedValueJson);
            Assert.IsFalse(res[15].ResolutionChain.Any(c => c.Contains("PLAINDIRECT") || c.Contains("PlainDirect")));

            // Non-admin user cannot read plaintext ConfigValues (redacted to [REDACTED])
            _roleChecker.IsAdmin(_user).Returns(false);
            var nonAdminConfigRes = _tracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "QA-CHILD",
                PropertyNames = new List<string> { "AnyEnvConfig" }
            }, env, _user);
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, nonAdminConfigRes[0].Source);
            Assert.IsTrue(nonAdminConfigRes[0].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", nonAdminConfigRes[0].ResolvedValueJson);
            _roleChecker.IsAdmin(_user).Returns(true);

            // Also verify prod environment includes IsForProd = true and excludes IsForProd = false,
            // and verify tracer without optional dependencies (null checker / encryptor / config source / role checker)
            var prodEnv = new EnvironmentApiModel
            {
                EnvironmentName = "PROD-01",
                EnvironmentIsProd = true
            };
            _securityChecker.CanReadSecrets(_user, "PROD-01").Returns(true);
            var prodRes = _tracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "PROD-01",
                PropertyNames = new List<string> { "ProdOnlyConfig", "NonProdConfig" }
            }, prodEnv, _user);
            Assert.AreEqual(PropertyResolutionSource.ConfigValue, prodRes[0].Source);
            Assert.AreEqual(PropertyResolutionSource.Unresolved, prodRes[1].Source);

            var noRoleCheckerTracer = new PropertyResolutionTracer(
                _propertyValuesSource,
                _scopeOptionsResolver,
                _configValuesSource,
                _securityChecker,
                _propertyEncryptor,
                null);
            var noRoleCheckerRes = noRoleCheckerTracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "PROD-01",
                PropertyNames = new List<string> { "ProdOnlyConfig" }
            }, prodEnv, _user);
            Assert.IsTrue(noRoleCheckerRes[0].IsSecure);
            Assert.AreEqual("\"[REDACTED]\"", noRoleCheckerRes[0].ResolvedValueJson);

            var noDepsTracer = new PropertyResolutionTracer(
                _propertyValuesSource,
                _scopeOptionsResolver,
                null,
                null,
                null);
            var noEncryptorRes = noDepsTracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "QA-CHILD",
                PropertyNames = new List<string> { "GlobalSec", "DirectSec", "DirectSec", "AncestorSecAllowed" }
            }, env, _user);
            Assert.AreEqual("\"[REDACTED]\"", noEncryptorRes[0].ResolvedValueJson);
            Assert.AreEqual("\"[REDACTED]\"", noEncryptorRes[1].ResolvedValueJson);
            Assert.AreEqual("\"[REDACTED]\"", noEncryptorRes[2].ResolvedValueJson);

            var checkerOnlyTracer = new PropertyResolutionTracer(
                _propertyValuesSource,
                _scopeOptionsResolver,
                null,
                _securityChecker,
                null);
            var checkerOnlyRes = checkerOnlyTracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "QA-CHILD",
                PropertyNames = new List<string> { "GlobalSec", "DirectSec" }
            }, env, _user);
            Assert.AreEqual("\"[REDACTED]\"", checkerOnlyRes[0].ResolvedValueJson);
            Assert.AreEqual("\"[REDACTED]\"", checkerOnlyRes[1].ResolvedValueJson);
        }

        [TestMethod]
        public void TraceProperties_DiamondDag_ReusesEvaluatedCacheAcrossBranches()
        {
            _scopeOptionsResolver.When(r => r.SetPropertyValues(Arg.Any<IVariableResolver>(), Arg.Any<EnvironmentApiModel>()))
                .Do(call =>
                {
                    call.Arg<IVariableResolver>().SetPropertyValue("NonStringScope", new VariableValue
                    {
                        Value = new[] { "srv1" },
                        Type = typeof(string[])
                    });
                });

            _securityChecker.CanReadSecrets(_user, "DEV-01").Returns(true);
            _propertyValuesSource.GetGlobalProperties().Returns(new[]
            {
                MakeProperty("Leaf", "val"),
                MakeProperty("Branch1", "$Leaf$-$Leaf$"),
                MakeProperty("Branch2", "$Branch1$:$Branch1$"),
                MakeProperty("Root", "$Branch2$|$Branch2$"),
                MakeProperty("ExprMissingRef", "fn:Call($UndefinedRef$)"),
                MakeProperty("ExprWithMalformedChild", "fn:Call($MalformedRef$)"),
                MakeProperty("MalformedRef", "$Leaf"),
                MakeProperty("TransitiveMissingParent", "prefix-$ExprMissingRef$"),
                MakeProperty("NullSecureArray", "null", secure: true, isArray: true),
                MakeProperty("CorruptSecureArray", "{not-json", secure: true, isArray: true),
                MakeProperty("CorruptPlainArray", "{not-json", secure: false, isArray: true),
                MakeProperty("HugeChunk", new string('a', 40_000)),
                MakeProperty("HugeConcat", "$HugeChunk$-$HugeChunk$-$Leaf$"),
                MakeProperty("SecretWithAbsentToken", "$AbsentToken$", secure: true),
                MakeProperty("ExprUsingSecretWithAbsentToken", "fn:Call($SecretWithAbsentToken$)"),
                MakeProperty("PlainWithAbsentToken", "$$AbsentToken$$", secure: false),
                MakeProperty("ExprDirectAbsentToken", "fn:Call($PlainWithAbsentToken$)"),
                MakeProperty("AliasToIsProd", "$IsProd$"),
                MakeProperty("BadFormatSecret", "bad-base64", secure: true),
                MakeProperty("BadInvalidOpSecret", "bad-op", secure: true),
                MakeProperty("BadCryptoSecret", "bad-crypto", secure: true)
            });
            _propertyEncryptor.When(e => e.DecryptValue("bad-base64")).Do(_ => throw new FormatException("bad format"));
            _propertyEncryptor.When(e => e.DecryptValue("bad-op")).Do(_ => throw new InvalidOperationException("bad op"));
            _propertyEncryptor.When(e => e.DecryptValue("bad-crypto")).Do(_ => throw new System.Security.Cryptography.CryptographicException("bad crypto"));

            _propertyValuesSource.GetEnvironmentProperties("DEV-01", null).Returns(new[]
            {
                MakeProperty("AncestorSecret1", "cipher1", filter: "PARENT-01", secure: true),
                MakeProperty("AncestorSecret2", "cipher2", filter: "PARENT-01", secure: true)
            });
            _securityChecker.CanReadSecrets(_user, "PARENT-01").Returns(true);

            var env = new EnvironmentApiModel { EnvironmentName = "DEV-01" };
            var req = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV-01",
                PropertyNames = new List<string>
                {
                    "Root", "Leaf", "ExprMissingRef", "ExprWithMalformedChild",
                    "TransitiveMissingParent", "NullSecureArray", "CorruptSecureArray",
                    "HugeConcat", "AncestorSecret1", "AncestorSecret2", "CorruptPlainArray",
                    "ExprUsingSecretWithAbsentToken", "ExprDirectAbsentToken",
                    "IsProd", "AliasToIsProd", "BadFormatSecret", "BadInvalidOpSecret", "BadCryptoSecret"
                },
                RequestOverrides = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "OtherOverride", PropertyValue = new string('x', 70_000) }
                }
            };

            var res = _tracer.TraceProperties(req, env, _user);
            Assert.AreEqual("\"val-val:val-val|val-val:val-val\"", res[0].ResolvedValueJson);
            Assert.AreEqual("\"val\"", res[1].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, res[2].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.UnclosedToken, res[3].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, res[4].Diagnostic);
            Assert.AreEqual("\"prefix-fn:Call($UndefinedRef$)\"", res[4].ResolvedValueJson);
            Assert.AreEqual("[REDACTED]", res[5].RawValue);
            Assert.AreEqual("[REDACTED]", res[6].RawValue);
            Assert.AreEqual(PropertyResolutionDiagnostic.ValueTruncated, res[7].Diagnostic);
            Assert.AreEqual("{not-json", res[10].RawValue);
            Assert.AreEqual(PropertyResolutionDiagnostic.Redacted, res[11].Diagnostic);
            Assert.AreEqual(PropertyResolutionDiagnostic.ExpressionDeferred, res[12].Diagnostic);
            Assert.AreEqual(PropertyResolutionSource.Unresolved, res[13].Source);
            Assert.AreEqual("\"$IsProd$\"", res[14].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionDiagnostic.MissingInScope, res[14].Diagnostic);
            Assert.AreEqual("[REDACTED]", res[15].RawValue);
            Assert.AreEqual("[REDACTED]", res[16].RawValue);
            Assert.AreEqual("[REDACTED]", res[17].RawValue);
            _securityChecker.DidNotReceive().CanReadSecrets(_user, "PARENT-01");

            var noEnvIsProdRes = _tracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "IsProd" }
            }, null, _user);
            Assert.AreEqual(PropertyResolutionSource.Unresolved, noEnvIsProdRes[0].Source);

            var overriddenIsProdRes = _tracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DEV-01",
                PropertyNames = new List<string> { "IsProd" },
                RequestOverrides = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "IsProd", PropertyValue = "CustomIsProd" }
                }
            }, env, _user);
            Assert.AreEqual("\"CustomIsProd\"", overriddenIsProdRes[0].ResolvedValueJson);
            Assert.AreEqual(PropertyResolutionSource.RequestOverride, overriddenIsProdRes[0].Source);
        }

        [TestMethod]
        public void CoreRegistry_RegistersPropertyResolutionTracer()
        {
            var registry = new CoreRegistry();
            Assert.IsTrue(registry.Any(sd => sd.ServiceType == typeof(IPropertyResolutionTracer)));
        }

        [TestMethod]
        public void PropertyParser_HandlesWindowsAdminSharesAndRejectsInvalidTokenChars()
        {
            var parser = new PropertyParser();

            // Single drive share + subsequent $Token$
            var tokens1 = parser.Parse(@"\\$ServerNames_App$\E$\Apps\$OtherVar$").ToList();
            Assert.HasCount(4, tokens1);
            Assert.IsInstanceOfType<StaticToken>(tokens1[0]);
            Assert.AreEqual(@"\\", ((StaticToken)tokens1[0]).Value);
            Assert.IsInstanceOfType<PropertyToken>(tokens1[1]);
            Assert.AreEqual("ServerNames_App", ((PropertyToken)tokens1[1]).Value);
            Assert.IsInstanceOfType<StaticToken>(tokens1[2]);
            Assert.AreEqual(@"\E$\Apps\", ((StaticToken)tokens1[2]).Value);
            Assert.IsInstanceOfType<PropertyToken>(tokens1[3]);
            Assert.AreEqual("OtherVar", ((PropertyToken)tokens1[3]).Value);

            // Two admin shares in one path
            var tokens2 = parser.Parse(@"\\srv\C$\x\D$\y").ToList();
            Assert.HasCount(1, tokens2);
            Assert.IsInstanceOfType<StaticToken>(tokens2[0]);
            Assert.AreEqual(@"\\srv\C$\x\D$\y", ((StaticToken)tokens2[0]).Value);

            // ADMIN$ and IPC$ shares
            var tokens3 = parser.Parse(@"\\srv\ADMIN$\System32\IPC$").ToList();
            Assert.HasCount(1, tokens3);
            Assert.AreEqual(@"\\srv\ADMIN$\System32\IPC$", ((StaticToken)tokens3[0]).Value);

            // Legacy single-line space-separated variable tokens remain parsable for backwards compatibility
            var legacySpaceTokens = parser.Parse(@"https://$Web Tier$:8443").ToList();
            Assert.HasCount(3, legacySpaceTokens);
            Assert.IsInstanceOfType<PropertyToken>(legacySpaceTokens[1]);
            Assert.AreEqual("Web Tier", ((PropertyToken)legacySpaceTokens[1]).Value);

            // Slashes, leading/trailing spaces, and newlines inside $...$ are rejected
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse(@"https://$ Leading$:8443").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse(@"https://host/$Service/Url$").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("$Unclosed\r\n$").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("$Unclosed\n$").ToList());

            // Empty string, forward-slash admin shares, start-of-string admin shares, and non-matching prefixes
            Assert.HasCount(0, parser.Parse(string.Empty).ToList());
            Assert.HasCount(1, parser.Parse("E$/Apps").ToList());
            Assert.HasCount(1, parser.Parse("//srv/E$/Apps").ToList());
            Assert.HasCount(1, parser.Parse("ADMIN$/Sys").ToList());
            Assert.HasCount(1, parser.Parse("//srv/IPC$/Sys").ToList());
            Assert.HasCount(1, parser.Parse("$$").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("1$\\bar").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("fooADMIN$\\bar").ToList());
            Assert.ThrowsExactly<InvalidOperationException>(() => parser.Parse("fooIPC$\\bar").ToList());
        }

        [TestMethod]
        public void TraceProperties_CyclicBranchingRing_BoundedByEvaluationBudget()
        {
            var overrides = new List<RequestProperty>();
            const int ringSize = 20;
            for (var i = 0; i < ringSize; i++)
            {
                var next = (i + 1) % ringSize;
                overrides.Add(new RequestProperty
                {
                    PropertyName = $"Ring_{i}",
                    PropertyValue = $"$Ring_{next}$-$Ring_{next}$"
                });
            }

            var res = _tracer.TraceProperties(new PropertyResolutionPreviewRequestApiModel
            {
                PropertyNames = new List<string> { "Ring_0" },
                RequestOverrides = overrides
            }, null, _user);

            Assert.HasCount(1, res);
            Assert.AreEqual(PropertyResolutionDiagnostic.CircularReference, res[0].Diagnostic);
        }

        [TestMethod]
        public void SafeExpressionPreviewEvaluator_EvaluatesSupportedOperationsAndRejectsUnsafeConstructs()
        {
            var evaluator = new SafeExpressionPreviewEvaluator();

            Assert.IsTrue(evaluator.TryEvaluate("fn:\"Hello World\".Replace(\" \", \"_\").ToUpperInvariant()", out var val1));
            Assert.AreEqual("HELLO_WORLD", val1);

            Assert.IsTrue(evaluator.TryEvaluate("fn:\"--abc--\".Trim('-').Substring(0, 2).PadRight(4, 'x')", out var val2));
            Assert.AreEqual("abxx", val2);

            Assert.IsTrue(evaluator.TryEvaluate("fn:string.Concat(\"a\", 1, true) + \"-\" + string.Empty", out var val3));
            Assert.AreEqual("a1True-", val3);

            Assert.IsTrue(evaluator.TryEvaluate("fn:$\"sum={10 + 5},len={\"abcd\".Length}\"", out var val4));
            Assert.AreEqual("sum=15,len=4", val4);

            Assert.IsTrue(evaluator.TryEvaluate("fn:(!false && 5 > 3) || (1 / int.Parse(\"0\") == 1) ? \"yes\" : \"no\"", out var val5));
            Assert.AreEqual("yes", val5);

            Assert.IsTrue(evaluator.TryEvaluate("fn:\"a;b;c\".Split(';')[1]", out var val6));
            Assert.AreEqual("b", val6);

            Assert.IsTrue(evaluator.TryEvaluate("fn:\"PROD\".Equals(\"prod\", System.StringComparison.OrdinalIgnoreCase)", out var val7));
            Assert.IsTrue((bool)val7!);

            Assert.IsFalse(evaluator.TryEvaluate(null, out _));
            Assert.IsFalse(evaluator.TryEvaluate("plain", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:   ", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:DateTime.Now", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:Guid.NewGuid()", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:new System.Random().Next()", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:typeof(string).FullName", out _));
            Assert.IsFalse(evaluator.TryEvaluate("fn:\"a\".Replace(\"\", \"x\")", out _));
        }

        private static PropertyValueDto MakeProperty(
            string name,
            string val,
            string? filter = null,
            bool secure = false,
            bool isArray = false)
        {
            return new PropertyValueDto
            {
                Value = val,
                PropertyValueFilter = filter,
                Property = new PropertyApiModel
                {
                    Name = name,
                    Secure = secure,
                    IsArray = isArray
                }
            };
        }
    }
}
