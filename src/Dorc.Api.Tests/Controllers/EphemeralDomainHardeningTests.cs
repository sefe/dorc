using System.Security.Claims;
using Dorc.Api.Controllers;
using Dorc.Api.Ephemeral;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.Terraform;
using Dorc.PersistentData;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class EphemeralDomainHardeningTests
    {
        private IEnvironmentsPersistentSource _environments = null!;
        private IEnvironmentTemplatesPersistentSource _templates = null!;
        private IProjectsPersistentSource _projects = null!;
        private IRequestsPersistentSource _requests = null!;
        private ISecurityPrivilegesChecker _security = null!;
        private IRolePrivilegesChecker _roles = null!;
        private IClaimsPrincipalReader _claimsReader = null!;
        private ITemplateCatalog _catalog = null!;
        private IRequestService _requestService = null!;
        private ClaimsPrincipal _user = null!;

        [TestInitialize]
        public void Setup()
        {
            _environments = Substitute.For<IEnvironmentsPersistentSource>();
            _templates = Substitute.For<IEnvironmentTemplatesPersistentSource>();
            _projects = Substitute.For<IProjectsPersistentSource>();
            _requests = Substitute.For<IRequestsPersistentSource>();
            _security = Substitute.For<ISecurityPrivilegesChecker>();
            _roles = Substitute.For<IRolePrivilegesChecker>();
            _claimsReader = Substitute.For<IClaimsPrincipalReader>();
            _catalog = Substitute.For<ITemplateCatalog>();
            _requestService = Substitute.For<IRequestService>();

            _user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "DOMAIN\\tester")
            }));
            _claimsReader.GetUserFullDomainName(Arg.Any<System.Security.Principal.IPrincipal>())
                .Returns("DOMAIN\\tester");
        }

        private EphemeralEnvironmentsController CreateController(IRolePrivilegesChecker? roleChecker = null)
        {
            var authorizer = new EphemeralAccessAuthorizer(
                _security,
                _environments,
                _projects,
                roleChecker);
            var validator = new ParameterValidator();
            var paramResolver = new EphemeralParameterResolver(
                _projects,
                _environments,
                _requests,
                validator);
            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _claimsReader);
            var schemaProvider = new EphemeralCatalogSchemaProvider(
                _projects,
                _environments,
                _templates,
                _catalog,
                authorizer,
                paramResolver);
            var blueprintCodec = new EphemeralBlueprintCodec(
                _templates,
                _projects,
                _environments,
                _requests,
                _catalog,
                _claimsReader,
                authorizer,
                paramResolver);
            var provisioner = new EphemeralEnvironmentProvisioner(
                Substitute.For<ILogger<EphemeralEnvironmentProvisioner>>(),
                _environments,
                _templates,
                _projects,
                _requests,
                _catalog,
                _claimsReader,
                authorizer,
                paramResolver,
                submitter);
            var teardownCoordinator = new EphemeralTeardownCoordinator(
                Substitute.For<ILogger<EphemeralTeardownCoordinator>>(),
                _environments,
                _templates,
                _requests,
                new EphemeralTeardownPlanner(_projects, _environments, _requests),
                authorizer,
                submitter,
                _claimsReader);
            var ttlCoordinator = new EphemeralTtlCoordinator(
                _environments,
                _templates,
                authorizer);

            return new EphemeralEnvironmentsController(
                _environments,
                blueprintCodec,
                schemaProvider,
                provisioner,
                teardownCoordinator,
                ttlCoordinator)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = _user }
                }
            };
        }

        [TestMethod]
        public void Authorizer_WhenRoleCheckerIsNull_DoesNotThrowAndDeniesUnauthorizedRead()
        {
            var authorizer = new EphemeralAccessAuthorizer(_security, _environments, _projects, rolePrivilegesChecker: null);
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };

            Assert.IsFalse(authorizer.IsAdmin(_user));
            Assert.IsFalse(authorizer.CanAccessProject(_user, project));

            // User with read access to at least one project environment is authorized to read project blueprints
            _projects.GetProjectEnvironments("Traveler", _user, true)
                .Returns(new TemplateApiModel<EnvironmentApiModel>
                {
                    Items = new[] { new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "Traveler-Dev" } }
                });
            Assert.IsTrue(authorizer.CanAccessProject(_user, project));
        }

        [TestMethod]
        public async Task ReadEndpoints_DenyUnauthorizedNonAdmin_AndAllowProjectReaderOrAdmin()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var template = new EnvironmentTemplateApiModel { Id = 42, ProjectId = 10, Name = "Core" };
            _projects.GetProject(10).Returns(project);
            _templates.GetTemplateById(42).Returns(template);
            _templates.GetTemplatesForProject(10).Returns(new[] { template });
            _projects.GetComponentsForProject(10).Returns(Array.Empty<ComponentApiModel>());

            var controller = CreateController(_roles);

            // Unauthorized non-admin receives 403 on all read/export/preview endpoints
            Assert.IsInstanceOfType<ForbidResult>(controller.GetTemplates(10));
            Assert.IsInstanceOfType<ForbidResult>(controller.GetTemplate(42));
            Assert.IsInstanceOfType<ForbidResult>(controller.ExportTemplate(42));
            Assert.IsInstanceOfType<ForbidResult>(await controller.GetTemplateSchemaContext(10, null, CancellationToken.None));
            Assert.IsInstanceOfType<ForbidResult>(await controller.PreviewTierParameters(
                new EphemeralEnvironmentTierPreviewRequestApiModel { ProjectId = 10 },
                CancellationToken.None));

            // Admin receives 200 OK on all read/export/preview endpoints
            _roles.IsAdmin(_user).Returns(true);
            Assert.IsInstanceOfType<OkObjectResult>(controller.GetTemplates(10));
            Assert.IsInstanceOfType<OkObjectResult>(controller.GetTemplate(42));
            Assert.IsInstanceOfType<OkObjectResult>(controller.ExportTemplate(42));
            Assert.IsInstanceOfType<OkObjectResult>(await controller.GetTemplateSchemaContext(10, null, CancellationToken.None));
            Assert.IsInstanceOfType<OkObjectResult>(await controller.PreviewTierParameters(
                new EphemeralEnvironmentTierPreviewRequestApiModel { ProjectId = 10 },
                CancellationToken.None));
        }

        private static TerraformTemplateManifest CreateServiceBusManifest() => new(
            Name: "azure-service-bus",
            Version: "1.0.0",
            Source: new TerraformTemplateSource("git", "https://example.test/sb.git", "v1.0.0"),
            Parameters: new[]
            {
                new TerraformTemplateParameter("service_name", TerraformParameterType.String, true, null, "Service name", null, null, null, null, false, false),
                new TerraformTemplateParameter("create_service", TerraformParameterType.Bool, false, "false", "Create service", null, null, null, null, false, false)
            },
            Outputs: Array.Empty<TerraformTemplateOutput>(),
            Description: "Service Bus",
            Tags: Array.Empty<string>(),
            Category: "messaging",
            RequiredProviders: new Dictionary<string, string>(),
            RequiredTerraformVersion: ">= 1.5.0",
            Owner: "platform",
            Deprecated: false,
            DeprecationReason: null);

        [TestMethod]
        [DataRow("traveler-unstable-dev")]
        [DataRow("traveler-non-prod")]
        public async Task Provision_SharedMultiTenantHostWithCreateService_ReturnsBadRequest(string sharedHost)
        {
            var project = new ProjectApiModel
            {
                ProjectId = 10,
                ProjectName = "Traveler",
                BusinessVertical = "trading",
                ApplicationCode = "trv"
            };
            var component = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "ServiceBus",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-service-bus",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var manifest = CreateServiceBusManifest();

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { component });
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(manifest));

            var controller = CreateController(_roles);
            var result = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-shared-host",
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["service_name"] = sharedHost,
                        ["create_service"] = "true"
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;

            Assert.IsNotNull(result);
            StringAssert.Contains(result.Value?.ToString() ?? string.Empty, sharedHost);
            _environments.DidNotReceiveWithAnyArgs().CreateEnvironment(default!, default!);
        }

        [TestMethod]
        public async Task CreateTemplate_SharedMultiTenantHostWithCreateService_ReturnsBadRequest()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var component = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "ServiceBus",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-service-bus",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var manifest = CreateServiceBusManifest();

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { component });
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(manifest));

            var controller = CreateController(_roles);
            var result = await controller.CreateTemplate(
                new EnvironmentTemplateApiModel
                {
                    ProjectId = 10,
                    Name = "Unsafe Blueprint",
                    ProvisionComponentIds = new List<int> { 101 },
                    TierParameterOverridesJson = "{\"ephemeral\":{\"service_name\":\"traveler-unstable-dev\",\"create_service\":\"true\"}}"
                },
                CancellationToken.None) as BadRequestObjectResult;

            Assert.IsNotNull(result);
            StringAssert.Contains(result.Value?.ToString() ?? string.Empty, "traveler-unstable-dev");
            _templates.DidNotReceiveWithAnyArgs().CreateTemplate(default!, default!);
        }

        [TestMethod]
        public async Task Teardown_WhenApplyIsAlreadyCancelling_DefersDestroyAndKeepsTearingDownState()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 55,
                EnvironmentName = "eph-cancelling",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Provisioning,
                TemplateId = 9
            };
            string? previousState;
            _environments.GetEnvironment("eph-cancelling").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(
                    Arg.Is(55),
                    Arg.Is(false),
                    Arg.Any<DateTime>(),
                    out previousState,
                    Arg.Any<bool>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-cancelling").Returns(true);

            var applyDetails = "<DeploymentRequestDetail><Components><string>Postgres</string></Components><Properties /></DeploymentRequestDetail>";
            _requests.GetRequestsWithStatus(
                DeploymentRequestStatus.Pending,
                DeploymentRequestStatus.Running,
                DeploymentRequestStatus.Requesting,
                DeploymentRequestStatus.WaitingConfirmation,
                false).Returns(Array.Empty<DeploymentRequestApiModel>());
            _requests.GetRequestsWithStatus(
                DeploymentRequestStatus.Confirmed,
                DeploymentRequestStatus.Paused,
                false).Returns(Array.Empty<DeploymentRequestApiModel>());
            _requests.GetRequestsWithStatus(
                DeploymentRequestStatus.Cancelling,
                false).Returns(new[]
            {
                new DeploymentRequestApiModel { Id = 777, EnvironmentName = "eph-cancelling", Status = "Cancelling", RequestDetails = applyDetails }
            });

            var controller = CreateController(_roles);
            var ok = (await controller.Teardown(
                "eph-cancelling",
                new EphemeralEnvironmentTeardownRequestApiModel { RetainMetadataAfterTeardown = true })) as OkObjectResult;

            Assert.IsNotNull(ok);
            var response = (EphemeralEnvironmentTeardownResponseApiModel)ok.Value!;
            Assert.AreEqual(EphemeralEnvironmentStates.TearingDown, response.EphemeralState);
            Assert.IsNull(response.DestroyRequestId);
            Assert.HasCount(0, response.DestroyRequestIds);
            await _requestService.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
            _environments.Received(1).UpdateEphemeralState(55, EphemeralEnvironmentStates.TearingDown, DateTime.UnixEpoch);
            _environments.DidNotReceive().UpdateEphemeralState("eph-cancelling", EphemeralEnvironmentStates.TeardownFailed);
        }

        [TestMethod]
        public void ApiRegistry_RegistersAllEphemeralCollaboratorsAndSharedPlanner()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("ApiRegistry is Windows-only.");
                return;
            }

            var registry = new ApiRegistry();
            var serviceTypes = registry.Select(d => d.ServiceType).ToHashSet();

            Assert.Contains(typeof(IEphemeralTeardownPlanner), serviceTypes);
            Assert.Contains(typeof(IParameterValidator), serviceTypes);
            Assert.Contains(typeof(IEphemeralAccessAuthorizer), serviceTypes);
            Assert.Contains(typeof(IEphemeralParameterResolver), serviceTypes);
            Assert.Contains(typeof(IEphemeralRequestSubmitter), serviceTypes);
            Assert.Contains(typeof(IEphemeralCatalogSchemaProvider), serviceTypes);
            Assert.Contains(typeof(IEphemeralBlueprintCodec), serviceTypes);
            Assert.Contains(typeof(IEphemeralEnvironmentProvisioner), serviceTypes);
            Assert.Contains(typeof(IEphemeralTeardownCoordinator), serviceTypes);
            Assert.Contains(typeof(IEphemeralTtlCoordinator), serviceTypes);
        }
    }
}
