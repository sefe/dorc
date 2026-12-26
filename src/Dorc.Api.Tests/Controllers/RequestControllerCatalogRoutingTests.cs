using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.OpenSearchData.Sources.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Api.Tests.Controllers;

[TestClass]
public class RequestControllerCatalogRoutingTests
{
    private const string Project = "project";
    private const string Environment = "environment";
    private IRequestService _service = null!;
    private IProjectsPersistentSource _projects = null!;
    private ISecurityPrivilegesChecker _security = null!;
    private IRequestsPersistentSource _requests = null!;
    private RequestController _controller = null!;

    [TestInitialize]
    public void Setup()
    {
        _service = Substitute.For<IRequestService>();
        _projects = Substitute.For<IProjectsPersistentSource>();
        _security = Substitute.For<ISecurityPrivilegesChecker>();
        _requests = Substitute.For<IRequestsPersistentSource>();
        var environments = Substitute.For<IEnvironmentsPersistentSource>();
        var directoryFactory = Substitute.For<IDirectorySearcherFactory>();
        directoryFactory.GetEntraSearcher().Returns(Substitute.For<IActiveDirectorySearcher>());
        _projects.GetProject(Project).Returns(new ProjectApiModel { ProjectName = Project });
        environments.GetEnvironment(Environment).Returns(new EnvironmentApiModel { EnvironmentName = Environment });
        _security.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), Environment).Returns(true);
        _service.CreateRequestAsync(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new RequestStatusDto { Id = 42, Status = "Pending" });
        _controller = new RequestController(
            _service, _security, NullLogger<RequestController>.Instance,
            Substitute.For<IDeployableArtefactResolver>(), _requests,
            _projects, Substitute.For<IClaimsPrincipalReader>(), Substitute.For<IDeploymentEventsPublisher>(),
            Substitute.For<IConfigurationSettings>(), environments, directoryFactory,
            Substitute.For<IDeploymentLogService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static ComponentApiModel CatalogComponent(string name) => new()
    {
        ComponentName = name,
        TerraformSourceType = TerraformSourceType.Catalog,
        TerraformTemplateName = "cosmosdb",
        TerraformTemplateVersion = "1.0.0"
    };

    private static RequestDto Request(params string[] components) => new()
    {
        Project = Project,
        Environment = Environment,
        Components = components
    };

    [TestMethod]
    public void Restart_RetiredBackendReturnsConflictWithoutArchivingOrRequeueing()
    {
        _requests.GetRequestForUser(42, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 42, EnvironmentName = Environment, Status = "Failed"
        });
        _requests.When(r => r.EnsureRequestBackendNotRetired(42))
            .Do(_ => throw new TerraformBackendRetiredException());
        Assert.IsInstanceOfType<ConflictObjectResult>(_controller.RestartPost(42));
        _requests.DidNotReceive().ArchiveCurrentAttempt(Arg.Any<int>());
        _requests.DidNotReceive().UpdateRequestStatus(Arg.Any<int>(), Arg.Any<DeploymentRequestStatus>(), Arg.Any<string>());
    }

    [TestMethod]
    public async Task Post_AllCatalogWithoutAnyBuildMetadata_SubmitsVerifiedCatalogRequest()
    {
        _projects.GetComponentsForProject(Project).Returns(new[]
        {
            CatalogComponent("cosmos"), CatalogComponent("storage")
        });
        var request = Request("cosmos", "storage");

        var result = await _controller.Post(request);

        Assert.IsInstanceOfType<OkObjectResult>(result);
        Assert.AreEqual(BuildDetails.CatalogSentinel, request.BuildUrl);
        Assert.IsNull(request.BuildText);
        Assert.IsNull(request.BuildNum);
        await _service.Received(1).CreateRequestAsync(request, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task Post_MixedComponentsWithoutBuildMetadata_RejectsBeforeSubmission()
    {
        _projects.GetComponentsForProject(Project).Returns(new[]
        {
            CatalogComponent("cosmos"), new ComponentApiModel { ComponentName = "legacy" }
        });

        var result = await _controller.Post(Request("cosmos", "legacy"));

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        StringAssert.Contains((string)((BadRequestObjectResult)result).Value!, "build artifact");
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [DataTestMethod]
    [DataRow(null, null, "Either BuildText or BuildUrl must be provided.")]
    [DataRow("build", null, "BuildNum must be provided.")]
    public async Task Post_NonCatalogWithoutRequiredBuildMetadata_RetainsValidation(
        string? buildText, string? buildNum, string expectedMessage)
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { new ComponentApiModel { ComponentName = "legacy" } });
        var request = Request("legacy");
        request.BuildText = buildText!;
        request.BuildNum = buildNum!;

        var result = await _controller.Post(request);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual(expectedMessage, ((BadRequestObjectResult)result).Value);
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task Post_LegacyWithBuildMetadataAndNoUrl_PreservesArtifactFallback()
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { new ComponentApiModel { ComponentName = "legacy" } });
        var request = Request("legacy");
        request.BuildText = "build";
        request.BuildNum = "123";

        Assert.IsInstanceOfType<OkObjectResult>(await _controller.Post(request));
        Assert.IsNull(request.BuildUrl);
        await _service.Received(1).CreateRequestAsync(request, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>());
    }

    [TestMethod]
    public async Task Post_ArtifactBackedCatalogWithoutBuildNumber_RetainsValidation()
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { CatalogComponent("cosmos") });
        var request = Request("cosmos");
        request.BuildUrl = "https://example.test/build";

        var result = await _controller.Post(request);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        Assert.AreEqual("BuildNum must be provided.", ((BadRequestObjectResult)result).Value);
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task Post_ClientSuppliedSentinel_CannotBypassCatalogVerification()
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { new ComponentApiModel { ComponentName = "legacy" } });
        var request = Request("legacy");
        request.BuildUrl = BuildDetails.CatalogSentinel;

        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Post(request));
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task Post_NoEnvironmentAuthority_DoesNotResolveCatalogBindings()
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { CatalogComponent("cosmos") });
        _security.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), Environment).Returns(false);

        var result = await _controller.Post(Request("cosmos"));

        Assert.AreEqual(StatusCodes.Status403Forbidden, ((ObjectResult)result).StatusCode);
        _projects.Received(1).GetComponentsForProject(Project);
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task Post_ConcurrentMissingComponentAndNullCatalogBinding_HaveSameOpaqueRejection()
    {
        var incomplete = CatalogComponent("cosmos");
        incomplete.TerraformTemplateVersion = null;
        _projects.GetComponentsForProject(Project).Returns(new[] { incomplete });
        var missingBinding = (BadRequestObjectResult)await _controller.Post(Request("cosmos"));
        _projects.GetComponentsForProject(Project).Returns(new[] { CatalogComponent("cosmos") }, Array.Empty<ComponentApiModel>());

        var missingComponent = (BadRequestObjectResult)await _controller.Post(Request("cosmos"));

        Assert.AreEqual(missingBinding.Value, missingComponent.Value);
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [TestMethod]
    public async Task Post_ReservedLifecycleProperty_ReturnsBadRequestBeforeSubmission()
    {
        _projects.GetComponentsForProject(Project).Returns(new[] { CatalogComponent("cosmos") });
        foreach (var reserved in TerraformDestroyOperationConstants.ReservedLifecycleProperties)
        {
            var request = Request("cosmos");
            request.RequestProperties = new List<RequestProperty>
            {
                new() { PropertyName = "RegularProp", PropertyValue = "ok" },
                null!,
                new() { PropertyName = reserved, PropertyValue = "injected" }
            };

            var result = await _controller.Post(request);

            Assert.IsInstanceOfType<BadRequestObjectResult>(result);
            StringAssert.Contains((string)((BadRequestObjectResult)result).Value!, reserved);
        }
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
    }

    [DataTestMethod]
    [DataRow(EphemeralEnvironmentStates.TearingDown)]
    [DataRow(EphemeralEnvironmentStates.TornDown)]
    [DataRow(EphemeralEnvironmentStates.ProvisionFailed)]
    [DataRow(EphemeralEnvironmentStates.TeardownFailed)]
    public async Task Post_EphemeralEnvironmentInTearingDownOrTornDown_ReturnsConflict(string ephemeralState)
    {
        var environments = Substitute.For<IEnvironmentsPersistentSource>();
        environments.GetEnvironment(Environment).Returns(new EnvironmentApiModel
        {
            EnvironmentName = Environment,
            IsEphemeral = true,
            EphemeralState = ephemeralState
        });
        var directoryFactory = Substitute.For<IDirectorySearcherFactory>();
        directoryFactory.GetEntraSearcher().Returns(Substitute.For<IActiveDirectorySearcher>());
        var controller = new RequestController(
            _service, _security, NullLogger<RequestController>.Instance,
            Substitute.For<IDeployableArtefactResolver>(), _requests,
            _projects, Substitute.For<IClaimsPrincipalReader>(), Substitute.For<IDeploymentEventsPublisher>(),
            Substitute.For<IConfigurationSettings>(), environments, directoryFactory,
            Substitute.For<IDeploymentLogService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await controller.Post(Request("cosmos"));

        Assert.IsInstanceOfType<ConflictObjectResult>(result);
        Assert.AreEqual(
            $"Cannot submit deployments to ephemeral environment '{Environment}' while it is in '{ephemeralState}' state.",
            ((ConflictObjectResult)result).Value);
        await _service.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);

        // Also cover RestartPost and ResumePut when ephemeral environment is TearingDown/TornDown vs Ready
        var configSettings = Substitute.For<IConfigurationSettings>();
        configSettings.GetPauseDeploymentEnabled().Returns(true);
        var resumeController = new RequestController(
            _service, _security, NullLogger<RequestController>.Instance,
            Substitute.For<IDeployableArtefactResolver>(), _requests,
            _projects, Substitute.For<IClaimsPrincipalReader>(), Substitute.For<IDeploymentEventsPublisher>(),
            configSettings, environments, directoryFactory,
            Substitute.For<IDeploymentLogService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.RestartPost(501));
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));

        environments.GetEnvironment(Environment).Returns(new EnvironmentApiModel
        {
            EnvironmentId = 42,
            EnvironmentName = Environment,
            IsEphemeral = true,
            EphemeralState = EphemeralEnvironmentStates.Ready
        });
        _projects.GetComponentsForProject(Project).Returns(new[] { CatalogComponent("cosmos") });
        _service.CreateRequestAsync(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new RequestStatusDto { Id = 999, Status = "Pending" });
        var readyReqWithoutProps = Request("cosmos");
        readyReqWithoutProps.RequestProperties = null!;
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Post(readyReqWithoutProps));
        Assert.IsTrue(readyReqWithoutProps.RequestProperties.Any(p =>
            p.PropertyName == TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName &&
            p.PropertyValue == "42"));
        var readyReqWithProps = Request("cosmos");
        readyReqWithProps.RequestProperties = new List<RequestProperty> { new() { PropertyName = "Custom", PropertyValue = "1" } };
        Assert.IsInstanceOfType<OkObjectResult>(await controller.Post(readyReqWithProps));
        Assert.IsTrue(readyReqWithProps.RequestProperties.Any(p =>
            p.PropertyName == TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName &&
            p.PropertyValue == "42"));
        Assert.IsInstanceOfType<ObjectResult>(resumeController.RestartPost(501));
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));

        // Null and non-ephemeral environment allowed through ResumePut
        environments.GetEnvironment(Environment).Returns((EnvironmentApiModel?)null);
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));
        environments.GetEnvironment(Environment).Returns(new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = Environment, IsEphemeral = false });
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));

        var readyEnv = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = Environment, IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Ready };
        var provEnv = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = Environment, IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Provisioning };
        var testEnv = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = Environment, IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.Testing };

        // Destroy request is always blocked for restart/resume
        environments.GetEnvironment(Environment).Returns(readyEnv);
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));

        // Mismatched EphemeralEnvironmentId is blocked; matching is allowed on Ready
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>999</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));

        // Provisioning / Testing allows lifecycle requests with matching EphemeralEnvironmentId and blocks non-lifecycle or un-stamped requests
        environments.GetEnvironment(Environment).Returns(provEnv);
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = null
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));

        environments.GetEnvironment(Environment).Returns(testEnv);
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));

        environments.GetEnvironment(Environment).Returns(provEnv);
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralTargetState</Name><Value>Ready</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));

        // ProvisionFailed / ValidationFailed restores state to Provisioning / Testing when lifecycle request is restarted or resumed, and blocks non-lifecycle requests
        var provFailedEnv = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = Environment, IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.ProvisionFailed };
        var valFailedEnv = new EnvironmentApiModel { EnvironmentId = 42, EnvironmentName = Environment, IsEphemeral = true, EphemeralState = EphemeralEnvironmentStates.ValidationFailed };
        environments.GetEnvironment(Environment).Returns(provFailedEnv);
        Assert.IsInstanceOfType<ObjectResult>(resumeController.RestartPost(501));
        environments.Received(1).TryTransitionEphemeralState(Environment, Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Provisioning, 42);
        environments.GetEnvironment(Environment).Returns(valFailedEnv);
        Assert.IsInstanceOfType<ObjectResult>(resumeController.ResumePut(501));
        environments.Received(1).TryTransitionEphemeralState(Environment, Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Testing, 42);
        // Restarting the original provisioning request after ValidationFailed must restore Provisioning so deferred validation re-queues on completion
        _requests.GetRequestForUser(502, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 502,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Completed.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralTargetState</Name><Value>Testing</Value></PropertyPair><PropertyPair><Name>DeferredValidationComponents</Name><Value>SmokeValidation</Value></PropertyPair><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ObjectResult>(resumeController.RestartPost(502));
        environments.Received(2).TryTransitionEphemeralState(Environment, Arg.Any<IReadOnlyCollection<string>>(), EphemeralEnvironmentStates.Provisioning, 42);
        _requests.GetRequestForUser(501, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 501,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Paused.ToString(),
            RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>EphemeralEnvironmentId</Name><Value>42</Value></PropertyPair></Properties></DeploymentRequestDetail>"
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(resumeController.ResumePut(501));
    }

    [TestMethod]
    public void LifecycleActions_HandleNotFoundIdempotentRestartAndWaitingConfirmationCancel()
    {
        _requests.GetRequestForUser(999, Arg.Any<ClaimsPrincipal>()).Returns((DeploymentRequestApiModel)null!);
        Assert.AreEqual(404, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.RestartPost(999)).StatusCode);
        Assert.AreEqual(404, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.CancelPut(999)).StatusCode);
        Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.PausePut(999)).StatusCode);
        Assert.AreEqual(400, ((Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.ResumePut(999)).StatusCode);

        // Idempotent RestartPost when already Restarting
        _requests.GetRequestForUser(42, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
        {
            Id = 42,
            EnvironmentName = Environment,
            Status = DeploymentRequestStatus.Restarting.ToString()
        });
        var idempotentRestart = (Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.RestartPost(42);
        Assert.AreEqual(200, idempotentRestart.StatusCode);
        _requests.DidNotReceive().ArchiveCurrentAttempt(42);
        _requests.DidNotReceive().UpdateRequestStatus(42, DeploymentRequestStatus.Restarting, Arg.Any<string>());

        // CancelPut transitions WaitingConfirmation and Confirmed directly to Cancelled
        foreach (var status in new[] { DeploymentRequestStatus.WaitingConfirmation, DeploymentRequestStatus.Confirmed })
        {
            _requests.ClearReceivedCalls();
            _requests.GetRequestForUser(43, Arg.Any<ClaimsPrincipal>()).Returns(new DeploymentRequestApiModel
            {
                Id = 43,
                EnvironmentName = Environment,
                Status = status.ToString()
            });
            var cancelWaiting = (Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult)_controller.CancelPut(43);
            Assert.AreEqual(200, cancelWaiting.StatusCode);
            _requests.Received(1).UpdateRequestStatus(43, DeploymentRequestStatus.Cancelled, Arg.Any<string>(), Arg.Any<DateTimeOffset>());
        }
    }

    [TestMethod]
    public void GetComponents_PopulatesArtifactModeForCatalogPowerShellAndBuildComponents()
    {
        var artefactResolver = Substitute.For<IDeployableArtefactResolver>();
        artefactResolver.GetComponents(42).Returns(new List<Dorc.Core.Models.DeployableComponent>
        {
            new() { Id = 1, Name = "ServiceBusCatalog", IsEnabled = true },
            new() { Id = 2, Name = "PowerShellScript", IsEnabled = true },
            new() { Id = 3, Name = "GitTerraform", IsEnabled = true },
            new() { Id = 4, Name = "OrphanNode", IsEnabled = true }
        });
        _projects.GetComponentsForProject(42).Returns(new[]
        {
            new ComponentApiModel
            {
                ComponentId = 1,
                ComponentName = "ServiceBusCatalog",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "service-bus",
                TerraformTemplateVersion = "1.0.0"
            },
            new ComponentApiModel
            {
                ComponentId = 2,
                ComponentName = "PowerShellScript",
                ComponentType = ComponentType.PowerShell
            },
            new ComponentApiModel
            {
                ComponentId = 3,
                ComponentName = "GitTerraform",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Git
            }
        });

        var directoryFactory = Substitute.For<IDirectorySearcherFactory>();
        directoryFactory.GetEntraSearcher().Returns(Substitute.For<IActiveDirectorySearcher>());
        var controller = new RequestController(
            _service, _security, NullLogger<RequestController>.Instance,
            artefactResolver, _requests,
            _projects, Substitute.For<IClaimsPrincipalReader>(), Substitute.For<IDeploymentEventsPublisher>(),
            Substitute.For<IConfigurationSettings>(), Substitute.For<IEnvironmentsPersistentSource>(), directoryFactory,
            Substitute.For<IDeploymentLogService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var ok = controller.GetComponents(42) as OkObjectResult;
        Assert.IsNotNull(ok);
        var dtos = ok.Value as List<DeployComponentDto>;
        Assert.IsNotNull(dtos);
        Assert.AreEqual(4, dtos.Count);
        Assert.AreEqual(DeploymentArtifactMode.ModuleVersion, dtos.Single(c => c.Id == 1).ArtifactMode);
        Assert.AreEqual("service-bus", dtos.Single(c => c.Id == 1).TerraformTemplateName);
        Assert.AreEqual("1.0.0", dtos.Single(c => c.Id == 1).TerraformTemplateVersion);
        Assert.AreEqual(DeploymentArtifactMode.OptionalBuild, dtos.Single(c => c.Id == 2).ArtifactMode);
        Assert.AreEqual(DeploymentArtifactMode.Build, dtos.Single(c => c.Id == 3).ArtifactMode);
        Assert.AreEqual(DeploymentArtifactMode.OptionalBuild, dtos.Single(c => c.Id == 4).ArtifactMode);
    }
}
