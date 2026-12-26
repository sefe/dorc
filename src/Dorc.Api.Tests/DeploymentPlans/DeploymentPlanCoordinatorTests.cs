using System.Security.Claims;
using Dorc.Api.Controllers;
using Dorc.Api.DeploymentPlans;
using Dorc.Api.Ephemeral;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Dorc.Api.Tests.DeploymentPlans;

[TestClass]
public class DeploymentPlanCoordinatorTests
{
    private IProjectsPersistentSource _projects = null!;
    private IEnvironmentsPersistentSource _environments = null!;
    private IBundledRequestsPersistentSource _bundles = null!;
    private IEphemeralBlueprintStore _blueprints = null!;
    private IEphemeralEnvironmentProvisioner _provisioner = null!;
    private IRequestService _requestService = null!;
    private ISecurityPrivilegesChecker _security = null!;
    private IClaimsPrincipalReader _claimsReader = null!;
    private DeploymentPlanCoordinator _coordinator = null!;
    private DeploymentPlansController _controller = null!;
    private ClaimsPrincipal _user = null!;

    [TestInitialize]
    public void Setup()
    {
        _projects = Substitute.For<IProjectsPersistentSource>();
        _environments = Substitute.For<IEnvironmentsPersistentSource>();
        _bundles = Substitute.For<IBundledRequestsPersistentSource>();
        _blueprints = Substitute.For<IEphemeralBlueprintStore>();
        _provisioner = Substitute.For<IEphemeralEnvironmentProvisioner>();
        _requestService = Substitute.For<IRequestService>();
        _security = Substitute.For<ISecurityPrivilegesChecker>();
        _claimsReader = Substitute.For<IClaimsPrincipalReader>();
        _user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "DOMAIN\\tester") }, "Test"));

        _claimsReader.GetUserFullDomainName(Arg.Any<ClaimsPrincipal>()).Returns("DOMAIN\\tester");
        _security.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>()).Returns(true);
        _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new RequestStatusDto { Id = 101, Status = "Pending" });

        _coordinator = new DeploymentPlanCoordinator(
            _projects,
            _environments,
            _bundles,
            _blueprints,
            _provisioner,
            _requestService,
            _security,
            _claimsReader);

        _controller = new DeploymentPlansController(_coordinator)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _user } }
        };
    }

    private static ComponentApiModel CatalogComponent(int id, string name, string? tpl = "cosmos", string? ver = "1.0.0") => new()
    {
        ComponentId = id,
        ComponentName = name,
        IsEnabled = true,
        ComponentType = ComponentType.Terraform,
        TerraformSourceType = TerraformSourceType.Catalog,
        TerraformTemplateName = tpl!,
        TerraformTemplateVersion = ver!
    };

    private static ComponentApiModel PowerShellComponent(int id, string name) => new()
    {
        ComponentId = id,
        ComponentName = name,
        IsEnabled = true,
        ComponentType = ComponentType.PowerShell,
        TerraformSourceType = TerraformSourceType.SharedFolder
    };

    private static ComponentApiModel SharedFolderTerraformComponent(int id, string name) => new()
    {
        ComponentId = id,
        ComponentName = name,
        IsEnabled = true,
        ComponentType = ComponentType.Terraform,
        TerraformSourceType = TerraformSourceType.SharedFolder
    };

    [TestMethod]
    public void ArtifactResolver_ClassifiesAllComponentTypesAndPlanCombinations()
    {
        Assert.AreEqual(DeploymentArtifactMode.ModuleVersion, DeploymentArtifactResolver.ResolveComponentArtifactMode(CatalogComponent(1, "cat")));
        Assert.AreEqual(DeploymentArtifactMode.OptionalBuild, DeploymentArtifactResolver.ResolveComponentArtifactMode(PowerShellComponent(2, "ps")));
        Assert.AreEqual(DeploymentArtifactMode.Build, DeploymentArtifactResolver.ResolveComponentArtifactMode(SharedFolderTerraformComponent(3, "tf")));

        var empty = DeploymentArtifactResolver.AssessPlan(Array.Empty<ComponentApiModel>(), false);
        Assert.IsTrue(empty.RequiresBuildArtifact);
        Assert.IsNotNull(empty.RejectionReason);

        var brokenCatalog = DeploymentArtifactResolver.AssessPlan(new[] { CatalogComponent(1, "bad", "", "1.0") }, false);
        Assert.IsNotNull(brokenCatalog.RejectionReason);

        var requiresBuildMissing = DeploymentArtifactResolver.AssessPlan(new[] { SharedFolderTerraformComponent(3, "tf") }, false);
        Assert.IsTrue(requiresBuildMissing.RequiresBuildArtifact);
        Assert.IsNotNull(requiresBuildMissing.RejectionReason);

        var requiresBuildPresent = DeploymentArtifactResolver.AssessPlan(new[] { SharedFolderTerraformComponent(3, "tf") }, true);
        Assert.IsTrue(requiresBuildPresent.RequiresBuildArtifact);
        Assert.IsNull(requiresBuildPresent.RejectionReason);

        var psWithBuild = DeploymentArtifactResolver.AssessPlan(new[] { PowerShellComponent(2, "ps") }, true);
        Assert.IsFalse(psWithBuild.RequiresBuildArtifact);
        Assert.AreEqual(DeploymentArtifactMode.Build, psWithBuild.EffectiveArtifactMode);
        Assert.IsNull(psWithBuild.RejectionReason);

        var psWithoutBuild = DeploymentArtifactResolver.AssessPlan(new[] { PowerShellComponent(2, "ps") }, false);
        Assert.IsFalse(psWithoutBuild.RequiresBuildArtifact);
        Assert.AreEqual(DeploymentArtifactMode.None, psWithoutBuild.EffectiveArtifactMode);

        var catalogWithoutBuild = DeploymentArtifactResolver.AssessPlan(new[] { CatalogComponent(1, "cat") }, false);
        Assert.IsFalse(catalogWithoutBuild.RequiresBuildArtifact);
        Assert.AreEqual(DeploymentArtifactMode.ModuleVersion, catalogWithoutBuild.EffectiveArtifactMode);
    }

    [TestMethod]
    public void GetProjectCatalog_ValidatesAndCombinesStackBundlesAndEphemeralPolicies()
    {
        Assert.IsInstanceOfType<BadRequestObjectResult>(_controller.GetProjectProfiles(0));

        _projects.GetProject(99).Returns((ProjectApiModel?)null);
        Assert.IsInstanceOfType<NotFoundObjectResult>(_controller.GetProjectProfiles(99));

        _projects.GetProject(10).Returns(new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" });
        _projects.GetComponentsForProject(10).Returns(new[]
        {
            PowerShellComponent(1, "SeedDb"),
            CatalogComponent(2, "Cosmos")
        });
        _bundles.GetBundles("Alpha").Returns(new[]
        {
            new BundledRequestsApiModel { BundleName = "Nightly", RequestName = "SeedDb", Sequence = 1 },
            new BundledRequestsApiModel { BundleName = "Unmatched", RequestName = "Ghost", Sequence = 1 }
        });
        _blueprints.GetTemplates(10, _user).Returns(EphemeralOutcome<IEnumerable<EnvironmentTemplateApiModel>>.Ok(new[]
        {
            new EnvironmentTemplateApiModel
            {
                Id = 7,
                ProjectId = 10,
                Name = "Sandbox",
                Description = "Fast sandbox",
                BaseEnvironmentName = "BaseUT",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 180,
                ProvisionComponentIds = new List<int> { 1, 2 }
            },
            new EnvironmentTemplateApiModel
            {
                Id = 8,
                ProjectId = 10,
                Name = "EmptyPolicy",
                DefaultTier = "ephemeral",
                DefaultTtlMinutes = 30,
                ProvisionComponentIds = new List<int>()
            }
        }));

        var ok = _controller.GetProjectProfiles(10) as OkObjectResult;
        Assert.IsNotNull(ok);
        var catalog = ok.Value as ProjectDeploymentCatalogApiModel;
        Assert.IsNotNull(catalog);
        Assert.AreEqual(2, catalog.Steps.Count);
        Assert.AreEqual(5, catalog.Profiles.Count);
        Assert.AreEqual("Full Stack", catalog.Profiles[0].Name);
        Assert.IsFalse(catalog.Profiles[0].RequiresBuildArtifact);
        Assert.AreEqual("Bundle", catalog.Profiles[1].Kind);
        Assert.IsTrue(catalog.Profiles[2].RequiresBuildArtifact);
        Assert.AreEqual("EphemeralPolicy", catalog.Profiles[3].Kind);
        Assert.AreEqual(7, catalog.Profiles[3].EphemeralBlueprintId);
        Assert.AreEqual(3, catalog.Profiles[3].DefaultTtlHours);
    }

    [TestMethod]
    public void PreviewPlan_HandlesValidationExistingAndEphemeralBlueprintTargets()
    {
        Assert.IsInstanceOfType<BadRequestObjectResult>(_controller.Preview(null));

        _projects.GetProject("Missing").Returns((ProjectApiModel?)null);
        Assert.IsInstanceOfType<NotFoundObjectResult>(_controller.Preview(new DeploymentPlanRequestApiModel { Project = "Missing" }));

        _projects.GetProject("Alpha").Returns(new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" });
        _projects.GetComponentsForProject("Alpha").Returns(new[] { PowerShellComponent(1, "SeedDb"), CatalogComponent(2, "Cosmos") });

        // Missing component
        Assert.IsInstanceOfType<BadRequestObjectResult>(_controller.Preview(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Components = new List<string> { "DoesNotExist" }
        }));

        // Empty selection
        Assert.IsInstanceOfType<BadRequestObjectResult>(_controller.Preview(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha"
        }));

        // Existing environment preview
        var existingOk = _controller.Preview(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.ExistingEnvironment,
            Environment = "UT02",
            Components = new List<string> { "SeedDb", "Cosmos" }
        }) as OkObjectResult;
        Assert.IsNotNull(existingOk);
        var existingPreview = existingOk.Value as DeploymentPlanPreviewApiModel;
        Assert.IsNotNull(existingPreview);
        Assert.IsFalse(existingPreview.RequiresBuildArtifact);
        Assert.AreEqual(DeploymentArtifactMode.None, existingPreview.EffectiveArtifactMode);

        // Ephemeral blueprint preview
        _blueprints.GetTemplate(7, _user).Returns(EphemeralOutcome<EnvironmentTemplateApiModel>.Ok(new EnvironmentTemplateApiModel
        {
            Id = 7,
            ProjectId = 10,
            Name = "Sandbox",
            ProvisionComponentIds = new List<int> { 2 }
        }));
        var ephOk = _controller.Preview(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BlueprintId = 7,
            TierName = "dev"
        }) as OkObjectResult;
        Assert.IsNotNull(ephOk);
        var ephPreview = ephOk.Value as DeploymentPlanPreviewApiModel;
        Assert.IsNotNull(ephPreview);
        Assert.AreEqual(DeploymentArtifactMode.ModuleVersion, ephPreview.EffectiveArtifactMode);
        StringAssert.Contains(ephPreview.TargetSummary, "dev");
    }

    [TestMethod]
    public async Task ExecutePlanAsync_ExistingEnvironment_CoversGuardsAndArtifactlessRouting()
    {
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(null));

        _projects.GetProject("Missing").Returns((ProjectApiModel?)null);
        Assert.IsInstanceOfType<NotFoundObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel { Project = "Missing" }));

        _projects.GetProject("Alpha").Returns(new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" });
        _projects.GetComponentsForProject("Alpha").Returns(new[]
        {
            PowerShellComponent(1, "SeedDb"),
            SharedFolderTerraformComponent(3, "LegacyTf")
        });

        // Missing environment
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Components = new List<string> { "SeedDb" }
        }));

        // Reserved lifecycle property
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "UT02",
            Components = new List<string> { "SeedDb" },
            RequestProperties = new List<RequestProperty> { new() { PropertyName = TerraformDestroyOperationConstants.IsDestroyPropertyName, PropertyValue = "true" } }
        }));

        // Unknown environment
        _environments.GetEnvironment("GhostEnv").Returns((EnvironmentApiModel?)null);
        Assert.IsInstanceOfType<NotFoundObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "GhostEnv",
            Components = new List<string> { "SeedDb" }
        }));

        // Blocked ephemeral environment
        _environments.GetEnvironment("TearingEnv").Returns(new EnvironmentApiModel
        {
            EnvironmentId = 55,
            EnvironmentName = "TearingEnv",
            IsEphemeral = true,
            EphemeralState = EphemeralEnvironmentStates.TearingDown
        });
        Assert.IsInstanceOfType<ConflictObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "TearingEnv",
            Components = new List<string> { "SeedDb" }
        }));

        // Forbidden
        _environments.GetEnvironment("LockedEnv").Returns(new EnvironmentApiModel { EnvironmentId = 56, EnvironmentName = "LockedEnv" });
        _security.CanModifyEnvironment(_user, "LockedEnv").Returns(false);
        var forbidden = await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "LockedEnv",
            Components = new List<string> { "SeedDb" }
        }) as ObjectResult;
        Assert.IsNotNull(forbidden);
        Assert.AreEqual(StatusCodes.Status403Forbidden, forbidden.StatusCode);

        // Reserved catalog scheme rejected
        _environments.GetEnvironment("UT02").Returns(new EnvironmentApiModel
        {
            EnvironmentId = 57,
            EnvironmentName = "UT02",
            IsEphemeral = true,
            EphemeralState = EphemeralEnvironmentStates.Ready
        });
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "UT02",
            Components = new List<string> { "SeedDb" },
            BuildUrl = BuildDetails.CatalogSentinel
        }));

        // Build-requiring component without build rejected
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "UT02",
            Components = new List<string> { "LegacyTf" }
        }));

        // Artifactless PowerShell succeeds and injects EphemeralEnvironmentId + CatalogSentinel
        RequestDto? captured = null;
        _requestService.CreateRequestAsync(Arg.Do<RequestDto>(r => captured = r), _user, Arg.Any<CancellationToken>())
            .Returns(new RequestStatusDto { Id = 202, Status = "Pending" });

        var ok = await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "UT02",
            Components = new List<string> { "SeedDb" }
        }) as OkObjectResult;
        Assert.IsNotNull(ok);
        var result = ok.Value as DeploymentPlanResultApiModel;
        Assert.IsNotNull(result);
        Assert.AreEqual(202, result.RequestId);
        Assert.AreEqual(DeploymentArtifactMode.None, result.EffectiveArtifactMode);
        Assert.IsNotNull(captured);
        Assert.AreEqual(BuildDetails.CatalogSentinel, captured.BuildUrl);
        Assert.IsTrue(captured.RequestProperties.Any(p => p.PropertyName == TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName));

        // Request service failure returns BadRequest
        _requestService.CreateRequestAsync(Arg.Any<RequestDto>(), _user, Arg.Any<CancellationToken>())
            .Returns(new RequestStatusDto { Id = 0, Status = "Failed to enqueue" });
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            Environment = "UT02",
            Components = new List<string> { "SeedDb" }
        }));
    }

    [TestMethod]
    public async Task ExecutePlanAsync_NewEphemeralEnvironment_DelegatesToProvisionerAndMapsOutcomes()
    {
        _projects.GetProject("Alpha").Returns(new ProjectApiModel { ProjectId = 10, ProjectName = "Alpha" });

        // Unknown base environment
        _environments.GetEnvironment("BadBase").Returns((EnvironmentApiModel?)null);
        Assert.IsInstanceOfType<BadRequestObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BaseEnvironmentName = "BadBase"
        }));

        // Provisioner error mappings
        _environments.GetEnvironment("BaseUT").Returns(new EnvironmentApiModel { EnvironmentId = 9, EnvironmentName = "BaseUT" });
        _provisioner.ProvisionAsync(Arg.Any<EphemeralEnvironmentProvisionRequestApiModel>(), _user, Arg.Any<CancellationToken>())
            .Returns(EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.Conflict("Already exists"));
        Assert.IsInstanceOfType<ConflictObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BaseEnvironmentName = "BaseUT",
            BlueprintId = 7
        }));

        _provisioner.ProvisionAsync(Arg.Any<EphemeralEnvironmentProvisionRequestApiModel>(), _user, Arg.Any<CancellationToken>())
            .Returns(EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.Forbidden());
        var forb = await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BlueprintId = 7
        }) as ObjectResult;
        Assert.AreEqual(StatusCodes.Status403Forbidden, forb?.StatusCode);

        _provisioner.ProvisionAsync(Arg.Any<EphemeralEnvironmentProvisionRequestApiModel>(), _user, Arg.Any<CancellationToken>())
            .Returns(EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.NotFound("Missing blueprint"));
        Assert.IsInstanceOfType<NotFoundObjectResult>(await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BlueprintId = 7
        }));

        // Happy path
        _provisioner.ProvisionAsync(Arg.Any<EphemeralEnvironmentProvisionRequestApiModel>(), _user, Arg.Any<CancellationToken>())
            .Returns(EphemeralOutcome<EphemeralEnvironmentProvisionResponseApiModel>.Ok(new EphemeralEnvironmentProvisionResponseApiModel
            {
                Environment = new EnvironmentApiModel
                {
                    EnvironmentId = 300,
                    EnvironmentName = "alpha-eph-1234",
                    EphemeralState = EphemeralEnvironmentStates.Provisioning
                },
                ProvisionRequestIds = new List<int> { 501, 502 }
            }));

        var ok = await _controller.Execute(new DeploymentPlanRequestApiModel
        {
            Project = "Alpha",
            TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
            BaseEnvironmentName = "BaseUT",
            BlueprintId = 7,
            TierName = "ephemeral",
            TtlHours = 4,
            Parameters = new Dictionary<string, string> { ["Region"] = "uk" }
        }) as OkObjectResult;
        Assert.IsNotNull(ok);
        var res = ok.Value as DeploymentPlanResultApiModel;
        Assert.IsNotNull(res);
        Assert.AreEqual(DeploymentTargetMode.NewEphemeralEnvironment, res.TargetMode);
        Assert.AreEqual(300, res.EnvironmentId);
        Assert.AreEqual("alpha-eph-1234", res.EnvironmentName);
        Assert.AreEqual(501, res.RequestId);
        Assert.AreEqual(2, res.RequestIds.Count);
    }
}
