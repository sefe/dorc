using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class MakeLikeProdControllerTests
    {
        private ILogger<MakeLikeProdController> _logger;
        private IDeploymentRequestSubmitter _requestSubmitter;
        private IEnvironmentsPersistentSource _environmentsPersistentSource;
        private ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private IEnvBackups _envBackups;
        private IBundledRequestsPersistentSource _bundledRequestsPersistentSource;
        private IVariableResolver _variableResolver;
        private IBundledRequestVariableLoader _bundledRequestVariableLoader;
        private IProjectsPersistentSource _projectsPersistentSource;
        private IClaimsPrincipalReader _claimsPrincipalReader;
        private IRequestsPersistentSource _requestsPersistentSource;
        private IRequestService _requestService;
        private MakeLikeProdController _controller;
        private ClaimsPrincipal _user;

        [TestInitialize]
        public void Setup()
        {
            _logger = Substitute.For<ILogger<MakeLikeProdController>>();
            _requestSubmitter = Substitute.For<IDeploymentRequestSubmitter>();
            _environmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            _securityPrivilegesChecker = Substitute.For<ISecurityPrivilegesChecker>();
            _envBackups = Substitute.For<IEnvBackups>();
            _bundledRequestsPersistentSource = Substitute.For<IBundledRequestsPersistentSource>();
            _variableResolver = Substitute.For<IVariableResolver>();
            _bundledRequestVariableLoader = Substitute.For<IBundledRequestVariableLoader>();
            _projectsPersistentSource = Substitute.For<IProjectsPersistentSource>();
            _claimsPrincipalReader = Substitute.For<IClaimsPrincipalReader>();
            _requestsPersistentSource = Substitute.For<IRequestsPersistentSource>();
            _requestService = Substitute.For<IRequestService>();

            _controller = new MakeLikeProdController(
                _logger,
                _requestSubmitter,
                _environmentsPersistentSource,
                _securityPrivilegesChecker,
                _envBackups,
                _bundledRequestsPersistentSource,
                _variableResolver,
                _bundledRequestVariableLoader,
                _projectsPersistentSource,
                _claimsPrincipalReader,
                _requestsPersistentSource,
                _requestService)
            {
                ControllerContext = new ControllerContext()
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            _user = new ClaimsPrincipal(new ClaimsIdentity(new Claim[] {
                new Claim(ClaimTypes.Name, "TestUser"),
                new Claim(ClaimTypes.Email, "testuser@example.com")
            }));
            _controller.HttpContext.User = _user;
        }

        [TestMethod]
        public void Put_SetsAllRequestIdsVariable_WithSingleJobRequest()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest = new RequestDto
            {
                Project = "TestProject",
                BuildUrl = "http://build.url",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>()
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest),
                    Sequence = 1
                }
            };

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue(Arg.Any<string>()).Returns(new VariableValue { Value = "test", Type = typeof(string) });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            _requestService.Received(1).CreateRequest(
                Arg.Is<RequestDto>(request =>
                    request.Project == "TestProject" &&
                    request.Environment == targetEnv &&
                    request.BuildUrl == "http://build.url"),
                _user);
            _requestSubmitter.DidNotReceiveWithAnyArgs().SubmitRequest(
                default!, default!, default!, default!, default!, default!, default!);
            _variableResolver.Received(1).SetPropertyValue("StartingRequestId", "12345");
            _variableResolver.Received(1).SetPropertyValue("AllRequestIds", "12345");
        }

        [TestMethod]
        public void Put_MarksAllRequestDerivedVariablesAsRequestSupplied()
        {
            var request = new MakeLikeProdRequest
            {
                TargetEnv = "TestEnv",
                DataBackup = "Live Snap",
                BundleName = "TestBundle",
                BundleProperties = new List<RequestProperty>
                {
                    new() { PropertyName = "RequestedProperty", PropertyValue = "request value" }
                }
            };

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, request.TargetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(request.TargetEnv)
                .Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(request.BundleName)
                .Returns(Array.Empty<BundledRequestsApiModel>());
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");

            _controller.Put(request);

            _variableResolver.Received(1)
                .SetRequestSuppliedPropertyValue("DataBackup", request.DataBackup);
            _variableResolver.Received(1)
                .SetRequestSuppliedPropertyValue("TargetEnvironmentName", request.TargetEnv);
            _variableResolver.Received(1)
                .SetRequestSuppliedPropertyValue("RequestedProperty", "request value");
            _variableResolver.DidNotReceive()
                .SetPropertyValue("DataBackup", Arg.Any<string>());
            _variableResolver.DidNotReceive()
                .SetPropertyValue("TargetEnvironmentName", Arg.Any<string>());
            _variableResolver.DidNotReceive()
                .SetPropertyValue("RequestedProperty", Arg.Any<string>());
        }

        [TestMethod]
        public void Put_SetsAllRequestIdsVariable_WithMultipleRequests()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest1 = new RequestDto
            {
                Project = "TestProject1",
                BuildUrl = "http://build.url/1",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>()
            };

            var jobRequest2 = new RequestDto
            {
                Project = "TestProject2",
                BuildUrl = "http://build.url/2",
                BuildText = "Build 2.0",
                Components = new List<string> { "Component2" },
                RequestProperties = new List<RequestProperty>()
            };

            var copyEnvBuildRequest = new CopyEnvBuildRequest
            {
                SourceEnvironmentName = "SourceEnv",
                ProjectName = "TestProject3",
                Components = new List<int> { 100, 101 }
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest1),
                    Sequence = 1
                },
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest2),
                    Sequence = 2
                },
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.CopyEnvBuild,
                    Request = System.Text.Json.JsonSerializer.Serialize(copyEnvBuildRequest),
                    Sequence = 3
                }
            };

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            
            // First job request returns 12345
            _requestService.CreateRequest(
                    Arg.Is<RequestDto>(request => request.Project == "TestProject1"),
                    Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            
            // Second job request returns 12346
            _requestService.CreateRequest(
                    Arg.Is<RequestDto>(request => request.Project == "TestProject2"),
                    Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12346 });
            
            // CopyEnvBuild returns two request IDs
            _requestSubmitter.CopyEnvBuildWithComponentIds(Arg.Any<string>(), Arg.Any<string>(), 
                Arg.Any<string>(), Arg.Any<int[]>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new List<int> { 12347, 12348 });
            
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue(Arg.Any<string>()).Returns(new VariableValue { Value = "test", Type = typeof(string) });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            _variableResolver.Received(1).SetPropertyValue("StartingRequestId", "12345");
            _variableResolver.Received(1).SetPropertyValue("AllRequestIds", "12345,12346,12347,12348");
        }

        [TestMethod]
        public void Put_DoesNotSetAllRequestIds_WhenNoRequestsCreated()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var bundledRequests = new List<BundledRequestsApiModel>(); // Empty list

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            _variableResolver.DidNotReceive().SetPropertyValue("StartingRequestId", Arg.Any<string>());
            _variableResolver.DidNotReceive().SetPropertyValue("AllRequestIds", Arg.Any<string>());
        }

        [TestMethod]
        public void Put_ResolvesAllRequestIdsPlaceholder_InRequestDetails()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest = new RequestDto
            {
                Project = "TestProject",
                BuildUrl = "http://build.url",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>
                {
                    new RequestProperty { PropertyName = "NotifyRequestIds", PropertyValue = "$AllRequestIds$" }
                }
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest),
                    Sequence = 1
                }
            };

            // Create request details with unresolved $AllRequestIds$
            var serializer = new DeploymentRequestDetailSerializer();
            var requestDetail = new DeploymentRequestDetail
            {
                EnvironmentName = targetEnv,
                Components = new List<string> { "Component1" },
                BuildDetail = new BuildDetail { Project = "TestProject", BuildNumber = "1.0" },
                Properties = new List<PropertyPair>
                {
                    new PropertyPair("NotifyRequestIds", "$AllRequestIds$")
                }
            };
            var requestDetailsXml = serializer.Serialize(requestDetail);

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            // Return the literal $AllRequestIds$ since it's not resolved yet
            _variableResolver.GetPropertyValue("NotifyRequestIds").Returns(new VariableValue { Value = "$AllRequestIds$", Type = typeof(string) });

            // Mock the request that contains $AllRequestIds$ placeholder
            _requestsPersistentSource.GetRequest(12345).Returns(new DeploymentRequestApiModel
            {
                Id = 12345,
                RequestDetails = requestDetailsXml
            });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            // Verify that UpdateRequestDetails was called with the resolved value
            _requestsPersistentSource.Received(1).UpdateRequestDetails(12345, Arg.Is<string>(s => s.Contains("12345") && !s.Contains("$AllRequestIds$")));
        }

        [TestMethod]
        public void Put_AddsAllRequestIdsProperty_EvenWhenNoPlaceholderPresent()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest = new RequestDto
            {
                Project = "TestProject",
                BuildUrl = "http://build.url",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>()
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest),
                    Sequence = 1
                }
            };

            // Create request details without $AllRequestIds$ placeholder
            var serializer = new DeploymentRequestDetailSerializer();
            var requestDetail = new DeploymentRequestDetail
            {
                EnvironmentName = targetEnv,
                Components = new List<string> { "Component1" },
                BuildDetail = new BuildDetail { Project = "TestProject", BuildNumber = "1.0" },
                Properties = new List<PropertyPair>()
            };
            var requestDetailsXml = serializer.Serialize(requestDetail);

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue(Arg.Any<string>()).Returns(new VariableValue { Value = "test", Type = typeof(string) });

            // Mock the request without $AllRequestIds$ placeholder
            _requestsPersistentSource.GetRequest(12345).Returns(new DeploymentRequestApiModel
            {
                Id = 12345,
                RequestDetails = requestDetailsXml
            });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            // Verify that UpdateRequestDetails WAS called to add AllRequestIds property
            _requestsPersistentSource.Received(1).UpdateRequestDetails(12345, Arg.Is<string>(s =>
                s.Contains("<Name>AllRequestIds</Name>") && s.Contains("<Value>12345</Value>")));
        }

        [TestMethod]
        public void Put_AddsAllRequestIdsProperty_ToAllRequestsInBundle()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest1 = new RequestDto
            {
                Project = "TestProject1",
                BuildUrl = "http://build.url/1",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>()
            };

            var jobRequest2 = new RequestDto
            {
                Project = "TestProject2",
                BuildUrl = "http://build.url/2",
                BuildText = "Build 2.0",
                Components = new List<string> { "Component2" },
                RequestProperties = new List<RequestProperty>()
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest1),
                    Sequence = 1
                },
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest2),
                    Sequence = 2
                }
            };

            // Create request details without $AllRequestIds$ placeholder for both requests
            var serializer = new DeploymentRequestDetailSerializer();
            var requestDetail1 = new DeploymentRequestDetail
            {
                EnvironmentName = targetEnv,
                Components = new List<string> { "Component1" },
                BuildDetail = new BuildDetail { Project = "TestProject1", BuildNumber = "1.0" },
                Properties = new List<PropertyPair>()
            };
            var requestDetail2 = new DeploymentRequestDetail
            {
                EnvironmentName = targetEnv,
                Components = new List<string> { "Component2" },
                BuildDetail = new BuildDetail { Project = "TestProject2", BuildNumber = "2.0" },
                Properties = new List<PropertyPair>()
            };

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);

            _requestService.CreateRequest(
                    Arg.Is<RequestDto>(request => request.Project == "TestProject1"),
                    Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            _requestService.CreateRequest(
                    Arg.Is<RequestDto>(request => request.Project == "TestProject2"),
                    Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12346 });

            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue(Arg.Any<string>()).Returns(new VariableValue { Value = "test", Type = typeof(string) });

            // Mock both requests
            _requestsPersistentSource.GetRequest(12345).Returns(new DeploymentRequestApiModel
            {
                Id = 12345,
                RequestDetails = serializer.Serialize(requestDetail1)
            });
            _requestsPersistentSource.GetRequest(12346).Returns(new DeploymentRequestApiModel
            {
                Id = 12346,
                RequestDetails = serializer.Serialize(requestDetail2)
            });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            // Verify that UpdateRequestDetails was called for BOTH requests with AllRequestIds containing both IDs
            _requestsPersistentSource.Received(1).UpdateRequestDetails(12345, Arg.Is<string>(s =>
                s.Contains("<Name>AllRequestIds</Name>") && s.Contains("<Value>12345,12346</Value>")));
            _requestsPersistentSource.Received(1).UpdateRequestDetails(12346, Arg.Is<string>(s =>
                s.Contains("<Name>AllRequestIds</Name>") && s.Contains("<Value>12345,12346</Value>")));
        }

        [TestMethod]
        public void Put_DoesNotDuplicateAllRequestIdsProperty_WhenAlreadyPresent()
        {
            // Arrange
            var targetEnv = "TestEnv";
            var bundleName = "TestBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest = new RequestDto
            {
                Project = "TestProject",
                BuildUrl = "http://build.url",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>()
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest),
                    Sequence = 1
                }
            };

            // Create request details that already has AllRequestIds property
            var serializer = new DeploymentRequestDetailSerializer();
            var requestDetail = new DeploymentRequestDetail
            {
                EnvironmentName = targetEnv,
                Components = new List<string> { "Component1" },
                BuildDetail = new BuildDetail { Project = "TestProject", BuildNumber = "1.0" },
                Properties = new List<PropertyPair>
                {
                    new PropertyPair("AllRequestIds", "existing-value")
                }
            };
            var requestDetailsXml = serializer.Serialize(requestDetail);

            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 12345 });
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue(Arg.Any<string>()).Returns(new VariableValue { Value = "test", Type = typeof(string) });

            // Mock the request with existing AllRequestIds property
            _requestsPersistentSource.GetRequest(12345).Returns(new DeploymentRequestApiModel
            {
                Id = 12345,
                RequestDetails = requestDetailsXml
            });

            // Act
            var result = _controller.Put(mlpRequest);

            // Assert
            // Verify that UpdateRequestDetails was NOT called since AllRequestIds property already exists
            _requestsPersistentSource.DidNotReceive().UpdateRequestDetails(Arg.Any<int>(), Arg.Any<string>());
        }

        [TestMethod]
        public void Put_Returns403WithEnvironmentAndOwner_WhenUserHasNeitherWriteNorOwner()
        {
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = "Endur DV 10",
                DataBackup = "Live Snap",
                BundleName = "EndurMLPMini",
                BundleProperties = new List<RequestProperty>()
            };

            _environmentsPersistentSource.GetEnvironment("Endur DV 10")
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentName = "Endur DV 10",
                    EnvironmentIsProd = false,
                    Details = new EnvironmentDetailsApiModel
                    {
                        EnvironmentOwner = "Jane Doe"
                    }
                });
            _securityPrivilegesChecker.CanModifyEnvironment(_user, "Endur DV 10").Returns(false);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Endur DV 10").Returns(false);

            var result = _controller.Put(mlpRequest) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            Assert.AreEqual(
                "You do not have Write or Owner permission on environment 'Endur DV 10' (current owner: Jane Doe). Only an Environment Writer, Owner, or DOrc Admin can queue a Bundle Request.",
                result.Value);
        }

        [TestMethod]
        public void Put_AllowsBundleRequest_WhenUserHasWriteOnNonProdEnvironment()
        {
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = "Endur DV 10",
                DataBackup = "Live Snap",
                BundleName = "EndurMLPMini",
                BundleProperties = new List<RequestProperty>()
            };

            _environmentsPersistentSource.GetEnvironment("Endur DV 10")
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentName = "Endur DV 10",
                    EnvironmentIsProd = false
                });
            _securityPrivilegesChecker.CanModifyEnvironment(_user, "Endur DV 10").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Endur DV 10").Returns(false);
            _bundledRequestsPersistentSource.GetRequestsForBundle("EndurMLPMini").Returns(new List<BundledRequestsApiModel>());
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");

            var result = _controller.Put(mlpRequest) as OkObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
        }

        [TestMethod]
        public void Put_Returns403_WhenTargetEnvironmentIsProduction()
        {
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = "Endur PROD",
                DataBackup = "Live Snap",
                BundleName = "EndurMLPMini",
                BundleProperties = new List<RequestProperty>()
            };

            _environmentsPersistentSource.GetEnvironment("Endur PROD")
                .Returns(new EnvironmentApiModel
                {
                    EnvironmentName = "Endur PROD",
                    EnvironmentIsProd = true
                });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Endur PROD").Returns(true);

            var result = _controller.Put(mlpRequest) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            Assert.AreEqual(
                "Bundle Requests cannot be run against production environment 'Endur PROD'.",
                result.Value);
        }

        [TestMethod]
        public void Put_OmitsBuiltInAndOperatorWithheldProperties_WhilePreservingLegitimateProperties()
        {
            const string targetEnv = "Endur DV 10";
            const string bundleName = "SecurityWithholdingBundle";
            const string operatorWithheldKey = "OperatorOnlyVaultPassword";

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [ScriptScopeConfigValues.WithheldKeysSetting] = operatorWithheldKey
                })
                .Build();
            var scriptScopeConfigValues = new ScriptScopeConfigValues(configuration);
            var loader = new BundledRequestVariableLoader();
            var resolver = new BundledRequestVariableResolver(
                loader,
                new PropertyExpressionEvaluator(Substitute.For<ILogger<PropertyExpressionEvaluator>>()),
                new PropertyEvaluator(),
                scriptScopeConfigValues);

            var controller = new MakeLikeProdController(
                _logger,
                _requestSubmitter,
                _environmentsPersistentSource,
                _securityPrivilegesChecker,
                _envBackups,
                _bundledRequestsPersistentSource,
                resolver,
                loader,
                _projectsPersistentSource,
                _claimsPrincipalReader,
                _requestsPersistentSource,
                _requestService)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = _user }
                }
            };

            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>
                {
                    new() { PropertyName = "LegitBundleOverride", PropertyValue = "override-value" },
                    new() { PropertyName = "DORC_WebDeployPassword", PropertyValue = "withheld-bundle-override" }
                }
            };

            var jobRequest1 = new RequestDto
            {
                Project = "ProjectOne",
                BuildUrl = "http://build.url/1",
                BuildText = "Build 1.0",
                Components = new List<string> { "Comp1" },
                RequestProperties = new List<RequestProperty>
                {
                    new() { PropertyName = "DORC_ProdDeployPassword", PropertyValue = "stored-prod-secret" },
                    new() { PropertyName = operatorWithheldKey, PropertyValue = "stored-operator-secret" },
                    new() { PropertyName = "LegitStaticProp", PropertyValue = "allowed-static" },
                    new() { PropertyName = "LegitEnvProp", PropertyValue = "$TargetEnvironmentName$" },
                    new() { PropertyName = "LegitOverrideProp", PropertyValue = "$LegitBundleOverride$", IsSensitive = true }
                }
            };

            var jobRequest2 = new RequestDto
            {
                Project = "ProjectTwo",
                BuildUrl = "http://build.url/2",
                BuildText = "Build 2.0",
                Components = new List<string> { "Comp2" },
                RequestProperties = new List<RequestProperty>
                {
                    new() { PropertyName = "dorc_proddeploypassword", PropertyValue = "stored-prod-secret-2" },
                    new() { PropertyName = operatorWithheldKey.ToUpperInvariant(), PropertyValue = "stored-operator-secret-2" },
                    new() { PropertyName = "SecondJobLegitProp", PropertyValue = "second-allowed" }
                }
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new()
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest1),
                    Sequence = 1
                },
                new()
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest2),
                    Sequence = 2
                }
            };

            var submittedRequests = new List<RequestDto>();
            var nextId = 5001;
            _environmentsPersistentSource.GetEnvironment(targetEnv)
                .Returns(new EnvironmentApiModel { EnvironmentName = targetEnv, EnvironmentIsProd = false });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _requestService.CreateRequest(Arg.Any<RequestDto>(), _user)
                .Returns(call =>
                {
                    submittedRequests.Add(call.Arg<RequestDto>());
                    return new RequestStatusDto { Id = nextId++ };
                });

            var rawResult = controller.Put(mlpRequest);
            Assert.IsInstanceOfType(rawResult, typeof(OkObjectResult));
            var result = (OkObjectResult)rawResult;

            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            Assert.AreEqual(2, submittedRequests.Count);

            var firstJobProps = submittedRequests[0].RequestProperties.ToDictionary(p => p.PropertyName, p => p, StringComparer.OrdinalIgnoreCase);
            Assert.IsFalse(firstJobProps.ContainsKey("DORC_ProdDeployPassword"));
            Assert.IsFalse(firstJobProps.ContainsKey("DORC_WebDeployPassword"));
            Assert.IsFalse(firstJobProps.ContainsKey(operatorWithheldKey));
            Assert.AreEqual(3, firstJobProps.Count);
            Assert.IsTrue(firstJobProps.TryGetValue("LegitStaticProp", out var legitStaticProp));
            Assert.AreEqual("allowed-static", legitStaticProp.PropertyValue);
            Assert.IsTrue(firstJobProps.TryGetValue("LegitEnvProp", out var legitEnvProp));
            Assert.AreEqual(targetEnv, legitEnvProp.PropertyValue);
            Assert.IsTrue(firstJobProps.TryGetValue("LegitOverrideProp", out var legitOverrideProp));
            Assert.AreEqual("override-value", legitOverrideProp.PropertyValue);
            Assert.IsTrue(legitOverrideProp.IsSensitive);

            var secondJobProps = submittedRequests[1].RequestProperties.ToDictionary(p => p.PropertyName, p => p, StringComparer.OrdinalIgnoreCase);
            Assert.IsFalse(secondJobProps.ContainsKey("DORC_ProdDeployPassword"));
            Assert.IsFalse(secondJobProps.ContainsKey(operatorWithheldKey));
            Assert.AreEqual(1, secondJobProps.Count);
            Assert.IsTrue(secondJobProps.TryGetValue("SecondJobLegitProp", out var secondJobLegitProp));
            Assert.AreEqual("second-allowed", secondJobLegitProp.PropertyValue);
        }

        [TestMethod]
        public void Put_OmitsPropertiesWhenResolverReturnsNull_WithoutThrowing()
        {
            const string targetEnv = "TestEnv";
            const string bundleName = "NullPropertyBundle";
            var mlpRequest = new MakeLikeProdRequest
            {
                TargetEnv = targetEnv,
                DataBackup = "Live Snap",
                BundleName = bundleName,
                BundleProperties = new List<RequestProperty>()
            };

            var jobRequest = new RequestDto
            {
                Project = "TestProject",
                BuildUrl = "http://build.url",
                BuildText = "Build 1.0",
                Components = new List<string> { "Component1" },
                RequestProperties = new List<RequestProperty>
                {
                    new() { PropertyName = "DORC_ProdDeployPassword", PropertyValue = "withheld" },
                    new() { PropertyName = "LegitProp", PropertyValue = "preserved" }
                }
            };

            var bundledRequests = new List<BundledRequestsApiModel>
            {
                new()
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobRequest),
                    Sequence = 1
                }
            };

            RequestDto? capturedRequest = null;
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, targetEnv).Returns(true);
            _environmentsPersistentSource.GetEnvironment(targetEnv).Returns(new EnvironmentApiModel { EnvironmentIsProd = false });
            _bundledRequestsPersistentSource.GetRequestsForBundle(bundleName).Returns(bundledRequests);
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");
            _variableResolver.GetPropertyValue("DORC_ProdDeployPassword").Returns((VariableValue?)null);
            _variableResolver.GetPropertyValue("LegitProp").Returns(new VariableValue { Value = "preserved", Type = typeof(string) });
            _requestService.CreateRequest(Arg.Any<RequestDto>(), _user)
                .Returns(call =>
                {
                    capturedRequest = call.Arg<RequestDto>();
                    return new RequestStatusDto { Id = 12345 };
                });

            var rawResult = _controller.Put(mlpRequest);
            Assert.IsInstanceOfType(rawResult, typeof(OkObjectResult));
            var result = (OkObjectResult)rawResult;

            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            Assert.IsNotNull(capturedRequest);
            var singleProp = capturedRequest.RequestProperties.Single();
            Assert.AreEqual("LegitProp", singleProp.PropertyName);
            Assert.AreEqual("preserved", singleProp.PropertyValue);
        }

        [TestMethod]
        public void Put_ValidatesInputsTargetEnvNullPropertiesAndFailedCreateRequest()
        {
            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.Put(null!)).StatusCode);
            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.Put(new MakeLikeProdRequest { TargetEnv = "", BundleName = "B1" })).StatusCode);
            Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.Put(new MakeLikeProdRequest { TargetEnv = "Env1", BundleName = " " })).StatusCode);

            _environmentsPersistentSource.GetEnvironment("MissingEnv").Returns((EnvironmentApiModel)null!);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "MissingEnv").Returns(true);
            Assert.AreEqual(404, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.Put(new MakeLikeProdRequest { TargetEnv = "MissingEnv", BundleName = "B1" })).StatusCode);

            _environmentsPersistentSource.GetEnvironment("Env1").Returns(new EnvironmentApiModel { EnvironmentName = "Env1", EnvironmentIsProd = false });
            _securityPrivilegesChecker.CanModifyEnvironment(_user, "Env1").Returns(true);
            _claimsPrincipalReader.GetUserEmail(_user).Returns("testuser@example.com");

            var jobWithoutProps = new RequestDto
            {
                Project = "TestProj",
                BuildUrl = "http://build.url",
                Components = new List<string> { "Comp1" },
                RequestProperties = null!
            };
            var copyWithoutComps = new CopyEnvBuildRequest
            {
                SourceEnvironmentName = "SrcEnv",
                ProjectName = "TestProj",
                Components = null!
            };

            // When CreateRequest returns null or Id <= 0, Put returns 500 InternalServerError
            _bundledRequestsPersistentSource.GetRequestsForBundle("FailBundle").Returns(new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobWithoutProps),
                    Sequence = 1
                }
            });
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 0, Status = "Failed to submit" });

            var failResult = _controller.Put(new MakeLikeProdRequest
            {
                TargetEnv = "Env1",
                BundleName = "FailBundle",
                BundleProperties = null!
            });
            Assert.AreEqual(StatusCodes.Status500InternalServerError, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)failResult).StatusCode);

            // When CreateRequest succeeds and CopyEnvBuild has null Components, CopyEnvBuildAllComponents is invoked
            _bundledRequestsPersistentSource.GetRequestsForBundle("CopyAllBundle").Returns(new List<BundledRequestsApiModel>
            {
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.JobRequest,
                    Request = System.Text.Json.JsonSerializer.Serialize(jobWithoutProps),
                    Sequence = 1
                },
                new BundledRequestsApiModel
                {
                    Type = BundledRequestType.CopyEnvBuild,
                    Request = System.Text.Json.JsonSerializer.Serialize(copyWithoutComps),
                    Sequence = 2
                }
            });
            _requestService.CreateRequest(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new RequestStatusDto { Id = 9001, Status = "Pending" });
            _requestSubmitter.CopyEnvBuildAllComponents("SrcEnv", "Env1", "TestProj", _user)
                .Returns(new List<int> { 9002 });

            var okResult = _controller.Put(new MakeLikeProdRequest
            {
                TargetEnv = "Env1",
                BundleName = "CopyAllBundle",
                BundleProperties = null!
            });
            Assert.IsInstanceOfType<OkObjectResult>(okResult);
            _requestSubmitter.Received(1).CopyEnvBuildAllComponents("SrcEnv", "Env1", "TestProj", _user);
        }
    }
}
