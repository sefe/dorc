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

        private EphemeralEnvironmentsController CreateController(
            IRolePrivilegesChecker? roleChecker = null,
            ISecurityObjectFilter? securityObjectFilter = null,
            IPropertyValuesPersistentSource? propertyValuesPersistentSource = null)
        {
            var authorizer = new EphemeralAccessAuthorizer(
                _security,
                _environments,
                _projects,
                roleChecker,
                securityObjectFilter,
                _claimsReader);
            var validator = new ParameterValidator();
            var paramResolver = new EphemeralParameterResolver(
                _projects,
                _environments,
                _requests,
                validator,
                propertyValuesPersistentSource);
            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _projects,
                _claimsReader,
                new DeploymentRequestDetailSerializer());
            var planBuilder = new EphemeralProvisionPlanBuilder(
                _environments,
                _templates,
                _projects,
                _catalog,
                authorizer,
                paramResolver);
            var blueprintStore = new EphemeralBlueprintStore(
                _templates,
                _projects,
                _catalog,
                authorizer,
                paramResolver);
            var blueprintPortability = new EphemeralBlueprintPortability(
                Substitute.For<ILogger<EphemeralBlueprintPortability>>(),
                _templates,
                _projects,
                _environments,
                authorizer,
                blueprintStore,
                paramResolver);
            var blueprintCapture = new EphemeralBlueprintCapture(
                Substitute.For<ILogger<EphemeralBlueprintCapture>>(),
                _projects,
                _environments,
                _requests,
                _catalog,
                authorizer,
                blueprintStore);
            var schemaProvider = new EphemeralCatalogSchemaProvider(
                _projects,
                _templates,
                _catalog,
                authorizer,
                paramResolver,
                planBuilder,
                blueprintCapture);
            var provisioner = new EphemeralEnvironmentProvisioner(
                Substitute.For<ILogger<EphemeralEnvironmentProvisioner>>(),
                _environments,
                _projects,
                _requests,
                authorizer,
                planBuilder,
                submitter);
            var teardownPlanner = new EphemeralTeardownPlanner(_projects, _environments, _requests);
            var requestActivityReader = new EphemeralRequestActivityReader(_requests);
            var teardownCoordinator = new EphemeralTeardownCoordinator(
                Substitute.For<ILogger<EphemeralTeardownCoordinator>>(),
                _environments,
                _templates,
                teardownPlanner,
                requestActivityReader,
                authorizer,
                submitter);
            var ttlCoordinator = new EphemeralTtlCoordinator(
                _environments,
                _templates,
                authorizer);

            return new EphemeralEnvironmentsController(
                blueprintStore,
                blueprintPortability,
                blueprintCapture,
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
            var authorizer = new EphemeralAccessAuthorizer(
                _security,
                _environments,
                _projects,
                rolePrivilegesChecker: null,
                securityObjectFilter: null,
                claimsPrincipalReader: _claimsReader);
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };

            Assert.IsFalse(authorizer.IsAdmin(_user));
            Assert.IsFalse(authorizer.CanAccessProject(_user, project));

            // Mapped environments with includeRead: true (AccessLevel.None) must NEVER grant access
            _projects.GetProjectEnvironments("Traveler", _user, true)
                .Returns(new TemplateApiModel<EnvironmentApiModel>
                {
                    Items = new[] { new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "Traveler-Dev" } }
                });
            Assert.IsFalse(authorizer.CanAccessProject(_user, project));

            // Explicit non-denied write/owner access (includeRead: false) authorizes project read
            _projects.GetProjectEnvironments("Traveler", _user, false)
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
                    Arg.Any<bool>(),
                    Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-cancelling").Returns(true);

            var applyDetails = "<DeploymentRequestDetail><Components><string>Postgres</string></Components><Properties /></DeploymentRequestDetail>";
            _requests.GetRequestsForEnvironmentWithStatuses(
                "eph-cancelling",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true).Returns(new[]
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
            _environments.Received(1).TryClaimEphemeralEnvironmentForTeardown(
                55,
                Arg.Is(false),
                Arg.Any<DateTime>(),
                out _,
                Arg.Any<bool>(),
                Arg.Is<DateTime?>(EphemeralTeardownSentinels.RetainMetadataExpiryUtc));
            _environments.DidNotReceive().UpdateEphemeralState(55, EphemeralEnvironmentStates.TearingDown, Arg.Any<DateTime?>());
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
            Assert.Contains(typeof(IEphemeralRequestActivityReader), serviceTypes);
            var activityReaderDescriptor = registry.Single(d => d.ServiceType == typeof(IEphemeralRequestActivityReader));
            var activityReaderInstance = activityReaderDescriptor.ImplementationInstance as Lamar.IoC.Instances.Instance;
            Assert.IsNotNull(activityReaderInstance);
            Assert.AreEqual(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped, activityReaderInstance.Lifetime);
            Assert.Contains(typeof(IParameterValidator), serviceTypes);
            Assert.Contains(typeof(IDeploymentRequestDetailSerializer), serviceTypes);
            Assert.Contains(typeof(IEphemeralAccessAuthorizer), serviceTypes);
            Assert.Contains(typeof(IEphemeralParameterResolver), serviceTypes);
            Assert.Contains(typeof(IEphemeralRequestSubmitter), serviceTypes);
            Assert.Contains(typeof(IEphemeralProvisionPlanBuilder), serviceTypes);
            Assert.Contains(typeof(IEphemeralBlueprintStore), serviceTypes);
            Assert.Contains(typeof(IEphemeralBlueprintPortability), serviceTypes);
            Assert.Contains(typeof(IEphemeralBlueprintCapture), serviceTypes);
            Assert.Contains(typeof(IEphemeralCatalogSchemaProvider), serviceTypes);
            Assert.Contains(typeof(IEphemeralEnvironmentProvisioner), serviceTypes);
            Assert.Contains(typeof(IEphemeralTeardownCoordinator), serviceTypes);
            Assert.Contains(typeof(IEphemeralTtlCoordinator), serviceTypes);
        }

        [TestMethod]
        public async Task ReadEndpoints_NonAdminWithNoAcl_Returns403EvenWhenProjectHasMappedEnvironments()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var template = new EnvironmentTemplateApiModel { Id = 42, ProjectId = 10, Name = "Core" };
            var mappedEnv = new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "Traveler-Dev" };

            _projects.GetProject(10).Returns(project);
            _templates.GetTemplateById(42).Returns(template);
            _templates.GetTemplatesForProject(10).Returns(new[] { template });
            _projects.GetComponentsForProject(10).Returns(Array.Empty<ComponentApiModel>());
            // Simulate fail-open includeRead: true returning all environments unconditionally
            _projects.GetProjectEnvironments("Traveler", _user, true)
                .Returns(new TemplateApiModel<EnvironmentApiModel> { Items = new[] { mappedEnv } });
            _projects.GetProjectEnvironments("Traveler", _user, false)
                .Returns(new TemplateApiModel<EnvironmentApiModel> { Items = Array.Empty<EnvironmentApiModel>() });
            _projects.GetProjectEnvironments(10, _user).Returns(new[] { mappedEnv });
            _projects.GetSecurityObject("Traveler").Returns(new Project { Name = "Traveler" });
            _security.CanReadSecrets(_user, "Traveler-Dev").Returns(false);

            var securityFilter = Substitute.For<ISecurityObjectFilter>();
            securityFilter.HasPrivilege(Arg.Any<SecurityObject>(), _user, Arg.Any<AccessLevel>()).Returns(false);

            var controller = CreateController(_roles, securityFilter);

            Assert.IsInstanceOfType<ForbidResult>(controller.GetTemplates(10));
            Assert.IsInstanceOfType<ForbidResult>(controller.GetTemplate(42));
            Assert.IsInstanceOfType<ForbidResult>(controller.ExportTemplate(42));
            Assert.IsInstanceOfType<ForbidResult>(await controller.GetTemplateSchemaContext(10, null, CancellationToken.None));
            Assert.IsInstanceOfType<ForbidResult>(await controller.PreviewTierParameters(
                new EphemeralEnvironmentTierPreviewRequestApiModel { ProjectId = 10 },
                CancellationToken.None));

            // Granting explicit ReadSecrets on a mapped environment authorizes project read
            _security.CanReadSecrets(_user, "Traveler-Dev").Returns(true);
            Assert.IsInstanceOfType<OkObjectResult>(controller.GetTemplates(10));

            // Granting explicit project-level ACL via ISecurityObjectFilter also authorizes project read
            _security.CanReadSecrets(_user, "Traveler-Dev").Returns(false);
            securityFilter.HasPrivilege(
                Arg.Is<SecurityObject>(o => o.Name == "Traveler"),
                _user,
                AccessLevel.ReadSecrets | AccessLevel.Write | AccessLevel.Owner).Returns(true);
            Assert.IsInstanceOfType<OkObjectResult>(controller.GetTemplates(10));
        }

        [TestMethod]
        public async Task Teardown_MultiBatch_SetsCorrelationIdAndBackfillsAllSiblingIdsIncludingBatchZero()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 60,
                EnvironmentName = "eph-multi",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready,
                TemplateId = null
            };
            string? previousState;
            _environments.GetEnvironment("eph-multi").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(60, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-multi").Returns(true);
            _environments.GetMappedProjects("eph-multi").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" },
                new ProjectApiModel { ProjectId = 20, ProjectName = "Beta" }
            });
            _projects.GetComponentsForProject(10).Returns(new[]
            {
                new ComponentApiModel
                {
                    ComponentId = 101,
                    ComponentName = "AlphaDb",
                    ComponentType = ComponentType.Terraform,
                    TerraformSourceType = TerraformSourceType.Catalog,
                    IsEnabled = true
                }
            });
            _projects.GetComponentsForProject(20).Returns(new[]
            {
                new ComponentApiModel
                {
                    ComponentId = 201,
                    ComponentName = "BetaCache",
                    ComponentType = ComponentType.Terraform,
                    TerraformSourceType = TerraformSourceType.Catalog,
                    IsEnabled = true
                }
            });
            _requests.GetProvisionedComponentIdsForEnvironment(60).Returns(new[] { 101, 201 });
            _requests.GetProvisionedProjectsForComponent(60, 101).Returns(new[] { "Alpha" });
            _requests.GetProvisionedProjectsForComponent(60, 201).Returns(new[] { "Beta" });

            var submittedDtos = new List<RequestDto>();
            var nextId = 5001;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => submittedDtos.Add(dto)),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(_ => new RequestStatusDto { Id = nextId++, Status = "Pending" });

            var serializer = new DeploymentRequestDetailSerializer();
            _requests.GetRequest(5001).Returns(_ => new DeploymentRequestApiModel
            {
                Id = 5001,
                EnvironmentName = "eph-multi",
                RequestDetails = serializer.Serialize(new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-multi",
                    Components = submittedDtos[0].Components.ToList(),
                    Properties = submittedDtos[0].RequestProperties
                        .Select(p => new PropertyPair(p.PropertyName, p.PropertyValue))
                        .ToList()
                })
            });
            _requests.GetRequest(5002).Returns(_ => new DeploymentRequestApiModel
            {
                Id = 5002,
                EnvironmentName = "eph-multi",
                RequestDetails = serializer.Serialize(new DeploymentRequestDetail
                {
                    EnvironmentName = "eph-multi",
                    Components = submittedDtos[1].Components.ToList(),
                    Properties = submittedDtos[1].RequestProperties
                        .Select(p => new PropertyPair(p.PropertyName, p.PropertyValue))
                        .ToList()
                })
            });

            var backfilledXml = new Dictionary<int, string>();
            _requests.When(r => r.UpdateRequestDetails(Arg.Any<int>(), Arg.Any<string>()))
                .Do(ci => backfilledXml[ci.ArgAt<int>(0)] = ci.ArgAt<string>(1));

            var controller = CreateController(_roles);
            var ok = await controller.Teardown("eph-multi") as OkObjectResult;

            Assert.IsNotNull(ok);
            var response = (EphemeralEnvironmentTeardownResponseApiModel)ok.Value!;
            CollectionAssert.AreEqual(new[] { 5001, 5002 }, response.DestroyRequestIds);
            Assert.HasCount(2, submittedDtos);

            var corr0 = submittedDtos[0].RequestProperties
                .SingleOrDefault(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName)?.PropertyValue;
            var corr1 = submittedDtos[1].RequestProperties
                .SingleOrDefault(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName)?.PropertyValue;
            Assert.IsFalse(string.IsNullOrWhiteSpace(corr0));
            Assert.AreEqual(corr0, corr1);

            // Both batch[0] (5001) and batch[1] (5002) must be backfilled with their sibling destroy request IDs
            Assert.IsTrue(backfilledXml.ContainsKey(5001));
            Assert.IsTrue(backfilledXml.ContainsKey(5002));
            var detail0 = serializer.Deserialize(backfilledXml[5001]);
            var detail1 = serializer.Deserialize(backfilledXml[5002]);
            Assert.AreEqual(
                "5002",
                detail0.Properties.Single(p => p.Name == TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName).Value);
            Assert.AreEqual(
                "5001",
                detail1.Properties.Single(p => p.Name == TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName).Value);
        }

        [TestMethod]
        [DataRow(false, false, true)]
        [DataRow(false, true, true)]
        [DataRow(true, false, false)]
        [DataRow(true, true, true)]
        public async Task Teardown_ShouldDeleteMetadataFlagPrecedence_IsConsistentAcrossPaths(
            bool retainMetadata,
            bool forceDeleteOnNoComponents,
            bool expectedDelete)
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 61,
                EnvironmentName = "eph-flags",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-flags").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(61, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-flags").Returns(true);
            _environments.GetMappedProjects("eph-flags").Returns(Array.Empty<ProjectApiModel>());
            _environments.DeleteEnvironmentInternal(61).Returns(true);

            var controller = CreateController(_roles);
            var ok = await controller.Teardown(
                "eph-flags",
                new EphemeralEnvironmentTeardownRequestApiModel
                {
                    RetainMetadataAfterTeardown = retainMetadata,
                    ForceDeleteMetadataOnNoComponents = forceDeleteOnNoComponents
                }) as OkObjectResult;

            Assert.IsNotNull(ok);
            var response = (EphemeralEnvironmentTeardownResponseApiModel)ok.Value!;
            Assert.AreEqual(expectedDelete, response.EnvironmentDeleted);
            Assert.AreEqual(EphemeralEnvironmentStates.TornDown, response.EphemeralState);
        }

        [TestMethod]
        public async Task Teardown_NoComponents_WhenDeleteEnvironmentFails_MarksTeardownFailed()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 62,
                EnvironmentName = "eph-del-fail",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-del-fail").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(62, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-del-fail").Returns(true);
            _environments.GetMappedProjects("eph-del-fail").Returns(Array.Empty<ProjectApiModel>());
            _environments.DeleteEnvironmentInternal(62).Returns(false);

            var controller = CreateController(_roles);
            var ok = await controller.Teardown("eph-del-fail") as OkObjectResult;

            Assert.IsNotNull(ok);
            var response = (EphemeralEnvironmentTeardownResponseApiModel)ok.Value!;
            Assert.IsFalse(response.EnvironmentDeleted);
            Assert.AreEqual(EphemeralEnvironmentStates.TeardownFailed, response.EphemeralState);
            _environments.Received(1).UpdateEphemeralState(62, EphemeralEnvironmentStates.TeardownFailed);
            _environments.DidNotReceive().UpdateEphemeralState("eph-del-fail", EphemeralEnvironmentStates.TeardownFailed);
            _environments.DidNotReceive().UpdateEphemeralState(62, EphemeralEnvironmentStates.TornDown);
        }

        [TestMethod]
        public async Task Provision_InheritedBaseEnvironmentSharedHostWithCreateService_ReturnsBadRequest()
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
            var baseEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Traveler-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
            };

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { component });
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _environments.GetEnvironment(20, _user).Returns(baseEnv);
            _security.CanModifyEnvironment(_user, "Traveler-Dev").Returns(true);
            _security.IsEnvironmentOwnerOrAdmin(_user, "Traveler-Dev").Returns(true);
            _requests.GetCatalogEnvironmentInputs(101, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 101,
                EnvironmentId = 20,
                InputsJson = "{\"service_name\":\"aiven-pg-eph-team-cluster\"}"
            });
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(CreateServiceBusManifest()));

            var controller = CreateController(_roles);
            var result = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-inherited-host",
                    BaseEnvironmentId = 20,
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["create_service"] = "true"
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;

            Assert.IsNotNull(result);
            StringAssert.Contains(result.Value?.ToString() ?? string.Empty, "aiven-pg-eph-team-cluster");
            _environments.DidNotReceiveWithAnyArgs().CreateEnvironment(default!, default!);
        }

        [TestMethod]
        public async Task BlueprintPortabilityAndCapture_MalformedJson_ReturnsBadRequestInsteadOfSwallowing()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var brokenTemplate = new EnvironmentTemplateApiModel
            {
                Id = 77,
                ProjectId = 10,
                Name = "Corrupt",
                TierParameterOverridesJson = "{not-valid-json"
            };
            var sourceEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Traveler-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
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

            _projects.GetProject(10).Returns(project);
            _templates.GetTemplateById(77).Returns(brokenTemplate);
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _environments.GetEnvironment(20, _user).Returns(sourceEnv);
            _security.CanModifyEnvironment(_user, "Traveler-Dev").Returns(true);
            _security.IsEnvironmentOwnerOrAdmin(_user, "Traveler-Dev").Returns(true);
            _projects.GetComponentsForProject(10).Returns(new[] { component });
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(CreateServiceBusManifest()));
            _requests.GetCatalogEnvironmentInputs(101, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 101,
                EnvironmentId = 20,
                InputsJson = "{corrupt-inputs"
            });

            var controller = CreateController(_roles);

            var exportBad = controller.ExportTemplate(77) as BadRequestObjectResult;
            Assert.IsNotNull(exportBad);
            StringAssert.Contains(exportBad.Value?.ToString() ?? string.Empty, "malformed");

            var captureBad = await controller.CaptureTemplateFromEnvironment(
                new EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel
                {
                    ProjectId = 10,
                    BaseEnvironmentId = 20,
                    Name = "Captured",
                    IncludeBaseEnvironmentSavedInputsAsOverrides = true
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(captureBad);
            StringAssert.Contains(captureBad.Value?.ToString() ?? string.Empty, "malformed");
        }

        [TestMethod]
        public async Task RequestSubmitter_DoesNotMutateCallerRequestPropertiesAndAvoidsDuplicateEnvId()
        {
            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _projects,
                _claimsReader,
                new DeploymentRequestDetailSerializer());
            RequestDto? captured = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => captured = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 9001, Status = "Pending" });

            var callerProps = new List<RequestProperty>
            {
                new() { PropertyName = "Custom", PropertyValue = "Value" }
            };
            var requestId = await submitter.SubmitAsync(
                new EphemeralComponentSubmission(
                    Project: new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" },
                    EnvironmentName: "eph-immutable",
                    Components: new[] { new ComponentApiModel { ComponentId = 1, ComponentName = "CompA" } },
                    RequestProperties: callerProps,
                    EnvironmentId: 88,
                    BuildNum: "manual",
                    BuildUrl: "manual",
                    BuildText: "manual"),
                _user,
                CancellationToken.None);

            Assert.AreEqual(9001, requestId);
            Assert.HasCount(1, callerProps);
            Assert.IsNotNull(captured);
            Assert.HasCount(2, captured.RequestProperties);
            Assert.AreEqual(
                "88",
                captured.RequestProperties.Single(p => p.PropertyName == TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName).PropertyValue);
        }

        [TestMethod]
        public async Task Teardown_RetainMetadataWithForceDeleteOnNoComponents_RetainsMetadataWhenBatchesExist_DeletesWhenEmpty()
        {
            // Non-empty destroy plan: ForceDeleteMetadataOnNoComponents MUST NOT override RetainMetadataAfterTeardown
            var nonEmptyEnv = new EnvironmentApiModel
            {
                EnvironmentId = 71,
                EnvironmentName = "eph-retain-nonempty",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-retain-nonempty").Returns(nonEmptyEnv);
            _environments.TryClaimEphemeralEnvironmentForTeardown(71, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-retain-nonempty").Returns(true);
            _environments.GetMappedProjects("eph-retain-nonempty").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" }
            });
            _projects.GetComponentsForProject(10).Returns(new[]
            {
                new ComponentApiModel
                {
                    ComponentId = 101,
                    ComponentName = "AlphaDb",
                    ComponentType = ComponentType.Terraform,
                    TerraformSourceType = TerraformSourceType.Catalog,
                    IsEnabled = true
                }
            });
            _requests.GetProvisionedComponentIdsForEnvironment(71).Returns(new[] { 101 });
            _requests.GetProvisionedProjectsForComponent(71, 101).Returns(new[] { "Alpha" });

            RequestDto? capturedDestroy = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => capturedDestroy = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 7101, Status = "Pending" });

            var controller = CreateController(_roles);
            var nonEmptyOk = await controller.Teardown(
                "eph-retain-nonempty",
                new EphemeralEnvironmentTeardownRequestApiModel
                {
                    RetainMetadataAfterTeardown = true,
                    ForceDeleteMetadataOnNoComponents = true
                }) as OkObjectResult;

            Assert.IsNotNull(nonEmptyOk);
            Assert.IsNotNull(capturedDestroy);
            var deleteProp = capturedDestroy.RequestProperties
                .Single(p => p.PropertyName == TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName);
            Assert.AreEqual("false", deleteProp.PropertyValue);

            // Empty destroy plan: ForceDeleteMetadataOnNoComponents deletes metadata even when RetainMetadataAfterTeardown=true
            var emptyEnv = new EnvironmentApiModel
            {
                EnvironmentId = 72,
                EnvironmentName = "eph-retain-empty",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            _environments.GetEnvironment("eph-retain-empty").Returns(emptyEnv);
            _environments.TryClaimEphemeralEnvironmentForTeardown(72, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-retain-empty").Returns(true);
            _environments.GetMappedProjects("eph-retain-empty").Returns(Array.Empty<ProjectApiModel>());
            _environments.DeleteEnvironmentInternal(72).Returns(true);

            var emptyOk = await controller.Teardown(
                "eph-retain-empty",
                new EphemeralEnvironmentTeardownRequestApiModel
                {
                    RetainMetadataAfterTeardown = true,
                    ForceDeleteMetadataOnNoComponents = true
                }) as OkObjectResult;

            Assert.IsNotNull(emptyOk);
            var emptyResponse = (EphemeralEnvironmentTeardownResponseApiModel)emptyOk.Value!;
            Assert.IsTrue(emptyResponse.EnvironmentDeleted);
            Assert.AreEqual(EphemeralEnvironmentStates.TornDown, emptyResponse.EphemeralState);
        }

        [TestMethod]
        public async Task Teardown_MultiBatchPartialFailure_KeepsTearingDownState_AndTeardownFailedWithActiveDestroyReturnsConflict()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 73,
                EnvironmentName = "eph-partial-fail",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-partial-fail").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(73, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-partial-fail").Returns(true);
            _environments.GetMappedProjects("eph-partial-fail").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" },
                new ProjectApiModel { ProjectId = 20, ProjectName = "Beta" }
            });
            _projects.GetComponentsForProject(10).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 101, ComponentName = "AlphaDb", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true }
            });
            _projects.GetComponentsForProject(20).Returns(new[]
            {
                new ComponentApiModel { ComponentId = 201, ComponentName = "BetaCache", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true }
            });
            _requests.GetProvisionedComponentIdsForEnvironment(73).Returns(new[] { 101, 201 });
            _requests.GetProvisionedProjectsForComponent(73, 101).Returns(new[] { "Alpha" });
            _requests.GetProvisionedProjectsForComponent(73, 201).Returns(new[] { "Beta" });

            var callCount = 0;
            _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), _user, Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    callCount++;
                    if (callCount == 1)
                    {
                        return new RequestStatusDto { Id = 7301, Status = "Pending" };
                    }

                    throw new InvalidOperationException("Simulated second-batch failure");
                });

            var controller = CreateController(_roles);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => controller.Teardown("eph-partial-fail"));

            // Must NOT mark TeardownFailed while batch 1 (7301) is already in flight
            _environments.DidNotReceive().UpdateEphemeralState(73, EphemeralEnvironmentStates.TeardownFailed);

            // Re-claiming from TeardownFailed while an active destroy request exists must be rejected with 409 Conflict
            var failedEnv = new EnvironmentApiModel
            {
                EnvironmentId = 74,
                EnvironmentName = "eph-failed-active",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.TeardownFailed
            };
            _environments.GetEnvironment("eph-failed-active").Returns(failedEnv);
            _security.CanModifyEnvironment(_user, "eph-failed-active").Returns(true);
            var serializer = new DeploymentRequestDetailSerializer();
            _requests.GetRequestsForEnvironmentWithStatuses(
                "eph-failed-active",
                Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                true).Returns(new[]
            {
                new DeploymentRequestApiModel
                {
                    Id = 7401,
                    EnvironmentName = "eph-failed-active",
                    Status = DeploymentRequestStatus.Running.ToString(),
                    RequestDetails = serializer.Serialize(new DeploymentRequestDetail
                    {
                        EnvironmentName = "eph-failed-active",
                        Properties = new List<PropertyPair>
                        {
                            new(TerraformDestroyOperationConstants.PropertyName, TerraformDestroyOperationConstants.DestroyValue)
                        }
                    })
                }
            });

            var conflict = await controller.Teardown("eph-failed-active") as ConflictObjectResult;
            Assert.IsNotNull(conflict);
        }

        [TestMethod]
        public async Task Provision_EnvironmentWideInheritedSharedHosts_BlocksCrossComponentAndMaskedHost_AndPropagatesProperty()
        {
            var project = new ProjectApiModel
            {
                ProjectId = 10,
                ProjectName = "Traveler",
                BusinessVertical = "trading",
                ApplicationCode = "trv"
            };
            var compA = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "SharedClusterComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-service-bus",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var compB = new ComponentApiModel
            {
                ComponentId = 102,
                ComponentName = "ConsumerComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-service-bus",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var baseEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Traveler-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
            };

            var propertyValues = Substitute.For<IPropertyValuesPersistentSource>();
            propertyValues.GetGlobalProperties(null).Returns(Array.Empty<PropertyValueDto>());
            propertyValues.GetEnvironmentProperties("Traveler-Dev", null).Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "cluster_name", Secure = false },
                    Value = "raw-base-shared-cluster"
                }
            });

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { compA, compB });
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _environments.GetEnvironment(20, _user).Returns(baseEnv);
            _security.CanModifyEnvironment(_user, "Traveler-Dev").Returns(true);
            _security.IsEnvironmentOwnerOrAdmin(_user, "Traveler-Dev").Returns(true);
            _requests.GetCatalogEnvironmentInputs(101, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 101,
                EnvironmentId = 20,
                InputsJson = "{\"service_name\":\"comp-a-shared-host\"}"
            });
            // CompB masks cluster_name with a different saved input, yet raw-base-shared-cluster must STILL be protected
            _requests.GetCatalogEnvironmentInputs(102, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 102,
                EnvironmentId = 20,
                InputsJson = "{\"cluster_name\":\"comp-b-other\"}"
            });
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(CreateServiceBusManifest()));

            var controller = CreateController(_roles, propertyValuesPersistentSource: propertyValues);

            // Cross-component: Component B trying to create_service=true targeting Component A's shared host must be rejected
            var crossCompBad = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-cross-host",
                    BaseEnvironmentId = 20,
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["ConsumerComp:create_service"] = "true",
                        ["ConsumerComp:service_name"] = "comp-a-shared-host"
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(crossCompBad);
            StringAssert.Contains(crossCompBad.Value?.ToString() ?? string.Empty, "comp-a-shared-host");

            // Masked raw base-env property: Component B trying to create_service=true targeting raw-base-shared-cluster must be rejected
            var maskedBad = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-masked-host",
                    BaseEnvironmentId = 20,
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["ConsumerComp:create_service"] = "true",
                        ["ConsumerComp:service_name"] = "raw-base-shared-cluster"
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(maskedBad);
            StringAssert.Contains(maskedBad.Value?.ToString() ?? string.Empty, "raw-base-shared-cluster");

            // Valid provision propagates DOrcInheritedSharedHostNames to the submitted request for TerraformRunner enforcement
            _environments.CreateEnvironment(Arg.Any<EnvironmentApiModel>(), _user).Returns(ci =>
            {
                var created = ci.Arg<EnvironmentApiModel>();
                created.EnvironmentId = 99;
                return created;
            });
            RequestDto? capturedProvision = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => capturedProvision = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 9901, Status = "Pending" });

            var ok = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-valid-host",
                    BaseEnvironmentId = 20
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(ok);
            Assert.IsNotNull(capturedProvision);
            var inheritedHostsProp = capturedProvision.RequestProperties
                .SingleOrDefault(p => p.PropertyName == TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName);
            Assert.IsNotNull(inheritedHostsProp);
            StringAssert.Contains(inheritedHostsProp.PropertyValue, "comp-a-shared-host");
            StringAssert.Contains(inheritedHostsProp.PropertyValue, "raw-base-shared-cluster");
        }

        [TestMethod]
        public void CollectInheritedSharedHostNames_IncludesSiblingProjectsOnBaseEnvironment_AndFailsClosedOnCorruptInputsJson()
        {
            var baseEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Shared-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
            };
            var targetComp = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "AlphaDb",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog
            };
            var siblingComp = new ComponentApiModel
            {
                ComponentId = 201,
                ComponentName = "BetaBus",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog
            };

            _environments.GetEnvironment(20, _user).Returns(baseEnv);
            _environments.GetMappedProjects("Shared-Dev").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" },
                new ProjectApiModel { ProjectId = 20, ProjectName = "Beta" }
            });
            _projects.GetComponentsForProject(10).Returns(new[] { targetComp });
            _projects.GetComponentsForProject(20).Returns(new[] { siblingComp });
            _requests.GetCatalogEnvironmentInputs(101, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 101,
                EnvironmentId = 20,
                InputsJson = "{\"service_name\":\"alpha-host\"}"
            });
            _requests.GetCatalogEnvironmentInputs(201, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 201,
                EnvironmentId = 20,
                InputsJson = "{\"service_name\":\"beta-sibling-host\"}"
            });

            var resolver = new EphemeralParameterResolver(
                _projects,
                _environments,
                _requests,
                new ParameterValidator());

            var hosts = resolver.CollectInheritedSharedHostNames(20, new[] { targetComp }, _user);
            Assert.Contains("alpha-host", hosts);
            Assert.Contains("beta-sibling-host", hosts);

            // Corrupt InputsJson must fail closed with InvalidOperationException naming component ID and base env
            _requests.GetCatalogEnvironmentInputs(201, 20).Returns(new CatalogEnvironmentInputs
            {
                ComponentId = 201,
                EnvironmentId = 20,
                InputsJson = "{corrupt-json"
            });

            var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
                resolver.CollectInheritedSharedHostNames(20, new[] { targetComp }, _user));
            StringAssert.Contains(ex.Message, "201");
            StringAssert.Contains(ex.Message, "Shared-Dev");
        }

        [TestMethod]
        public async Task ProvisionPlanBuilder_ComputesInheritedSharedHostNamesOncePerProvisionPlan()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var component = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "Postgres",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-service-bus",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var baseEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Traveler-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
            };

            _projects.GetProject(10).Returns(project);
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _environments.GetEnvironment(20, _user).Returns(baseEnv);
            _security.CanModifyEnvironment(_user, "Traveler-Dev").Returns(true);
            _security.IsEnvironmentOwnerOrAdmin(_user, "Traveler-Dev").Returns(true);
            _environments.GetEphemeralEnvironments(user: null).Returns(Array.Empty<EnvironmentApiModel>());
            _catalog.GetAsync("azure-service-bus", "1.0.0", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<TerraformTemplateManifest?>(CreateServiceBusManifest()));

            var authorizer = new EphemeralAccessAuthorizer(_security, _environments, _projects, _roles, null, _claimsReader);
            var paramResolver = Substitute.For<IEphemeralParameterResolver>();
            paramResolver.GetProjectComponentsById(10).Returns(new Dictionary<int, ComponentApiModel> { [101] = component });
            paramResolver.GetTargetComponents(10, null, true).Returns(new List<ComponentApiModel> { component });
            paramResolver.CollectInheritedSharedHostNames(20, Arg.Any<IEnumerable<ComponentApiModel>>(), _user)
                .Returns(new[] { "shared-host-once" });
            paramResolver.GetBaseEnvironmentParameterValues(101, 20, _user, out Arg.Any<HashSet<string>>())
                .Returns(ci =>
                {
                    ci[3] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                });
            paramResolver.BuildComponentPreview(
                    component,
                    Arg.Any<TerraformTemplateManifest>(),
                    "eph-once",
                    project,
                    "ephemeral",
                    Arg.Any<IReadOnlyDictionary<string, string?>>(),
                    Arg.Any<IReadOnlyDictionary<string, string?>>(),
                    Arg.Any<HashSet<string>>())
                .Returns(new EphemeralComponentParameterPreviewApiModel
                {
                    ComponentId = 101,
                    ComponentName = "Postgres",
                    TemplateName = "azure-service-bus",
                    ResolvedParameters = new Dictionary<string, string> { ["create_service"] = "false", ["service_name"] = "shared-host-once" }
                });
            paramResolver.ValidateResolvedComponentParameters(
                    component,
                    Arg.Any<TerraformTemplateManifest>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(),
                    Arg.Any<IReadOnlyCollection<string>?>())
                .Returns((string?)null);

            var builder = new EphemeralProvisionPlanBuilder(
                _environments,
                _templates,
                _projects,
                _catalog,
                authorizer,
                paramResolver);

            var outcome = await builder.BuildProvisionPlanAsync(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = "eph-once",
                    BaseEnvironmentId = 20
                },
                _user,
                CancellationToken.None);

            Assert.AreEqual(EphemeralOutcomeKind.Ok, outcome.Kind);
            paramResolver.Received(1).CollectInheritedSharedHostNames(20, Arg.Any<IEnumerable<ComponentApiModel>>(), _user);
            CollectionAssert.AreEqual(new[] { "shared-host-once" }, outcome.Value!.InheritedSharedHostNames.ToList());
        }

        [TestMethod]
        public async Task Teardown_WhenCancelled_DoesNotMarkTeardownFailed_AndPersistsRetainWithForceDeleteSentinel()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 81,
                EnvironmentName = "eph-cancel-policy",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-cancel-policy").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(81, false, Arg.Any<DateTime>(), out previousState, false, Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-cancel-policy").Returns(true);
            _environments.GetMappedProjects("eph-cancel-policy").Returns(new[]
            {
                new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" }
            });
            _projects.GetComponentsForProject(10).Returns(new[]
            {
                new ComponentApiModel
                {
                    ComponentId = 101,
                    ComponentName = "AlphaDb",
                    ComponentType = ComponentType.Terraform,
                    TerraformSourceType = TerraformSourceType.Catalog,
                    IsEnabled = true
                }
            });
            _requests.GetProvisionedComponentIdsForEnvironment(81).Returns(new[] { 101 });
            _requests.GetProvisionedProjectsForComponent(81, 101).Returns(new[] { "Alpha" });

            using var cts = new CancellationTokenSource();
            _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), _user, Arg.Any<CancellationToken>())
                .Returns<Task<RequestStatusDto>>(_ =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                });

            var controller = CreateController(_roles);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                controller.Teardown(
                    "eph-cancel-policy",
                    new EphemeralEnvironmentTeardownRequestApiModel
                    {
                        RetainMetadataAfterTeardown = true,
                        ForceDeleteMetadataOnNoComponents = true
                    },
                    cts.Token));

            _environments.Received(1).TryClaimEphemeralEnvironmentForTeardown(
                81,
                false,
                Arg.Any<DateTime>(),
                out _,
                false,
                EphemeralTeardownSentinels.RetainWithForceDeleteNoComponentsExpiryUtc);
            _environments.DidNotReceive().UpdateEphemeralState(81, EphemeralEnvironmentStates.TearingDown, Arg.Any<DateTime?>());
            _environments.DidNotReceive().UpdateEphemeralState(81, EphemeralEnvironmentStates.TeardownFailed);
            _environments.DidNotReceive().UpdateEphemeralState("eph-cancel-policy", EphemeralEnvironmentStates.TeardownFailed);
        }

        [TestMethod]
        public async Task Teardown_EmptyPlanWhenCancelled_ThrowsWithoutFinalizingOrDeleting_AndPassesPolicySentinelToClaim()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 82,
                EnvironmentName = "eph-empty-cancel",
                IsEphemeral = true,
                EphemeralState = EphemeralEnvironmentStates.Ready
            };
            string? previousState;
            _environments.GetEnvironment("eph-empty-cancel").Returns(env);
            _environments.TryClaimEphemeralEnvironmentForTeardown(
                    82,
                    false,
                    Arg.Any<DateTime>(),
                    out previousState,
                    false,
                    Arg.Any<DateTime?>())
                .Returns(true);
            _security.CanModifyEnvironment(_user, "eph-empty-cancel").Returns(true);
            _environments.GetMappedProjects("eph-empty-cancel").Returns(Array.Empty<ProjectApiModel>());

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var controller = CreateController(_roles);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                controller.Teardown(
                    "eph-empty-cancel",
                    new EphemeralEnvironmentTeardownRequestApiModel
                    {
                        RetainMetadataAfterTeardown = false,
                        ForceDeleteMetadataOnNoComponents = false
                    },
                    cts.Token));

            _environments.Received(1).TryClaimEphemeralEnvironmentForTeardown(
                82,
                false,
                Arg.Any<DateTime>(),
                out _,
                false,
                EphemeralTeardownSentinels.DeleteMetadataExpiryUtc);
            _environments.DidNotReceive().DeleteEnvironmentInternal(82);
            _environments.DidNotReceive().UpdateEphemeralState(82, EphemeralEnvironmentStates.TornDown);
            _environments.DidNotReceive().UpdateEphemeralState(82, EphemeralEnvironmentStates.TeardownFailed);
        }

        [TestMethod]
        [DataRow("[]")]
        [DataRow("null")]
        [DataRow("{\"sku_name\":null}")]
        [DataRow("{\"ephemeral\":{\"sku_name\":null}}")]
        [DataRow("{\"ephemeral\":{\"sku_name\":[\"a\"]}}")]
        [DataRow("{\"sku_name\":[\"a\"]}")]
        public async Task BlueprintOverrides_RejectNonObjectRootNullValuesAndNonScalarEntries(string invalidJson)
        {
            Assert.ThrowsExactly<ArgumentException>(() => EphemeralParameterResolver.ExtractOverrideKeys(invalidJson));
            Assert.ThrowsExactly<ArgumentException>(() => EphemeralParameterResolver.MergeParameterOverrides(invalidJson, null, "ephemeral"));

            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            _projects.GetProject(10).Returns(project);
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            var controller = CreateController(_roles);

            var badRequest = await controller.CreateTemplate(
                new EnvironmentTemplateApiModel
                {
                    ProjectId = 10,
                    Name = "InvalidOverridesTpl",
                    TierParameterOverridesJson = invalidJson
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(badRequest);
        }

        [TestMethod]
        public async Task RequestSubmitter_DestroyInProjectGraph_ChecksGraphOnceAndDoesNotSwallowInvalidOperationException()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" };
            var comp = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "AlphaDb",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                IsEnabled = true
            };
            _projects.GetComponentsForProject(10).Returns(new[] { comp });
            _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), _user, Arg.Any<CancellationToken>())
                .Returns<Task<RequestStatusDto>>(_ => throw new InvalidOperationException("Transient API error"));

            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _projects,
                _claimsReader,
                new DeploymentRequestDetailSerializer());

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                submitter.SubmitAsync(
                    new EphemeralComponentSubmission(
                        project,
                        "eph-submit-test",
                        new[] { comp },
                        new List<RequestProperty>(),
                        EnvironmentId: 88,
                        IsDestroy: true),
                    _user,
                    CancellationToken.None));

            _projects.Received(1).GetComponentsForProject(10);
            _requests.DidNotReceiveWithAnyArgs().SubmitRequest(default!);
        }

        [TestMethod]
        public async Task Provision_PowerShellOnlyBlueprintWithTeardownComponents_StampsOperationAndForwardsOverrides()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "LegacyApp" };
            var components = new[]
            {
                new ComponentApiModel { ComponentId = 201, ComponentName = "Provision-SqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 202, ComponentName = "Provision-WinVm", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 203, ComponentName = "Sync-ArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 301, ComponentName = "Drop-SqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 302, ComponentName = "Destroy-WinVm", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 303, ComponentName = "Remove-ArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true }
            };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 61,
                ProjectId = 10,
                Name = "PS Full Stack Blueprint",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 240,
                MaxTtlMinutes = 1440,
                ProvisionComponentIds = new List<int> { 201, 202, 203 },
                TeardownComponentIds = new List<int> { 303, 302, 301 }
            };

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(components);
            _security.CanModifyProject(_user, "LegacyApp").Returns(true);
            _templates.GetTemplateById(61).Returns(template);
            _environments.GetEphemeralEnvironments(user: null).Returns(Array.Empty<EnvironmentApiModel>());
            _environments.CreateEnvironment(Arg.Any<EnvironmentApiModel>(), _user).Returns(ci =>
            {
                var created = ci.Arg<EnvironmentApiModel>();
                created.EnvironmentId = 161;
                return created;
            });

            RequestDto? capturedProvision = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => capturedProvision = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 16101, Status = "Pending" });

            var controller = CreateController(_roles);

            // Omitting BuildUrl and BuildNum is allowed for script-backed PowerShell provisioning components and routes via catalog://
            var noBuildOk = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 61,
                    EnvironmentName = "eph-ps-nobuild"
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(noBuildOk);
            Assert.IsNotNull(capturedProvision);
            Assert.AreEqual(CatalogSentinels.CatalogSchemePrefix, capturedProvision.BuildUrl);
            Assert.AreEqual(string.Empty, capturedProvision.BuildNum);
            capturedProvision = null;

            // Valid PowerShell-only provision succeeds, stamps DOrcEphemeralOperation=provision, and forwards overrides
            var ok = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 61,
                    EnvironmentName = "eph-ps-pr42",
                    BuildNum = "20261222.1",
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["SqlDatabaseName"] = "eph_pr42_db",
                        ["ArgoCdAppSlug"] = "legacy-pr42"
                    }
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(ok);
            Assert.IsNotNull(capturedProvision);

            var opProp = capturedProvision.RequestProperties.SingleOrDefault(
                p => p.PropertyName == TerraformDestroyOperationConstants.EphemeralOperationPropertyName);
            Assert.IsNotNull(opProp);
            Assert.AreEqual(TerraformDestroyOperationConstants.EphemeralOperationProvisionValue, opProp.PropertyValue);

            var sqlDbProp = capturedProvision.RequestProperties.SingleOrDefault(p => p.PropertyName == "SqlDatabaseName");
            Assert.IsNotNull(sqlDbProp);
            Assert.AreEqual("eph_pr42_db", sqlDbProp.PropertyValue);
            Assert.IsFalse(sqlDbProp.IsSensitive);

            var argoProp = capturedProvision.RequestProperties.SingleOrDefault(p => p.PropertyName == "ArgoCdAppSlug");
            Assert.IsNotNull(argoProp);
            Assert.AreEqual("legacy-pr42", argoProp.PropertyValue);
            Assert.IsFalse(argoProp.IsSensitive);

            // Disabled teardown component in template must be rejected at provision time
            components[5].IsEnabled = false;
            var disabledTeardownBad = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 61,
                    EnvironmentName = "eph-ps-disabled-td",
                    BuildNum = "20261222.1"
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(disabledTeardownBad);
        }

        [TestMethod]
        public async Task Provision_PowerShellOverrideTargetingInheritedSharedHost_ReturnsBadRequest()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "LegacyApp" };
            var vmComp = new ComponentApiModel
            {
                ComponentId = 202,
                ComponentName = "Provision-WinVm",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var baseEnv = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "Legacy-Dev",
                IsEphemeral = false,
                EnvironmentIsProd = false
            };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 62,
                ProjectId = 10,
                Name = "PS VM Blueprint",
                BaseEnvironmentId = 20,
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 240,
                MaxTtlMinutes = 1440,
                ProvisionComponentIds = new List<int> { 202 }
            };

            var propertyValues = Substitute.For<IPropertyValuesPersistentSource>();
            propertyValues.GetGlobalProperties(null).Returns(Array.Empty<PropertyValueDto>());
            propertyValues.GetEnvironmentProperties("Legacy-Dev", null).Returns(new[]
            {
                new PropertyValueDto
                {
                    Property = new PropertyApiModel { Name = "VmHostName", Secure = false },
                    Value = "vm-base-shared-01"
                }
            });

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { vmComp });
            _security.CanModifyProject(_user, "LegacyApp").Returns(true);
            _templates.GetTemplateById(62).Returns(template);
            _environments.GetEnvironment(20, _user).Returns(baseEnv);
            _security.CanModifyEnvironment(_user, "Legacy-Dev").Returns(true);
            _security.IsEnvironmentOwnerOrAdmin(_user, "Legacy-Dev").Returns(true);
            _environments.GetEphemeralEnvironments(user: null).Returns(Array.Empty<EnvironmentApiModel>());

            var controller = CreateController(_roles, propertyValuesPersistentSource: propertyValues);

            var badRequest = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 62,
                    EnvironmentName = "eph-ps-shared-vm",
                    BuildNum = "20261222.2",
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["VmHostName"] = "  VM-BASE-SHARED-01  "
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;

            Assert.IsNotNull(badRequest);
            StringAssert.Contains(badRequest.Value?.ToString() ?? string.Empty, "VM-BASE-SHARED-01");
            await _requestService.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
        }

        [TestMethod]
        [DataRow("DOrcEphemeralOperation", "destroy")]
        [DataRow("SqlAdminPassword", "SuperSecret123!")]
        public async Task Provision_PowerShellOverrideWithReservedOrSensitiveKey_ReturnsBadRequest(
            string overrideKey,
            string overrideValue)
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "LegacyApp" };
            var sqlComp = new ComponentApiModel
            {
                ComponentId = 201,
                ComponentName = "Provision-SqlDb",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 63,
                ProjectId = 10,
                Name = "PS SQL Blueprint",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 240,
                MaxTtlMinutes = 1440,
                ProvisionComponentIds = new List<int> { 201 }
            };

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { sqlComp });
            _security.CanModifyProject(_user, "LegacyApp").Returns(true);
            _templates.GetTemplateById(63).Returns(template);
            _environments.GetEphemeralEnvironments(user: null).Returns(Array.Empty<EnvironmentApiModel>());

            var controller = CreateController(_roles);

            var badRequest = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 63,
                    EnvironmentName = "eph-ps-rejected",
                    BuildNum = "20261222.3",
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        [overrideKey] = overrideValue
                    }
                },
                CancellationToken.None) as BadRequestObjectResult;

            Assert.IsNotNull(badRequest);
            await _requestService.DidNotReceiveWithAnyArgs().CreateRequestAsync(default!, default!, default);
        }

        [TestMethod]
        public async Task BlueprintPortability_ExportAndImport_RoundTripsTeardownComponentIdsAndNames()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "LegacyApp" };
            var components = new[]
            {
                new ComponentApiModel { ComponentId = 201, ComponentName = "Provision-SqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 202, ComponentName = "Provision-WinVm", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 301, ComponentName = "Drop-SqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true },
                new ComponentApiModel { ComponentId = 302, ComponentName = "Destroy-WinVm", ComponentType = ComponentType.PowerShell, IsEnabled = true }
            };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 64,
                ProjectId = 10,
                ProjectName = "LegacyApp",
                Name = "PS RoundTrip Blueprint",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 240,
                MaxTtlMinutes = 1440,
                ProvisionComponentIds = new List<int> { 201, 202 },
                TeardownComponentIds = new List<int> { 302, 301 }
            };

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(components);
            _security.CanModifyProject(_user, "LegacyApp").Returns(true);
            _templates.GetTemplateById(64).Returns(template);
            _templates.CreateTemplate(Arg.Any<EnvironmentTemplateApiModel>(), Arg.Any<string>())
                .Returns(ci => ci.Arg<EnvironmentTemplateApiModel>());

            var controller = CreateController(_roles);

            // CreateTemplate validates unknown TeardownComponentIds and deduplicates valid ones
            var unknownTdBad = await controller.CreateTemplate(
                new EnvironmentTemplateApiModel
                {
                    ProjectId = 10,
                    Name = "BadTeardownTpl",
                    ProvisionComponentIds = new List<int> { 201 },
                    TeardownComponentIds = new List<int> { 999 }
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(unknownTdBad);

            var createOk = await controller.CreateTemplate(
                new EnvironmentTemplateApiModel
                {
                    ProjectId = 10,
                    Name = "NormalizedTeardownTpl",
                    ProvisionComponentIds = new List<int> { 201 },
                    TeardownComponentIds = new List<int> { 302, 301, 302 }
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(createOk);
            var createdModel = createOk.Value as EnvironmentTemplateApiModel;
            Assert.IsNotNull(createdModel);
            CollectionAssert.AreEqual(new[] { 302, 301 }, createdModel.TeardownComponentIds.ToArray());

            // Export -> Import round-trip preserves TeardownComponentNames and TeardownComponentIds
            var exportOk = controller.ExportTemplate(64) as OkObjectResult;
            Assert.IsNotNull(exportOk);
            var exported = exportOk.Value as EnvironmentBlueprintDefinitionApiModel;
            Assert.IsNotNull(exported);
            CollectionAssert.AreEqual(new[] { "Provision-SqlDb", "Provision-WinVm" }, exported.ProvisionComponentNames);
            CollectionAssert.AreEqual(new[] { "Destroy-WinVm", "Drop-SqlDb" }, exported.TeardownComponentNames);

            _templates.GetTemplatesForProject(10).Returns(Array.Empty<EnvironmentTemplateApiModel>());
            var importOk = await controller.ImportTemplates(
                new EnvironmentBlueprintImportRequestApiModel
                {
                    ProjectId = 10,
                    Blueprints = new List<EnvironmentBlueprintDefinitionApiModel> { exported }
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(importOk);
            var imported = importOk.Value as EnvironmentBlueprintImportResponseApiModel;
            Assert.IsNotNull(imported);
            Assert.HasCount(1, imported.ImportedTemplates);
            CollectionAssert.AreEqual(new[] { 302, 301 }, imported.ImportedTemplates[0].TeardownComponentIds.ToArray());

            // Unknown TeardownComponentNames must be rejected on import
            exported.TeardownComponentNames.Add("Missing-Teardown-Comp");
            var unknownImportBad = await controller.ImportTemplates(
                new EnvironmentBlueprintImportRequestApiModel
                {
                    ProjectId = 10,
                    Blueprints = new List<EnvironmentBlueprintDefinitionApiModel> { exported }
                },
                CancellationToken.None) as BadRequestObjectResult;
            Assert.IsNotNull(unknownImportBad);
        }

        [TestMethod]
        public async Task RequestSubmitter_ManualDestroyDedicatedPowerShellTeardownComponent_BackfillsBuildMetadataFromProvisionRequest()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "LegacyApp" };
            var teardownComp = new ComponentApiModel
            {
                ComponentId = 301,
                ComponentName = "Drop-SqlDb",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            _projects.GetComponentsForProject(10).Returns(new[] { teardownComp });
            _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), _user, Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 18801, Status = "Pending" });
            _requests.GetLatestAppliedRequestForEnvironment("eph-ps-manual-td", "LegacyApp", 301)
                .Returns((DeploymentRequestApiModel?)null);
            _requests.FindLatestNonDestroyPowerShellProvisionRequest("eph-ps-manual-td", "LegacyApp", 188)
                .Returns(new DeploymentRequestApiModel
                {
                    Id = 18700,
                    BuildUri = "vstfs:///Build/Build/99123",
                    DropLocation = "\\\\drops\\LegacyApp\\20261223.1",
                    BuildNumber = "20261223.1"
                });

            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _projects,
                _claimsReader,
                new DeploymentRequestDetailSerializer());

            var requestId = await submitter.SubmitAsync(
                new EphemeralComponentSubmission(
                    project,
                    "eph-ps-manual-td",
                    new[] { teardownComp },
                    new List<RequestProperty>(),
                    EnvironmentId: 188,
                    IsDestroy: true),
                _user,
                CancellationToken.None);

            Assert.AreEqual(18801, requestId);
            _requests.Received(1).FindLatestNonDestroyPowerShellProvisionRequest("eph-ps-manual-td", "LegacyApp", 188);
            _requests.Received(1).BackfillRequestBuildMetadata(
                18801,
                "vstfs:///Build/Build/99123",
                "\\\\drops\\LegacyApp\\20261223.1",
                "20261223.1");
        }

        [TestMethod]
        [DataRow("vm-base-shared-01.corp.internal")]
        [DataRow("vm-base-shared-01\\MSSQLSERVER")]
        [DataRow("vm-base-shared-01,1433")]
        [DataRow("vm-base-shared-01:5985")]
        [DataRow("https://vm-base-shared-01.corp.internal:443/api")]
        [DataRow("eph-ok-01,vm-base-shared-01")]
        [DataRow("eph-ok-01;vm-base-shared-01.corp.internal")]
        public void ValidatePowerShellOverrides_RejectsCanonicalSharedHostVariants(string candidateHostValue)
        {
            var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["SqlServerHost"] = candidateHostValue
            };

            var error = EphemeralParameterResolver.ValidatePowerShellOverrides(
                overrides,
                Array.Empty<(ComponentApiModel, TerraformTemplateManifest)>(),
                new[] { "vm-base-shared-01" });

            Assert.IsNotNull(error);
            StringAssert.Contains(error, "inherited shared base-environment host");
        }

        [TestMethod]
        [DataRow("ErrorActionPreference")]
        [DataRow("PSModulePath")]
        [DataRow("erroractionpreference")]
        [DataRow("Provision-SqlDb:WhatIfPreference")]
        [DataRow("Host")]
        [DataRow("PSVersionTable")]
        public void ValidatePowerShellOverrides_RejectsAutomaticAndPreferenceVariables(string variableKey)
        {
            var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                [variableKey] = "SilentlyContinue"
            };

            var error = EphemeralParameterResolver.ValidatePowerShellOverrides(
                overrides,
                Array.Empty<(ComponentApiModel, TerraformTemplateManifest)>(),
                Array.Empty<string>());

            Assert.IsNotNull(error);
            StringAssert.Contains(error, "PowerShell automatic or preference variable");
        }

        private static TerraformTemplateManifest CreateSqlDbManifest() => new(
            Name: "azure-sql-db",
            Version: "1.0.0",
            Source: new TerraformTemplateSource("git", "https://example.test/sql.git", "v1.0.0"),
            Parameters: new[]
            {
                new TerraformTemplateParameter("sku_name", TerraformParameterType.String, false, "Basic", "SQL SKU", null, null, null, null, false, false)
            },
            Outputs: Array.Empty<TerraformTemplateOutput>(),
            Description: "SQL Database",
            Tags: Array.Empty<string>(),
            Category: "database",
            RequiredProviders: new Dictionary<string, string>(),
            RequiredTerraformVersion: ">= 1.5.0",
            Owner: "platform",
            Deprecated: false,
            DeprecationReason: null);

        [TestMethod]
        public void ValidatePowerShellOverrides_MixedBlueprint_StillValidatesTerraformComponentScopedOverrideKeys()
        {
            var tfComponent = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "AlphaDb",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-sql-db",
                IsEnabled = true
            };
            var tfManifest = CreateSqlDbManifest();
            var catalogComponents = new List<(ComponentApiModel, TerraformTemplateManifest)>
            {
                (tfComponent, tfManifest)
            };

            var validOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["AlphaDb:sku_name"] = "Basic",
                ["SqlDatabaseName"] = "eph_pr99_db"
            };
            Assert.IsNull(EphemeralParameterResolver.ValidatePowerShellOverrides(
                validOverrides, catalogComponents, Array.Empty<string>()));

            var typoOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["AlphaDb:sku_nmae"] = "Basic",
                ["SqlDatabaseName"] = "eph_pr99_db"
            };
            var error = EphemeralParameterResolver.ValidatePowerShellOverrides(
                typoOverrides, catalogComponents, Array.Empty<string>());

            Assert.IsNotNull(error);
            StringAssert.Contains(error, "AlphaDb:sku_nmae");
            StringAssert.Contains(error, "does not match any target component parameter");
        }

        [TestMethod]
        public async Task Provision_CatalogTerraformWithPowerShellTeardown_RequiresBuildAndForwardsTeardownOverrides()
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "MixedApp" };
            var tfComp = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "AlphaDb",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-sql-db",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };
            var psTeardown = new ComponentApiModel
            {
                ComponentId = 301,
                ComponentName = "Drop-SqlDb",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 65,
                ProjectId = 10,
                Name = "Mixed TF Provision + PS Teardown",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 240,
                MaxTtlMinutes = 1440,
                ProvisionComponentIds = new List<int> { 101 },
                TeardownComponentIds = new List<int> { 301 }
            };
            var manifest = CreateSqlDbManifest();

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { tfComp, psTeardown });
            _security.CanModifyProject(_user, "MixedApp").Returns(true);
            _templates.GetTemplateById(65).Returns(template);
            _catalog.GetAsync("azure-sql-db", "1.0.0", Arg.Any<CancellationToken>()).Returns(manifest);
            _environments.GetEphemeralEnvironments(user: null).Returns(Array.Empty<EnvironmentApiModel>());
            _environments.CreateEnvironment(Arg.Any<EnvironmentApiModel>(), _user).Returns(ci =>
            {
                var created = ci.Arg<EnvironmentApiModel>();
                created.EnvironmentId = 165;
                return created;
            });

            RequestDto? captured = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => captured = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 16501, Status = "Pending" });

            var controller = CreateController(_roles);

            var noBuildOk = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 65,
                    EnvironmentName = "eph-mixed-nobuild"
                },
                CancellationToken.None) as OkObjectResult;
            Assert.IsNotNull(noBuildOk);
            Assert.IsNotNull(captured);
            Assert.AreEqual(CatalogSentinels.CatalogSchemePrefix, captured.BuildUrl);
            Assert.AreEqual(string.Empty, captured.BuildNum);
            captured = null;

            var ok = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    TemplateId = 65,
                    EnvironmentName = "eph-mixed-ok",
                    BuildNum = "20261223.2",
                    ParameterOverrides = new Dictionary<string, string>
                    {
                        ["AlphaDb:sku_name"] = "Standard",
                        ["TeardownCleanupTag"] = "pr-990"
                    }
                },
                CancellationToken.None) as OkObjectResult;

            Assert.IsNotNull(ok);
            Assert.IsNotNull(captured);
            Assert.AreEqual("20261223.2", captured.BuildNum);
            Assert.IsFalse(captured.BuildUrl.StartsWith(CatalogSentinels.CatalogSchemePrefix, StringComparison.OrdinalIgnoreCase));
            var cleanupProp = captured.RequestProperties.SingleOrDefault(p => p.PropertyName == "TeardownCleanupTag");
            Assert.IsNotNull(cleanupProp);
            Assert.AreEqual("pr-990", cleanupProp.PropertyValue);
        }

        [TestMethod]
        [DataRow("App QA 01", "App-QA-01")]
        [DataRow("Eph PR", "Eph_PR")]
        public async Task Provision_CanonicalSlugCollision_ReturnsConflict(string existingEnvName, string requestedEnvName)
        {
            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "Traveler" };
            var component = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "AlphaDb",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog,
                TerraformTemplateName = "azure-sql-db",
                TerraformTemplateVersion = "1.0.0",
                IsEnabled = true
            };

            _projects.GetProject(10).Returns(project);
            _projects.GetComponentsForProject(10).Returns(new[] { component });
            _security.CanModifyProject(_user, "Traveler").Returns(true);
            _environments.GetEphemeralEnvironments(user: null).Returns(new[]
            {
                new EnvironmentApiModel
                {
                    EnvironmentId = 501,
                    EnvironmentName = existingEnvName,
                    IsEphemeral = true,
                    EphemeralState = EphemeralEnvironmentStates.Ready
                }
            });

            var controller = CreateController(_roles);
            var conflict = await controller.Provision(
                new EphemeralEnvironmentProvisionRequestApiModel
                {
                    ProjectId = 10,
                    EnvironmentName = requestedEnvName
                },
                CancellationToken.None) as ConflictObjectResult;

            Assert.IsNotNull(conflict);
            _environments.DidNotReceiveWithAnyArgs().CreateEnvironment(default!, default!);
        }

        [TestMethod]
        public async Task RequestSubmitter_ManualDestroyPowerShellBatch_CarriesForwardMissingUnscopedNonSensitiveOverrides()
        {
            var serializer = new DeploymentRequestDetailSerializer();
            var propertiesSource = Substitute.For<IPropertiesPersistentSource>();
            propertiesSource.IsPropertySecure("VaultSecret").Returns(true);
            propertiesSource.IsPropertySecure("TeardownCleanupTag").Returns(false);

            var project = new ProjectApiModel { ProjectId = 10, ProjectName = "MixedApp" };
            var teardownComp = new ComponentApiModel
            {
                ComponentId = 301,
                ComponentName = "Drop-SqlDb",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true
            };
            _projects.GetComponentsForProject(10).Returns(new[] { teardownComp });

            var priorProvisionXml = serializer.Serialize(new DeploymentRequestDetail
            {
                EnvironmentName = "eph-mixed-manual-td",
                Components = new List<string> { "AlphaDb" },
                Properties = new List<PropertyPair>
                {
                    new(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, TerraformDestroyOperationConstants.EphemeralOperationProvisionValue),
                    new("TeardownCleanupTag", "pr-990"),
                    new("AlphaDb:sku_name", "Standard"),
                    new("InlineSecret", "s3cr3t") { IsSensitive = true },
                    new("VaultSecret", "vault-s3cr3t")
                }
            });

            _requests.GetLatestAppliedRequestForEnvironment("eph-mixed-manual-td", "MixedApp", 301)
                .Returns(new DeploymentRequestApiModel
                {
                    Id = 18900,
                    BuildUri = "vstfs:///Build/Build/99555",
                    DropLocation = "\\\\drops\\MixedApp\\20261223.9",
                    BuildNumber = "20261223.9",
                    RequestDetails = priorProvisionXml
                });

            RequestDto? captured = null;
            _requestService.CreateRequestAsync(
                    Arg.Do<RequestDto>(dto => captured = dto),
                    _user,
                    Arg.Any<CancellationToken>())
                .Returns(new RequestStatusDto { Id = 18901, Status = "Pending" });

            var submitter = new EphemeralRequestSubmitter(
                _requestService,
                _requests,
                _projects,
                _claimsReader,
                serializer,
                propertiesSource);

            var requestId = await submitter.SubmitAsync(
                new EphemeralComponentSubmission(
                    project,
                    "eph-mixed-manual-td",
                    new[] { teardownComp },
                    new List<RequestProperty>(),
                    EnvironmentId: 189,
                    IsDestroy: true),
                _user,
                CancellationToken.None);

            Assert.AreEqual(18901, requestId);
            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.RequestProperties.Any(p => p.PropertyName == "TeardownCleanupTag" && p.PropertyValue == "pr-990"));
            Assert.IsFalse(captured.RequestProperties.Any(p => p.PropertyName == "AlphaDb:sku_name"));
            Assert.IsFalse(captured.RequestProperties.Any(p => p.PropertyName == "InlineSecret"));
            Assert.IsFalse(captured.RequestProperties.Any(p => p.PropertyName == "VaultSecret"));
            _requests.Received(1).BackfillRequestBuildMetadata(
                18901,
                "vstfs:///Build/Build/99555",
                "\\\\drops\\MixedApp\\20261223.9",
                "20261223.9");
        }
    }
}
