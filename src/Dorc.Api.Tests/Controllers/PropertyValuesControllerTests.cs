using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.Api.Properties;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class PropertyValuesControllerTests
    {
        private IScopedPropertyValueEditor _scopedPropertyValueEditor = null!;
        private IPropertyValuesPersistentSource _propertyValuesPersistentSource = null!;
        private IVariableResolver _variableResolver = null!;
        private IEnvironmentsPersistentSource _environmentsPersistentSource = null!;
        private IVariableScopeOptionsResolver _variableScopeOptionsResolver = null!;
        private IDirectorySearcherFactory _directorySearcherFactory = null!;
        private IActiveDirectorySearcher _directorySearcher = null!;
        private ILogger<PropertyValuesController> _logger = null!;
        private IPropertyResolutionTracer _propertyResolutionTracer = null!;
        private IVariableDependencyFinder _variableDependencyFinder = null!;
        private IVariablePreviewAuthorizer _variablePreviewAuthorizer = null!;
        private PropertyValuesController _controller = null!;

        [TestInitialize]
        public void Setup()
        {
            _scopedPropertyValueEditor = Substitute.For<IScopedPropertyValueEditor>();
            _propertyValuesPersistentSource = Substitute.For<IPropertyValuesPersistentSource>();
            _variableResolver = Substitute.For<IVariableResolver>();
            _environmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            _variableScopeOptionsResolver = Substitute.For<IVariableScopeOptionsResolver>();
            _directorySearcherFactory = Substitute.For<IDirectorySearcherFactory>();
            _directorySearcher = Substitute.For<IActiveDirectorySearcher>();
            _directorySearcherFactory.GetEntraSearcher().Returns(_directorySearcher);
            _logger = Substitute.For<ILogger<PropertyValuesController>>();
            _propertyResolutionTracer = Substitute.For<IPropertyResolutionTracer>();
            _variableDependencyFinder = Substitute.For<IVariableDependencyFinder>();
            _variablePreviewAuthorizer = Substitute.For<IVariablePreviewAuthorizer>();
            _variablePreviewAuthorizer.CanAccessEnvironmentForPreview(Arg.Any<ClaimsPrincipal>(), Arg.Is<EnvironmentApiModel?>(e => e != null)).Returns(true);
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(true);

            _controller = new PropertyValuesController(
                _scopedPropertyValueEditor,
                _propertyValuesPersistentSource,
                _variableResolver,
                _environmentsPersistentSource,
                _variableScopeOptionsResolver,
                _directorySearcherFactory,
                _logger,
                _propertyResolutionTracer,
                _variableDependencyFinder,
                _variablePreviewAuthorizer)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                        {
                            new Claim(ClaimTypes.Name, "TestUser")
                        }))
                    }
                }
            };
        }

        [TestMethod]
        public void GetScopeOptions_WhenNormalizedTagCollisionThrowsInvalidOperationException_ReturnsBadRequestWithMessage()
        {
            // Arrange
            const string envName = "Endur DV 10";
            const string collisionMessage =
                "Tags 'A B' and 'A_B' both produce deployment variable 'ServerNames_A_B'. Rename one tag before deployment.";
            var environment = new EnvironmentApiModel
            {
                EnvironmentId = 42,
                EnvironmentName = envName,
                Details = new EnvironmentDetailsApiModel()
            };
            _environmentsPersistentSource.GetEnvironment(envName, Arg.Any<ClaimsPrincipal>())
                .Returns(environment);
            _environmentsPersistentSource.GetEnvironmentOwnerIds(42)
                .Returns(new List<string>());
            _variableScopeOptionsResolver
                .When(r => r.SetPropertyValues(_variableResolver, environment))
                .Do(_ => throw new InvalidOperationException(collisionMessage));

            // Act
            var result = _controller.GetScopeOptions(envName);

            // Assert
            Assert.IsInstanceOfType(result, typeof(BadRequestObjectResult));
            var badRequest = (BadRequestObjectResult)result;
            Assert.AreEqual(StatusCodes.Status400BadRequest, badRequest.StatusCode);
            Assert.AreEqual(collisionMessage, badRequest.Value);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void GetScopeOptionDescriptors_WhenDefaultScope_ReturnsGlobalDescriptors(string? scope)
        {
            _variableScopeOptionsResolver.GetGlobalScopeOptionDescriptors(Arg.Any<ClaimsPrincipal>())
                .Returns(new[]
                {
                    new ScopeOptionDescriptorApiModel
                    {
                        TokenName = "ServerNames_STP_Strategies",
                        ValueOption = "$ServerNames_STP_Strategies$",
                        Kind = ScopeOptionDescriptorKind.ComponentTag,
                        SampleValue = "STP-SRV01"
                    }
                });

            var result = _controller.GetScopeOptionDescriptors(scope);

            _variableScopeOptionsResolver.Received(1).GetGlobalScopeOptionDescriptors(Arg.Any<ClaimsPrincipal>());
            Assert.IsInstanceOfType(result, typeof(OkObjectResult));
            var okResult = (OkObjectResult)result;
            Assert.IsInstanceOfType(okResult.Value, typeof(List<ScopeOptionDescriptorApiModel>));
            var options = (List<ScopeOptionDescriptorApiModel>)okResult.Value;
            Assert.HasCount(1, options);
            Assert.AreEqual("$ServerNames_STP_Strategies$", options[0].ValueOption);
            Assert.AreEqual("STP-SRV01", options[0].SampleValue);
        }

        [TestMethod]
        public void GetScopeOptions_WhenNonEmptyMissingEnvironment_DoesNotCallGlobalOrEnvironmentResolver()
        {
            _environmentsPersistentSource.GetEnvironment("UnknownEnv", Arg.Any<ClaimsPrincipal>())
                .Returns((EnvironmentApiModel)null!);
            _variableResolver.RawLocalProperties().Returns(new Dictionary<string, VariableValue>());

            var result = _controller.GetScopeOptions("UnknownEnv");

            _variableScopeOptionsResolver.DidNotReceiveWithAnyArgs().GetGlobalScopeOptionDescriptors(default!);
            _variableScopeOptionsResolver.DidNotReceiveWithAnyArgs().SetPropertyValues(default!, default!);
            Assert.IsInstanceOfType(result, typeof(OkObjectResult));
        }

        [TestMethod]
        public void GetScopeOptions_WhenValid_ReturnsOkWithScopeOptions()
        {
            // Arrange
            const string envName = "Endur DV 10";
            var environment = new EnvironmentApiModel
            {
                EnvironmentId = 42,
                EnvironmentName = envName,
                Details = new EnvironmentDetailsApiModel()
            };
            _environmentsPersistentSource.GetEnvironment(envName, Arg.Any<ClaimsPrincipal>())
                .Returns(environment);
            _environmentsPersistentSource.GetEnvironmentOwnerIds(42)
                .Returns(new List<string>());
            _variableResolver.RawLocalProperties().Returns(new Dictionary<string, VariableValue>
            {
                ["ServerNames_A_B"] = new VariableValue { Value = "GMDV-ENDAPP30", Type = typeof(string) }
            });

            // Act
            var result = _controller.GetScopeOptions(envName);

            // Assert
            _variableResolver.DidNotReceive().LocalProperties();
            Assert.IsInstanceOfType(result, typeof(OkObjectResult));
            var okResult = (OkObjectResult)result;
            var options = okResult.Value as List<PropertyValueScopeOptionApiModel>;
            Assert.IsNotNull(options);
            Assert.AreEqual(1, options.Count);
            Assert.AreEqual("$ServerNames_A_B$", options[0].ValueOption);
            Assert.AreEqual("GMDV-ENDAPP30", options[0].SampleResolvedValue);
        }

        [TestMethod]
        public void RefDataScopedAndSearchPropertyValuesControllers_SetUserEditableForAdminAndPowerUser()
        {
            var propSource = Substitute.For<IPropertyValuesPersistentSource>();
            var envSource = Substitute.For<IEnvironmentsPersistentSource>();
            var roleChecker = Substitute.For<Dorc.PersistentData.IRolePrivilegesChecker>();
            var user = new ClaimsPrincipal(new ClaimsIdentity("TestAuth"));

            var scopedController = new RefDataScopedPropertyValuesController(propSource, envSource, roleChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };
            var searchController = new RefDataSearchPropertyValuesController(propSource, roleChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };

            // Validation error branches on Scoped controller
            Assert.AreEqual(StatusCodes.Status400BadRequest, (scopedController.Put(new PagedDataOperators(), "") as ObjectResult)?.StatusCode);
            envSource.EnvironmentExists("MissingEnv").Returns(false);
            Assert.AreEqual(StatusCodes.Status400BadRequest, (scopedController.Put(new PagedDataOperators(), "MissingEnv") as ObjectResult)?.StatusCode);

            envSource.EnvironmentExists("DevEnv").Returns(true);
            var envModel = new EnvironmentApiModel { EnvironmentName = "DevEnv" };
            envSource.GetEnvironment("DevEnv", user).Returns(envModel);

            GetScopedPropertyValuesResponseDto BuildResponse() => new GetScopedPropertyValuesResponseDto
            {
                Items = new List<FlatPropertyValueApiModel>
                {
                    new FlatPropertyValueApiModel { Property = "GlobalProp", PropertyValueScope = null, UserEditable = false },
                    new FlatPropertyValueApiModel { Property = "ScopedProp", PropertyValueScope = "DevEnv", UserEditable = false }
                }
            };

            // 1. Regular user (neither Admin nor PowerUser)
            roleChecker.IsAdmin(user).Returns(false);
            roleChecker.IsPowerUser(user).Returns(false);
            propSource.GetPropertyValuesForScopeByPage(50, 1, Arg.Any<PagedDataOperators>(), envModel, user).Returns(_ => BuildResponse());
            propSource.GetPropertyValuesForSearchValueByPage(50, 1, Arg.Any<PagedDataOperators>(), user).Returns(_ => BuildResponse());

            var regularScoped = (scopedController.Put(new PagedDataOperators(), "DevEnv") as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            var regularSearch = (searchController.Put(new PagedDataOperators()) as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            Assert.IsFalse(regularScoped!.Items[0].UserEditable);
            Assert.IsFalse(regularScoped.Items[1].UserEditable);
            Assert.IsFalse(regularSearch!.Items[0].UserEditable);
            Assert.IsFalse(regularSearch.Items[1].UserEditable);

            // 2. PowerUser (Global editable, Scoped not editable unless granted by SP)
            roleChecker.IsAdmin(user).Returns(false);
            roleChecker.IsPowerUser(user).Returns(true);
            var powerScoped = (scopedController.Put(new PagedDataOperators(), "DevEnv") as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            var powerSearch = (searchController.Put(new PagedDataOperators()) as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            Assert.IsTrue(powerScoped!.Items[0].UserEditable);
            Assert.IsFalse(powerScoped.Items[1].UserEditable);
            Assert.IsTrue(powerSearch!.Items[0].UserEditable);
            Assert.IsFalse(powerSearch.Items[1].UserEditable);

            // 3. Admin (All editable)
            roleChecker.IsAdmin(user).Returns(true);
            roleChecker.IsPowerUser(user).Returns(false);
            var adminScoped = (scopedController.Put(new PagedDataOperators(), "DevEnv") as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            var adminSearch = (searchController.Put(new PagedDataOperators()) as ObjectResult)?.Value as GetScopedPropertyValuesResponseDto;
            Assert.IsTrue(adminScoped!.Items[0].UserEditable);
            Assert.IsTrue(adminScoped.Items[1].UserEditable);
            Assert.IsTrue(adminSearch!.Items[0].UserEditable);
            Assert.IsTrue(adminSearch.Items[1].UserEditable);
        }

        [TestMethod]
        public void PropertiesController_AllowsPostAndImportForEnvWriters_RestrictsPutAndDeleteToPropertyModifiers()
        {
            var propService = Substitute.For<IPropertyDefinitionEditor>();
            var securityChecker = Substitute.For<ISecurityPrivilegesChecker>();
            var roleChecker = Substitute.For<Dorc.PersistentData.IRolePrivilegesChecker>();
            var propValuesSource = Substitute.For<IPropertyValuesPersistentSource>();
            var envSource = Substitute.For<IEnvironmentsPersistentSource>();
            var user = new ClaimsPrincipal(new ClaimsIdentity("TestAuth"));

            var controller = new PropertiesController(propService, securityChecker, roleChecker, propValuesSource, envSource)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };

            var props = new List<PropertyApiModel> { new PropertyApiModel { Name = "MySecret", Secure = true } };
            var importRows = new List<PropertyImportCsvDto> { new PropertyImportCsvDto { PropertyName = "MySecret", Value = "val", IsSecure = true } };
            IDictionary<string, PropertyApiModel> updateDict = new Dictionary<string, PropertyApiModel>
            {
                ["MySecret"] = new PropertyApiModel { Name = "MySecret", Secure = true }
            };
            var deleteNames = new List<string> { "MySecret" };
            var okResponses = new List<Response> { new Response { Status = "success" } };

            propService.PostProperties(props, user).Returns(okResponses);
            propService.ImportProperties(importRows, user).Returns(okResponses);
            propService.PutProperties(updateDict, user).Returns(okResponses);
            propService.DeleteProperties(deleteNames, user).Returns(okResponses);

            // 1. User without CanModifyProperty and without any editable environment (or null list) -> 403 on Post, Import, Put, Delete
            securityChecker.CanModifyProperty(user).Returns(false);
            roleChecker.IsAdmin(user).Returns(false);
            envSource.GetEnvironments(user).Returns((IEnumerable<EnvironmentApiModel>)null!);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.PostProperties(props) as ObjectResult)?.StatusCode);

            envSource.GetEnvironments(user).Returns(new List<EnvironmentApiModel>
            {
                new EnvironmentApiModel { EnvironmentName = "ReadOnlyEnv", UserEditable = false }
            });

            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.PostProperties(props) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.ImportProperties(importRows) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.PutProperty(updateDict) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);

            // 2. User without CanModifyProperty but WITH an editable environment (Env Write / Env Owner) -> 200 on Post & Import, 403 on Put & Delete
            envSource.GetEnvironments(user).Returns(new List<EnvironmentApiModel>
            {
                new EnvironmentApiModel { EnvironmentName = "ReadOnlyEnv", UserEditable = false },
                new EnvironmentApiModel { EnvironmentName = "WritableEnv", UserEditable = true }
            });

            Assert.AreEqual(StatusCodes.Status200OK, (controller.PostProperties(props) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status200OK, (controller.ImportProperties(importRows) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.PutProperty(updateDict) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);

            // 3. PowerUser (CanModifyProperty == true, IsAdmin == false) -> 200 on Post, Import, Put; 403 on Delete when property has values, 200 when no values
            securityChecker.CanModifyProperty(user).Returns(true);
            Assert.AreEqual(StatusCodes.Status200OK, (controller.PostProperties(props) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status200OK, (controller.ImportProperties(importRows) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status200OK, (controller.PutProperty(updateDict) as ObjectResult)?.StatusCode);

            propValuesSource.GetPropertyValuesByName("MySecret").Returns(new[] { new PropertyValueDto { Id = 1 } });
            Assert.AreEqual(StatusCodes.Status403Forbidden, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);

            propValuesSource.GetPropertyValuesByName("MySecret").Returns(Array.Empty<PropertyValueDto>());
            Assert.AreEqual(StatusCodes.Status200OK, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);

            propValuesSource.GetPropertyValuesByName("MySecret").Returns((PropertyValueDto[])null!);
            Assert.AreEqual(StatusCodes.Status200OK, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);

            // 4. Admin (IsAdmin == true) -> 200 on Delete even when property has values
            roleChecker.IsAdmin(user).Returns(true);
            propValuesSource.GetPropertyValuesByName("MySecret").Returns(new[] { new PropertyValueDto { Id = 1 } });
            Assert.AreEqual(StatusCodes.Status200OK, (controller.DeleteProperties(deleteNames) as ObjectResult)?.StatusCode);
        }

        [TestMethod]
        public async Task ResolvePreview_ValidatesRequestAndEnvironmentAuthorization_AndReturnsTraces()
        {
            // 1. Null request -> 400 BadRequest
            var nullActionResult = await _controller.ResolvePreview(null!, CancellationToken.None);
            Assert.IsInstanceOfType(nullActionResult, typeof(BadRequestObjectResult));
            var nullRes = (BadRequestObjectResult)nullActionResult;
            Assert.AreEqual(StatusCodes.Status400BadRequest, nullRes.StatusCode);

            // 2. Non-existent environment -> 400 BadRequest
            _environmentsPersistentSource.EnvironmentExists("MissingEnv").Returns(false);
            var missingEnvReq = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "  MissingEnv  ",
                PropertyNames = new List<string> { "PropA" }
            };
            var missingEnvActionResult = await _controller.ResolvePreview(missingEnvReq, CancellationToken.None);
            Assert.IsInstanceOfType(missingEnvActionResult, typeof(BadRequestObjectResult));
            var missingEnvRes = (BadRequestObjectResult)missingEnvActionResult;
            Assert.AreEqual(StatusCodes.Status400BadRequest, missingEnvRes.StatusCode);

            // 3. Unauthorized environment -> 403 Forbidden
            _environmentsPersistentSource.EnvironmentExists("RestrictedEnv").Returns(true);
            _environmentsPersistentSource.GetEnvironment("RestrictedEnv", Arg.Any<ClaimsPrincipal>()).Returns((EnvironmentApiModel)null!);
            var restrictedReq = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "RestrictedEnv",
                PropertyNames = new List<string> { "PropA" }
            };
            var restrictedActionResult = await _controller.ResolvePreview(restrictedReq, CancellationToken.None);
            Assert.IsInstanceOfType(restrictedActionResult, typeof(StatusCodeResult));
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((StatusCodeResult)restrictedActionResult).StatusCode);

            var deniedEnvModel = new EnvironmentApiModel
            {
                EnvironmentId = 11,
                EnvironmentName = "DeniedEnv",
                UserEditable = false,
                IsOwner = false
            };
            _environmentsPersistentSource.EnvironmentExists("DeniedEnv").Returns(true);
            _environmentsPersistentSource.GetEnvironment("DeniedEnv", Arg.Any<ClaimsPrincipal>()).Returns(deniedEnvModel);
            _variablePreviewAuthorizer.CanAccessEnvironmentForPreview(Arg.Any<ClaimsPrincipal>(), deniedEnvModel).Returns(false);
            var deniedReq = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DeniedEnv",
                PropertyNames = new List<string> { "PropA" }
            };
            var deniedActionResult = await _controller.ResolvePreview(deniedReq, CancellationToken.None);
            Assert.IsInstanceOfType(deniedActionResult, typeof(StatusCodeResult));
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((StatusCodeResult)deniedActionResult).StatusCode);

            // 4. Authorized environment -> enriches owner emails and returns traces
            var envModel = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "DevEnv",
                UserEditable = true,
                Details = new EnvironmentDetailsApiModel()
            };
            _environmentsPersistentSource.EnvironmentExists("DevEnv").Returns(true);
            _environmentsPersistentSource.GetEnvironment("DevEnv", Arg.Any<ClaimsPrincipal>()).Returns(envModel);
            _environmentsPersistentSource.GetEnvironmentOwnerIds(10).Returns(new List<string>());
            _variablePreviewAuthorizer.CanAccessEnvironmentForPreview(Arg.Any<ClaimsPrincipal>(), envModel).Returns(true);

            var expectedTraces = new List<PropertyResolutionTraceApiModel>
            {
                new PropertyResolutionTraceApiModel { PropertyName = "PropA", ResolvedValueJson = "\"ValA\"" }
            };
            _propertyResolutionTracer.TraceProperties(Arg.Any<PropertyResolutionPreviewRequestApiModel>(), envModel, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
                .Returns(expectedTraces);

            var validEnvReq = new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "DevEnv",
                PropertyNames = new List<string> { "PropA" }
            };
            var validEnvActionResult = await _controller.ResolvePreview(validEnvReq, CancellationToken.None);
            Assert.IsInstanceOfType(validEnvActionResult, typeof(OkObjectResult));
            Assert.AreEqual(expectedTraces, ((OkObjectResult)validEnvActionResult).Value);

            // 5. Rate-limited preview -> 429 TooManyRequests
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(false);
            var rateLimited = await _controller.ResolvePreview(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "",
                PropertyNames = new List<string> { "PropA" }
            }, CancellationToken.None);
            Assert.IsInstanceOfType(rateLimited, typeof(ObjectResult));
            Assert.AreEqual(StatusCodes.Status429TooManyRequests, ((ObjectResult)rateLimited).StatusCode);

            // 6. Global-only preview (no environmentName) -> passes null environment to tracer
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _propertyResolutionTracer.TraceProperties(Arg.Any<PropertyResolutionPreviewRequestApiModel>(), null, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
                .Returns(expectedTraces);
            var globalActionResult = await _controller.ResolvePreview(new PropertyResolutionPreviewRequestApiModel
            {
                EnvironmentName = "",
                PropertyNames = new List<string> { "PropA" }
            }, CancellationToken.None);
            Assert.IsInstanceOfType(globalActionResult, typeof(OkObjectResult));
            Assert.AreEqual(expectedTraces, ((OkObjectResult)globalActionResult).Value);

            // 6. GetScopeOptionDescriptors with empty/default scope calls GetGlobalScopeOptionDescriptors
            _variableScopeOptionsResolver.GetGlobalScopeOptionDescriptors(Arg.Any<ClaimsPrincipal>())
                .Returns(new[]
                {
                    new ScopeOptionDescriptorApiModel { TokenName = "ServerNames_STP_Strategies", SampleValue = "srv-01" }
                });
            var defaultScopeResult = _controller.GetScopeOptionDescriptors("");
            Assert.IsInstanceOfType(defaultScopeResult, typeof(OkObjectResult));
            _variableScopeOptionsResolver.Received(1).GetGlobalScopeOptionDescriptors(Arg.Any<ClaimsPrincipal>());
        }

        [TestMethod]
        public void GetScopeOptions_FiltersOutNullEmptyAndSemicolonCompositeKeys()
        {
            const string envName = "Endur DV 02";
            var environment = new EnvironmentApiModel
            {
                EnvironmentId = 42,
                EnvironmentName = envName,
                Details = new EnvironmentDetailsApiModel()
            };
            _environmentsPersistentSource.GetEnvironment(envName, Arg.Any<ClaimsPrincipal>())
                .Returns(environment);
            _environmentsPersistentSource.GetEnvironmentOwnerIds(42)
                .Returns(new List<string>());
            _variableResolver.RawLocalProperties().Returns(new Dictionary<string, VariableValue>
            {
                ["ServerNames_TagA;TagB"] = new VariableValue { Value = "GMDV-SRV01", Type = typeof(string) },
                ["DatabaseServer_One;Two"] = new VariableValue { Value = "GMDV-DB01", Type = typeof(string) },
                ["   "] = new VariableValue { Value = "BlankKey", Type = typeof(string) },
                ["NullValueKey"] = null!,
                ["EmptyStringValueKey"] = new VariableValue { Value = string.Empty, Type = typeof(string) },
                ["ServerNames_TagA"] = new VariableValue { Value = "GMDV-SRV01", Type = typeof(string) },
                ["NonStringValueKey"] = new VariableValue { Value = 123, Type = typeof(int) }
            });

            var result = _controller.GetScopeOptions(envName);

            Assert.IsInstanceOfType(result, typeof(OkObjectResult));
            var okResult = (OkObjectResult)result;
            Assert.IsInstanceOfType(okResult.Value, typeof(List<PropertyValueScopeOptionApiModel>));
            var options = (List<PropertyValueScopeOptionApiModel>)okResult.Value!;
            Assert.AreEqual(4, options.Count);
            CollectionAssert.AreEquivalent(
                new[]
                {
                    "$ServerNames_TagA;TagB$",
                    "$DatabaseServer_One;Two$",
                    "$ServerNames_TagA$",
                    "$NonStringValueKey$"
                },
                options.Select(o => o.ValueOption).ToArray());
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public async Task GetWhereUsed_WhenPropertyNameIsNullOrWhitespace_ReturnsBadRequest(string? propertyName)
        {
            var result = await _controller.GetWhereUsed(propertyName!, CancellationToken.None);

            Assert.IsInstanceOfType(result, typeof(BadRequestObjectResult));
            var badRequest = (BadRequestObjectResult)result;
            Assert.AreEqual(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        }

        [TestMethod]
        public async Task GetWhereUsed_DelegatesToVariableDependencyFinder_AndSetsIncompleteHeader()
        {
            var expected = new PropertyUsageResponseApiModel
            {
                Items = new List<PropertyUsageReferenceApiModel>
                {
                    new PropertyUsageReferenceApiModel
                    {
                        PropertyName = "ConnectionString",
                        Scope = "Default",
                        PropertyValueFilter = string.Empty,
                        RawValueSnippet = "Server=$DbHost$;Database=Main"
                    }
                },
                IsComplete = false
            };
            _variableDependencyFinder.FindDependents(Arg.Any<string>(), Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
                .Returns(new VariableDependencyLookupResult(true, expected));

            var result = await _controller.GetWhereUsed("  DbHost  ", CancellationToken.None);

            Assert.IsInstanceOfType(result, typeof(OkObjectResult));
            var okResult = (OkObjectResult)result;
            Assert.AreSame(expected, okResult.Value);
            Assert.IsFalse(((PropertyUsageResponseApiModel)okResult.Value!).IsComplete);
        }

        [TestMethod]
        public async Task GetWhereUsed_WhenPropertyDoesNotExist_ReturnsNotFound()
        {
            _variableDependencyFinder.FindDependents("MissingProp", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
                .Returns(new VariableDependencyLookupResult(false, new PropertyUsageResponseApiModel()));

            var result = await _controller.GetWhereUsed("MissingProp", CancellationToken.None);

            Assert.IsInstanceOfType(result, typeof(NotFoundObjectResult));
        }

        [TestMethod]
        public async Task Hardening_ResolvePreviewNullOverride_WhereUsedRateLimit_ScopeDescriptors_AndConfigCacheInvalidation()
        {
            // 1. ResolvePreview rejects null RequestOverrides element
            var nullOvResult = await _controller.ResolvePreview(
                new PropertyResolutionPreviewRequestApiModel
                {
                    PropertyNames = new List<string> { "A" },
                    RequestOverrides = new List<RequestProperty> { null! }
                },
                CancellationToken.None);
            Assert.IsInstanceOfType(nullOvResult, typeof(BadRequestObjectResult));

            // 2. GetWhereUsed enforces preview rate limit (429)
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(false);
            var throttled = await _controller.GetWhereUsed("DbHost", CancellationToken.None);
            Assert.IsInstanceOfType(throttled, typeof(ObjectResult));
            Assert.AreEqual(StatusCodes.Status429TooManyRequests, ((ObjectResult)throttled).StatusCode);
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(true);

            // 3. GetScopeOptionDescriptors sets EnvironmentName and formats string[] SampleValue
            var env = new EnvironmentApiModel { EnvironmentId = 7, EnvironmentName = "DEV-01", Details = new EnvironmentDetailsApiModel() };
            _environmentsPersistentSource.EnvironmentExists("DEV-01").Returns(true);
            _environmentsPersistentSource.GetEnvironment("DEV-01", Arg.Any<ClaimsPrincipal>()).Returns(env);
            _environmentsPersistentSource.GetEnvironmentOwnerIds(7).Returns(new List<string>());
            _variableResolver.RawLocalProperties().Returns(new Dictionary<string, VariableValue>
            {
                ["AllServers"] = new VariableValue { Value = new[] { "SRV-A", "SRV-B" }, Type = typeof(string[]) }
            });
            var descRes = _controller.GetScopeOptionDescriptors("DEV-01") as OkObjectResult;
            Assert.IsNotNull(descRes);
            _variableResolver.DidNotReceive().LocalProperties();
            _variableResolver.Received().SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentName, "DEV-01");
            var descriptors = (List<ScopeOptionDescriptorApiModel>)descRes!.Value!;
            Assert.AreEqual("SRV-A, SRV-B", descriptors.Single().SampleValue);

            // 4. RefDataConfigController invalidates preview cache on Post/Put/Delete
            var cfgSource = Substitute.For<IConfigValuesPersistentSource>();
            var roleChecker = Substitute.For<IRolePrivilegesChecker>();
            var cache = Substitute.For<IPreviewSnapshotCache>();
            roleChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);
            cfgSource.Add(Arg.Any<ConfigValueApiModel>()).Returns(new ConfigValueApiModel { Key = "K" });
            cfgSource.UpdateConfigValue(Arg.Any<ConfigValueApiModel>()).Returns(new ConfigValueApiModel { Key = "K" });
            cfgSource.RemoveConfigValue(1).Returns(true);
            var cfgCtrl = new RefDataConfigController(cfgSource, roleChecker, cache);
            cfgCtrl.Post(new ConfigValueApiModel { Key = "K" });
            cfgCtrl.Put(1, new ConfigValueApiModel { Key = "K" });
            cfgCtrl.Delete(1);
            cache.Received(3).InvalidateAll();

            // 5. VariablePreviewRateLimiter keys by oid claim and enforces per-user limit
            var limiter = new VariablePreviewRateLimiter();
            var oidUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("oid", "user-oid-1") }, "Test"));
            for (var i = 0; i < 60; i++)
            {
                Assert.IsTrue(limiter.TryAcquirePreviewPermit(oidUser));
            }
            Assert.IsFalse(limiter.TryAcquirePreviewPermit(oidUser));
            Assert.IsTrue(limiter.TryAcquirePreviewPermit(new ClaimsPrincipal()));

            // 6. GetScopeOptionDescriptors enforces rate limit (429)
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(false);
            var desc429 = _controller.GetScopeOptionDescriptors(null) as ObjectResult;
            Assert.IsNotNull(desc429);
            Assert.AreEqual(StatusCodes.Status429TooManyRequests, desc429!.StatusCode);
            _variablePreviewAuthorizer.TryAcquirePreviewPermit(Arg.Any<ClaimsPrincipal>()).Returns(true);

            // 7. PreviewSnapshotInvalidationFilter invalidates on 2xx mutation and skips GET / ByPage / 4xx
            var filterCache = Substitute.For<IPreviewSnapshotCache>();
            var filter = new PreviewSnapshotInvalidationFilter(filterCache);
            var postCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(
                new ActionContext(
                    new DefaultHttpContext { Request = { Method = HttpMethods.Put } },
                    new Microsoft.AspNetCore.Routing.RouteData(),
                    new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
                    {
                        ControllerName = "RefDataEnvironments",
                        ActionName = "Put"
                    }),
                new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
                controller: new object())
            {
                Result = new OkResult()
            };
            filter.OnActionExecuting(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
                postCtx, new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new Dictionary<string, object?>(), new object()));
            filter.OnActionExecuted(postCtx);
            filterCache.Received(1).InvalidateAll();

            // ByPage POST and PUT (ActionName = "Put" with ByPage route/path) should not invalidate
            var byPageCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(
                new ActionContext(
                    new DefaultHttpContext { Request = { Method = HttpMethods.Post } },
                    new Microsoft.AspNetCore.Routing.RouteData(),
                    new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
                    {
                        ControllerName = "RefDataServers",
                        ActionName = "GetServersByPage"
                    }),
                new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
                controller: new object())
            {
                Result = new OkResult()
            };
            filter.OnActionExecuted(byPageCtx);
            var putByPageHttp = new DefaultHttpContext { Request = { Method = HttpMethods.Put, Path = "/RefDataServers/ByPage" } };
            var putByPageCtx = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(
                new ActionContext(
                    putByPageHttp,
                    new Microsoft.AspNetCore.Routing.RouteData(),
                    new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
                    {
                        ControllerName = "RefDataServers",
                        ActionName = "Put",
                        AttributeRouteInfo = new Microsoft.AspNetCore.Mvc.Routing.AttributeRouteInfo { Template = "ByPage" }
                    }),
                new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
                controller: new object())
            {
                Result = new OkResult()
            };
            filter.OnActionExecuted(putByPageCtx);
            filterCache.Received(1).InvalidateAll();

            // Newly added daemon & permission controllers invalidate cache on 2xx mutation
            var extraContexts = new[] { "ServerDaemons", "RefDataDaemons", "RefDataUserPermissions", "RefDataPermission" }
                .Select(ctrlName => new Microsoft.AspNetCore.Mvc.Filters.ActionExecutedContext(
                    new ActionContext(
                        new DefaultHttpContext { Request = { Method = HttpMethods.Post } },
                        new Microsoft.AspNetCore.Routing.RouteData(),
                        new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor
                        {
                            ControllerName = ctrlName,
                            ActionName = "Post"
                        }),
                    new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
                    controller: new object())
                {
                    Result = new OkResult()
                });
            foreach (var ctx in extraContexts)
            {
                filter.OnActionExecuted(ctx);
            }
            filterCache.Received(5).InvalidateAll();
        }

        [TestMethod]
        public void ResetAppPassword_EnvironmentUsers_SqlPorts_AndErrorSerialization_BranchesCovered()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "TestUser"), new Claim(ClaimTypes.Role, "Admin") }, "TestAuth"));
            var nonAdminUser = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "TestUser") }, "TestAuth"));

            // 1. ResetAppPasswordController
            var dbSource = Substitute.For<IDatabasesPersistentSource>();
            var sqlReset = Substitute.For<Dorc.Core.Interfaces.ISqlUserPasswordReset>();
            var configValues = Substitute.For<IConfigValuesPersistentSource>();
            var resetLogger = Substitute.For<ILogger<ResetAppPasswordController>>();
            var securityChecker = Substitute.For<Dorc.Core.Interfaces.ISecurityPrivilegesChecker>();
            var configSettings = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
            var claimsReader = Substitute.For<Dorc.PersistentData.IClaimsPrincipalReader>();
            claimsReader.GetUserLogin(user).Returns("testlogin");

            var resetController = new ResetAppPasswordController(dbSource, sqlReset, configValues, resetLogger, securityChecker, configSettings, claimsReader)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };

            // Self-service Put when db is null
            dbSource.GetApplicationDatabaseForEnvFilter("testlogin", "Endur", "Env1").Returns((DatabaseApiModel?)null);
            var selfResetNullDb = (OkObjectResult)resetController.Put("Endur", "Env1");
            Assert.IsFalse(((ApiBoolResult)selfResetNullDb.Value!).Result);

            // ForUser Put when forbidden vs authorized vs exception
            securityChecker.CanModifyEnvironment(user, "Env1").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)resetController.Put("Endur", "Env1", "targetuser")).StatusCode);

            securityChecker.CanModifyEnvironment(user, "Env1").Returns(true);
            dbSource.GetApplicationDatabaseForEnvFilter("targetuser", "Endur", "Env1").Returns(_ => throw new InvalidOperationException("DB lookup failed"));
            var resetError = (ObjectResult)resetController.Put("Endur", "Env1", "targetuser");
            Assert.AreEqual(StatusCodes.Status500InternalServerError, resetError.StatusCode);
            Assert.AreEqual("An error occurred while resetting the application password.", resetError.Value);

            // 2. RefDataEnvironmentsUsersController
            var manageUsers = Substitute.For<IManageUsers>();
            var envSource = Substitute.For<IEnvironmentsPersistentSource>();
            var adSearcher = Substitute.For<IActiveDirectorySearcher>();
            var envMapper = Substitute.For<IEnvironmentMapper>();

            var envUsersController = new RefDataEnvironmentsUsersController(manageUsers, securityChecker, envSource, adSearcher, envMapper)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };

            envSource.GetEnvironmentOwnerId(10).Returns(string.Empty);
            var emptyOwnerResult = (ObjectResult)envUsersController.GetOwner(10);
            Assert.AreEqual(string.Empty, ((EnvironmentOwnerApiModel)emptyOwnerResult.Value!).DisplayName);

            envSource.GetEnvironmentOwnerId(11).Returns("S-1-5-21-123");
            adSearcher.GetUserDataById("S-1-5-21-123").Returns(new UserElementApiModel { DisplayName = "Owner Name" });
            var foundOwnerResult = (ObjectResult)envUsersController.GetOwner(11);
            Assert.AreEqual("Owner Name", ((EnvironmentOwnerApiModel)foundOwnerResult.Value!).DisplayName);

            adSearcher.GetUserDataById("S-1-5-21-123").Returns((UserElementApiModel)null!);
            var nullOwnerResult = (ObjectResult)envUsersController.GetOwner(11);
            Assert.AreEqual(string.Empty, ((EnvironmentOwnerApiModel)nullOwnerResult.Value!).DisplayName);

            envSource.GetEnvironmentOwnerId(11).Returns("dorc-cli");
            adSearcher.GetUserDataById("dorc-cli").Returns(_ => throw new ArgumentException("User with ID 'dorc-cli' not found in any source"));
            var m2mOwnerResult = (ObjectResult)envUsersController.GetOwner(11);
            Assert.AreEqual("dorc-cli", ((EnvironmentOwnerApiModel)m2mOwnerResult.Value!).DisplayName);

            Assert.IsInstanceOfType<BadRequestObjectResult>(envUsersController.UpdateOwner(11, null!));
            Assert.IsInstanceOfType<BadRequestObjectResult>(envUsersController.UpdateOwner(11, new EnvironmentOwnerApiModel { DisplayName = " " }));

            envSource.GetEnvironment(11, user).Returns((EnvironmentApiModel)null!);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)envUsersController.UpdateOwner(11, new EnvironmentOwnerApiModel { DisplayName = "NewOwner" })).StatusCode);

            envSource.GetEnvironment(11, user).Returns(new EnvironmentApiModel { EnvironmentId = 11, EnvironmentName = "Env1" });
            securityChecker.IsEnvironmentOwnerOrAdmin(user, "Env1").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)envUsersController.UpdateOwner(11, new EnvironmentOwnerApiModel { DisplayName = "NewOwner" })).StatusCode);

            securityChecker.IsEnvironmentOwnerOrAdmin(user, "Env1").Returns(true);
            var ownerElement = new UserElementApiModel { Pid = "sid-1", DisplayName = "NewOwner" };
            adSearcher.GetUserData("NewOwner").Returns(ownerElement);
            envSource.SetEnvironmentOwner(user, 11, ownerElement).Returns(true);
            Assert.AreEqual(StatusCodes.Status200OK, ((ObjectResult)envUsersController.UpdateOwner(11, new EnvironmentOwnerApiModel { DisplayName = "NewOwner" })).StatusCode);

            // 3. RefDataSqlPortsController
            var sqlPortsSource = Substitute.For<ISqlPortsPersistentSource>();
            var sqlPortsController = new RefDataSqlPortsController(sqlPortsSource)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = nonAdminUser } }
            };
            var portModel = new SqlPortApiModel { InstanceName = "SQL01", SqlPort = "1433" };
            Assert.Throws<UnauthorizedAccessException>(() => sqlPortsController.Delete(portModel));

            sqlPortsController.ControllerContext.HttpContext.User = user;
            Assert.AreEqual(StatusCodes.Status200OK, ((StatusCodeResult)sqlPortsController.Delete(portModel)).StatusCode);

            sqlPortsSource.When(s => s.DeleteSqlPort(portModel)).Do(_ => throw new ArgumentException("Port not found"));
            var badDelete = (ObjectResult)sqlPortsController.Delete(portModel);
            Assert.AreEqual(StatusCodes.Status400BadRequest, badDelete.StatusCode);
            Assert.AreEqual("Port not found", badDelete.Value);

            // 4. PropertyValuesController error branches
            _scopedPropertyValueEditor.GetPropertyValues("P1", "E1", Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new Dorc.Api.Services.NonEnoughRightsException("No rights"));
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)_controller.GetPropertyValues("P1", "E1")).StatusCode);

            _scopedPropertyValueEditor.GetPropertyValues("P2", "E1", Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new InvalidOperationException("Unexpected failure"));
            Assert.AreEqual(StatusCodes.Status500InternalServerError, ((ObjectResult)_controller.GetPropertyValues("P2", "E1")).StatusCode);

            _scopedPropertyValueEditor.GetPropertyValues(null!, "ForbiddenEnv", Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new Dorc.Api.Services.NonEnoughRightsException("No export rights"));
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)_controller.DownloadNonSecurePropertyValues("ForbiddenEnv")).StatusCode);

            _scopedPropertyValueEditor.GetPropertyValues(null!, "ErrorEnv", Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new InvalidOperationException("Export failure"));
            Assert.AreEqual(StatusCodes.Status500InternalServerError, ((ObjectResult)_controller.DownloadNonSecurePropertyValues("ErrorEnv")).StatusCode);

            // 5. RefDataAppServersController RBAC & reboot branches
            var serversSource = Substitute.For<IServersPersistentSource>();
            var roleChecker = Substitute.For<Dorc.PersistentData.IRolePrivilegesChecker>();
            var appServersController = new RefDataAppServersController(
                serversSource,
                securityChecker,
                roleChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = nonAdminUser } }
            };

            serversSource.GetServer("MissingSrv", nonAdminUser).Returns((ServerApiModel)null!);
            roleChecker.IsAdmin(nonAdminUser).Returns(false);
            Assert.IsInstanceOfType<NotFoundObjectResult>(appServersController.PutServerReboot("MissingSrv"));

            serversSource.GetServer("SRV01", nonAdminUser).Returns(new ServerApiModel
            {
                ServerId = 1,
                Name = "SRV01",
                EnvironmentNames = new List<string> { "Env1" }
            });
            serversSource.GetEnvironmentNamesForServerId(1).Returns(new List<string> { "Env1" });
            securityChecker.CanModifyEnvironment(nonAdminUser, "Env1").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)appServersController.PutServerReboot("SRV01")).StatusCode);

            // 6. RefDataEnvironmentsHistoryController RBAC & null guards
            var envHistorySource = Substitute.For<IEnvironmentHistoryPersistentSource>();
            Assert.Throws<ArgumentNullException>(() => new RefDataEnvironmentsHistoryController(envHistorySource, null!));
            var envHistoryController = new RefDataEnvironmentsHistoryController(envHistorySource, securityChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = nonAdminUser } }
            };

            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(null!)).StatusCode);
            // Missing or deleted environment (persistedEnvName is null/empty) must be rejected with 403 even if caller supplies EnvName
            envHistorySource.GetEnvironmentNameForHistoryId(99).Returns((string?)null);
            securityChecker.CanModifyEnvironment(nonAdminUser, "Env1").Returns(true);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(new EnvironmentHistoryApiModel { Id = 99, EnvName = "Env1", Comment = "c" })).StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(new EnvironmentHistoryApiModel { Id = 99, EnvName = null, Comment = "c" })).StatusCode);

            envHistorySource.GetEnvironmentNameForHistoryId(1).Returns("Env1");
            securityChecker.CanModifyEnvironment(nonAdminUser, "Env1").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(new EnvironmentHistoryApiModel { Id = 1, EnvName = "Env1", Comment = "c" })).StatusCode);

            securityChecker.CanModifyEnvironment(nonAdminUser, "Env1").Returns(true);
            Assert.AreEqual(200, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(new EnvironmentHistoryApiModel { Id = 1, EnvName = "Env1", Comment = "c" })).StatusCode);

            // Spoofed EnvName in payload when persisted history row belongs to a different restricted environment
            envHistorySource.GetEnvironmentNameForHistoryId(2).Returns("RestrictedHistoryEnv");
            securityChecker.CanModifyEnvironment(nonAdminUser, "RestrictedHistoryEnv").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Put(new EnvironmentHistoryApiModel { Id = 2, EnvName = "Env1", Comment = "spoofed" })).StatusCode);

            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Post(null!)).StatusCode);
            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Post(new UpdateEnvironmentHistoryRequest { EnvName = " " })).StatusCode);
            securityChecker.CanModifyEnvironment(nonAdminUser, "EnvForbidden").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Post(new UpdateEnvironmentHistoryRequest { EnvName = "EnvForbidden" })).StatusCode);
            Assert.AreEqual(200, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)envHistoryController.Post(new UpdateEnvironmentHistoryRequest { EnvName = "Env1" })).StatusCode);

            // 7. RequestStatusesController GetLog & Get error sanitization
            var requestsSource = Substitute.For<IRequestsPersistentSource>();
            var requestsStatusSource = Substitute.For<IRequestsStatusPersistentSource>();
            var reqStatusesController = new RequestStatusesController(
                requestsSource,
                requestsStatusSource,
                roleChecker,
                Substitute.For<ILogger<RequestStatusesController>>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = nonAdminUser } }
            };
            requestsSource.GetRequestForUser(500, nonAdminUser).Returns((DeploymentRequestApiModel)null!);
            Assert.AreEqual(404, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)reqStatusesController.GetLog(500)).StatusCode);

            requestsSource.GetRequestForUser(501, nonAdminUser).Returns(new DeploymentRequestApiModel { Id = 501 });
            requestsSource.GetRequestLog(501).Returns("LogLine1");
            Assert.AreEqual(StatusCodes.Status200OK, ((ObjectResult)reqStatusesController.GetLog(501)).StatusCode);

            requestsSource.GetRequestForUser(502, nonAdminUser).Returns(_ => throw new InvalidOperationException("DB connection error"));
            var statusErr = (ObjectResult)reqStatusesController.Get(502);
            Assert.AreEqual(StatusCodes.Status500InternalServerError, statusErr.StatusCode);
            Assert.AreEqual("DB connection error", statusErr.Value);

            // 8. RefDataGroupsController, RefDataScopedPropertyValuesController, RefDataUsersController
            var adGroupSource = Substitute.For<IAdGroupPersistentSource>();
            var groupsController = new RefDataGroupsController(adGroupSource);
            adGroupSource.GetAdGroup("MissingGroup").Returns((Dorc.PersistentData.Model.AdGroup)null!);
            Assert.AreEqual(404, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)groupsController.Get("MissingGroup")).StatusCode);
            adGroupSource.GetAdGroup("FoundGroup").Returns(new Dorc.PersistentData.Model.AdGroup { Id = 5, Name = "FoundGroup" });
            Assert.AreEqual(StatusCodes.Status200OK, ((ObjectResult)groupsController.Get("FoundGroup")).StatusCode);

            var scopedController = new RefDataScopedPropertyValuesController(
                Substitute.For<IPropertyValuesPersistentSource>(),
                envSource,
                roleChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = nonAdminUser } }
            };
            envSource.EnvironmentExists("RestrictedEnv").Returns(true);
            envSource.GetEnvironment("RestrictedEnv", nonAdminUser).Returns((EnvironmentApiModel)null!);
            Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)scopedController.Put(new PagedDataOperators(), "RestrictedEnv")).StatusCode);

            var manageUsersForController = Substitute.For<IManageUsers>();
            manageUsersForController.GetUsersList<UserApiModel>().Returns(new List<UserApiModel>
            {
                new UserApiModel { DisplayName = null!, LanId = "DOMAIN\\alice" }
            });
            var usersController = new RefDataUsersController(manageUsersForController);
            Assert.AreEqual("DOMAIN\\alice", usersController.GetByName("domain\\ALICE").LanId);
        }
    }
}
