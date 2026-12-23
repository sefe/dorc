using Dorc.ApiModel;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Sources.Interfaces;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class EphemeralTeardownPlannerTests
    {
        private IProjectsPersistentSource _projectsSource = null!;
        private IEnvironmentsPersistentSource _environmentsSource = null!;
        private IRequestsPersistentSource _requestsSource = null!;
        private EphemeralTeardownPlanner _planner = null!;
        private EphemeralRequestActivityReader _activityReader = null!;

        [TestInitialize]
        public void Initialize()
        {
            _projectsSource = Substitute.For<IProjectsPersistentSource>();
            _environmentsSource = Substitute.For<IEnvironmentsPersistentSource>();
            _requestsSource = Substitute.For<IRequestsPersistentSource>();

            _projectsSource.GetComponentsForProject(Arg.Any<int>())
                .Returns(Array.Empty<ComponentApiModel>());
            _requestsSource.GetProvisionedComponentDefinitionsForEnvironment(Arg.Any<int>())
                .Returns(Array.Empty<(ProjectApiModel, ComponentApiModel)>());
            _requestsSource.GetProvisionedComponentIdsForEnvironment(Arg.Any<int>())
                .Returns(Array.Empty<int>());
            _requestsSource.GetProvisionedProjectsForComponent(Arg.Any<int>(), Arg.Any<int>())
                .Returns(Array.Empty<string>());
            _requestsSource.GetRequestsForEnvironmentWithStatuses(
                    Arg.Any<string>(),
                    Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                    Arg.Any<bool>())
                .Returns(Array.Empty<DeploymentRequestApiModel>());

            _planner = new EphemeralTeardownPlanner(_projectsSource, _environmentsSource, _requestsSource);
            _activityReader = new EphemeralRequestActivityReader(_requestsSource);
        }

        [TestMethod]
        public void ResolveTeardownPlan_NullEnvironment_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => _planner.ResolveTeardownPlan(null!, null));
        }

        [TestMethod]
        public void ResolveTeardownPlan_UnresolvedDurableComponentId_ReturnsHasUnresolvedTrue()
        {
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "eph-10",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };
            _requestsSource.GetProvisionedComponentIdsForEnvironment(10).Returns(new[] { 999 });

            var plan = _planner.ResolveTeardownPlan(env, null);

            Assert.IsTrue(plan.HasUnresolvedDurableComponents);
            Assert.AreEqual(0, plan.ProjectBatches.Count);
        }

        [TestMethod]
        public void ResolveTeardownPlan_UnresolvedAppliedProject_ReturnsHasUnresolvedTrue()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" };
            var comp = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "TfNet",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "eph-10",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            _environmentsSource.GetMappedProjects("eph-10").Returns(new[] { proj });
            _projectsSource.GetComponentsForProject(1).Returns(new[] { comp });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(10).Returns(new[] { 101 });
            _requestsSource.GetProvisionedProjectsForComponent(10, 101).Returns(new[] { "MissingProj" });

            var plan = _planner.ResolveTeardownPlan(env, null);

            Assert.IsTrue(plan.HasUnresolvedDurableComponents);
            Assert.AreEqual(0, plan.ProjectBatches.Count);
        }

        [TestMethod]
        public void ResolveTeardownPlan_ReversesAndBatchesByProjectAndBuildIdentity()
        {
            var projA = new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" };
            var projB = new ProjectApiModel { ProjectId = 2, ProjectName = "ProjB" };
            var parentComp = new ComponentApiModel
            {
                ComponentId = 100,
                ComponentName = "Parent",
                ComponentType = ComponentType.Terraform,
                Children = new List<ComponentApiModel>
                {
                    new()
                    {
                        ComponentId = 101,
                        ComponentName = "GitComp1",
                        ComponentType = ComponentType.Terraform,
                        TerraformSourceType = TerraformSourceType.Git
                    },
                    new()
                    {
                        ComponentId = 102,
                        ComponentName = "CatalogComp",
                        ComponentType = ComponentType.Terraform,
                        TerraformSourceType = TerraformSourceType.Catalog
                    },
                    new()
                    {
                        ComponentId = 103,
                        ComponentName = "GitComp2",
                        ComponentType = ComponentType.Terraform,
                        TerraformSourceType = TerraformSourceType.Git
                    },
                    new()
                    {
                        ComponentId = 104,
                        ComponentName = "PsComp",
                        ComponentType = ComponentType.PowerShell
                    },
                    new()
                    {
                        ComponentId = null,
                        ComponentName = "NoIdComp",
                        ComponentType = ComponentType.Terraform
                    }
                }
            };
            var duplicateComp = new ComponentApiModel
            {
                ComponentId = 101,
                ComponentName = "GitComp1",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Git
            };
            var projBComp = new ComponentApiModel
            {
                ComponentId = 201,
                ComponentName = "ProjBComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Catalog
            };

            var template = new EnvironmentTemplateApiModel
            {
                Id = 5,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101, 102, 103 }
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 20,
                EnvironmentName = "eph-20",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            _projectsSource.GetProject(1).Returns(projA);
            _environmentsSource.GetMappedProjects("eph-20").Returns(new[] { projA, projB });
            _projectsSource.GetComponentsForProject(1).Returns(new[] { parentComp, duplicateComp });
            _projectsSource.GetComponentsForProject(2).Returns(new[] { projBComp });
            _requestsSource.GetProvisionedComponentDefinitionsForEnvironment(20)
                .Returns(new[]
                {
                    (projA, duplicateComp),
                    (projB, projBComp),
                    (projB, new ComponentApiModel
                    {
                        ComponentId = 202,
                        ComponentName = "DeletedPinnedComp",
                        ComponentType = ComponentType.Terraform,
                        TerraformSourceType = TerraformSourceType.Catalog
                    })
                });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(20)
                .Returns(new[] { 101, 102, 103, 201 });
            _requestsSource.GetProvisionedProjectsForComponent(20, 101).Returns(new[] { "ProjA" });
            _requestsSource.GetProvisionedProjectsForComponent(20, 102).Returns(Array.Empty<string>());
            _requestsSource.GetProvisionedProjectsForComponent(20, 103).Returns(new[] { "ProjA" });
            _requestsSource.GetProvisionedProjectsForComponent(20, 201).Returns(Array.Empty<string>());

            _requestsSource.GetLatestAppliedRequestForEnvironment("eph-20", "ProjA", 101)
                .Returns(new DeploymentRequestApiModel { BuildUri = "u1", DropLocation = "d1", BuildNumber = "b1" });
            _requestsSource.GetLatestAppliedRequestForEnvironment("eph-20", "ProjA", 103)
                .Returns(new DeploymentRequestApiModel { BuildUri = "u2", DropLocation = "d2", BuildNumber = "b2" });

            var plan = _planner.ResolveTeardownPlan(env, template);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            // Reverse order: 201 (ProjB) -> [103 (u2), 102 (null merges with u2)] (ProjA) -> 101 (u1, new batch) (ProjA)
            Assert.AreEqual(3, plan.ProjectBatches.Count);
            Assert.AreEqual(2, plan.ProjectBatches[0].Project.ProjectId);
            CollectionAssert.AreEqual(new[] { 201 }, plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());
            Assert.AreEqual(1, plan.ProjectBatches[1].Project.ProjectId);
            CollectionAssert.AreEqual(new[] { 103, 102 }, plan.ProjectBatches[1].Components.Select(c => c.ComponentId).ToArray());
            Assert.AreEqual(1, plan.ProjectBatches[2].Project.ProjectId);
            CollectionAssert.AreEqual(new[] { 101 }, plan.ProjectBatches[2].Components.Select(c => c.ComponentId).ToArray());
        }

        [TestMethod]
        public void ResolveTeardownPlan_TemplateFallbackAndDuplicateDurableIdAcrossProjects()
        {
            var projA = new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" };
            var projB = new ProjectApiModel { ProjectId = 2, ProjectName = "ProjB" };
            var comp10 = new ComponentApiModel
            {
                ComponentId = 10,
                ComponentName = "SharedComp",
                ComponentType = ComponentType.Terraform,
                TerraformSourceType = TerraformSourceType.Git
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 30,
                EnvironmentName = "eph-30",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            _environmentsSource.GetMappedProjects("eph-30").Returns(new[] { projA, projB });
            _projectsSource.GetComponentsForProject(1).Returns(new[] { comp10 });
            _projectsSource.GetComponentsForProject(2).Returns(new[] { comp10 });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(30).Returns(new[] { 10, 10 });
            _requestsSource.GetProvisionedProjectsForComponent(30, 10).Returns(new[] { "ProjA", "ProjB" });
            _requestsSource.GetLatestAppliedRequestForEnvironment("eph-30", Arg.Any<string>(), 10)
                .Returns((DeploymentRequestApiModel?)null);

            var plan = _planner.ResolveTeardownPlan(env, null);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.AreEqual(2, plan.ProjectBatches.Count);
            Assert.AreEqual(2, plan.ProjectBatches[0].Project.ProjectId);
            Assert.AreEqual(1, plan.ProjectBatches[1].Project.ProjectId);
        }

        [TestMethod]
        public void ResolveTeardownPlan_InventoryAndStatusFallbackAndUnprovisionedAndNoTemplateLeafFallback()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" };
            var compA = new ComponentApiModel { ComponentId = 11, ComponentName = "InvComp", ComponentType = ComponentType.Terraform, IsEnabled = true };
            var compB = new ComponentApiModel { ComponentId = 12, ComponentName = "StatusComp", ComponentType = ComponentType.Terraform, IsEnabled = true };
            var compC = new ComponentApiModel { ComponentId = 13, ComponentName = "DisabledComp", ComponentType = ComponentType.Terraform, IsEnabled = false };
            var compNoId = new ComponentApiModel { ComponentId = null, ComponentName = "NoIdLeaf", ComponentType = ComponentType.Terraform, IsEnabled = true };

            var env = new EnvironmentApiModel
            {
                EnvironmentId = 40,
                EnvironmentName = "eph-40",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            _environmentsSource.GetMappedProjects("eph-40").Returns(new[] { proj });
            _projectsSource.GetComponentsForProject(1).Returns(new[] { compA, compB, compC, compNoId });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(40).Returns((IReadOnlyList<int>)null!);
            _requestsSource.GetTerraformInventoryForEnvironment(40)
                .Returns(new[] { new TerraformInventoryProvenanceApiModel { ComponentId = 11 } });
            _environmentsSource.GetEnvironmentComponentStatuses(40)
                .Returns(new[]
                {
                    new EnvironmentComponentStatusModel { Component = "StatusComp", Status = "Complete" },
                    new EnvironmentComponentStatusModel { Component = "DisabledComp", Status = "Cancelled" },
                    new EnvironmentComponentStatusModel { Component = "", Status = "Complete" }
                });

            // With inventory/status fallback enabled
            var withFallback = _planner.ResolveTeardownPlan(env, null, includeInventoryAndStatusFallback: true);
            Assert.IsFalse(withFallback.HasUnresolvedDurableComponents);
            Assert.AreEqual(1, withFallback.ProjectBatches.Count);
            CollectionAssert.AreEqual(new[] { 12, 11 }, withFallback.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());

            // Without inventory/status fallback, template is null & provisioned -> falls back to enabled leaf components
            var leafFallback = _planner.ResolveTeardownPlan(env, null, includeInventoryAndStatusFallback: false);
            Assert.IsFalse(leafFallback.HasUnresolvedDurableComponents);
            Assert.AreEqual(1, leafFallback.ProjectBatches.Count);
            Assert.AreEqual(3, leafFallback.ProjectBatches[0].Components.Count);

            // With template and null durable ids -> uses template.ProvisionComponentIds
            var tpl = new EnvironmentTemplateApiModel { Id = 1, ProjectId = 999, ProvisionComponentIds = new List<int> { 11 } };
            _projectsSource.GetProject(999).Returns((ProjectApiModel?)null);
            var fromTemplate = _planner.ResolveTeardownPlan(env, tpl, includeInventoryAndStatusFallback: false);
            Assert.AreEqual(1, fromTemplate.ProjectBatches.Count);
            CollectionAssert.AreEqual(new[] { 11 }, fromTemplate.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());

            // Unprovisioned states skip template and leaf fallback ONLY when lifecycle state is Provisioning/ProvisionFailed with no inventory
            _requestsSource.GetTerraformInventoryForEnvironment(40).Returns((IReadOnlyList<TerraformInventoryProvenanceApiModel>)null!);
            _environmentsSource.GetEnvironmentComponentStatuses(40).Returns((IEnumerable<EnvironmentComponentStatusModel>)null!);
            env.EphemeralState = EphemeralEnvironmentStates.Provisioning;
            Assert.AreEqual(0, _planner.ResolveTeardownPlan(env, tpl, includeInventoryAndStatusFallback: true).ProjectBatches.Count);
            env.EphemeralState = EphemeralEnvironmentStates.ProvisionFailed;
            Assert.AreEqual(0, _planner.ResolveTeardownPlan(env, null).ProjectBatches.Count);

            // ProvisionFailed WITH Terraform inventory is NOT unprovisioned
            _requestsSource.GetTerraformInventoryForEnvironment(40)
                .Returns(new[] { new TerraformInventoryProvenanceApiModel { ComponentId = 11 } });
            Assert.HasCount(1, _planner.ResolveTeardownPlan(env, tpl, includeInventoryAndStatusFallback: false).ProjectBatches);
            _requestsSource.GetTerraformInventoryForEnvironment(40).Returns((IReadOnlyList<TerraformInventoryProvenanceApiModel>)null!);

            // Ready environment with ExpiresAtUtc <= DateTime.UnixEpoch (deferred manual teardown) is NEVER unprovisioned
            env.EphemeralState = EphemeralEnvironmentStates.Ready;
            env.ExpiresAtUtc = null;
            Assert.HasCount(1, _planner.ResolveTeardownPlan(env, null).ProjectBatches);
            env.ExpiresAtUtc = DateTime.UnixEpoch;
            Assert.HasCount(1, _planner.ResolveTeardownPlan(env, tpl, includeInventoryAndStatusFallback: false).ProjectBatches);
            Assert.HasCount(1, _planner.ResolveTeardownPlan(env, null).ProjectBatches);

            _environmentsSource.GetMappedProjects("eph-40").Returns((IEnumerable<ProjectApiModel>)null!);
            Assert.IsEmpty(_planner.ResolveTeardownPlan(env, null).ProjectBatches);
        }

        [TestMethod]
        public void InFlightRequestSelectionAndQueries_ClassifyAllNonTerminalStatusesIncludingRestartingAndSnapshots()
        {
            const string destroyXml = "<DeploymentRequestDetail><Properties><PropertyPair><Name>TerraformOperation</Name><Value>Destroy</Value></PropertyPair></Properties></DeploymentRequestDetail>";
            const string applyXml = "<DeploymentRequestDetail><Properties /></DeploymentRequestDetail>";

            _requestsSource.GetRequestsForEnvironmentWithStatuses(
                    "eph-50",
                    Arg.Is<IReadOnlyCollection<DeploymentRequestStatus>>(s =>
                        s.Contains(DeploymentRequestStatus.Pending)
                        && s.Contains(DeploymentRequestStatus.Running)
                        && s.Contains(DeploymentRequestStatus.Requesting)
                        && s.Contains(DeploymentRequestStatus.WaitingConfirmation)
                        && s.Contains(DeploymentRequestStatus.Confirmed)
                        && s.Contains(DeploymentRequestStatus.Paused)
                        && s.Contains(DeploymentRequestStatus.Restarting)
                        && s.Contains(DeploymentRequestStatus.Cancelling)),
                    nonProdOnly: true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel { Id = 1, EnvironmentName = "eph-50", Status = "Pending", RequestDetails = applyXml },
                    new DeploymentRequestApiModel { Id = 2, EnvironmentName = "eph-50", Status = "Running", RequestDetails = applyXml },
                    new DeploymentRequestApiModel { Id = 3, EnvironmentName = "eph-50", Status = "Requesting", RequestDetails = applyXml },
                    new DeploymentRequestApiModel { Id = 5, EnvironmentName = "eph-50", Status = "Running", RequestDetails = destroyXml },
                    new DeploymentRequestApiModel { Id = 6, EnvironmentName = "eph-50", Status = "Paused", RequestDetails = applyXml },
                    new DeploymentRequestApiModel { Id = 7, EnvironmentName = "eph-50", Status = "Cancelling", RequestDetails = applyXml },
                    new DeploymentRequestApiModel { Id = 8, EnvironmentName = "eph-50", Status = "Restarting", RequestDetails = applyXml }
                });
            _requestsSource.GetRequestsForEnvironmentWithStatuses(
                    "other-env",
                    Arg.Any<IReadOnlyCollection<DeploymentRequestStatus>>(),
                    nonProdOnly: true)
                .Returns(new[]
                {
                    new DeploymentRequestApiModel { Id = 4, EnvironmentName = "other-env", Status = "Running", RequestDetails = applyXml }
                });

            Assert.HasCount(7, _activityReader.GetNonTerminalNonProdRequests("eph-50"));
            Assert.IsEmpty(_activityReader.GetNonTerminalNonProdRequests(" "));
            _requestsSource.Received(1).GetRequestsForEnvironmentWithStatuses(
                "eph-50",
                EphemeralRequestActivityReader.NonTerminalRequestStatuses,
                nonProdOnly: true);

            // Snapshot overload avoids repeated SQL queries
            var envSnapshot = _activityReader.GetNonTerminalRequestsForEnvironment("eph-50");
            Assert.HasCount(7, envSnapshot);
            Assert.IsTrue(_activityReader.HasActiveDestroyRequest("eph-50", envSnapshot));
            Assert.IsFalse(_activityReader.HasActiveDestroyRequest("other-env", envSnapshot));
            Assert.IsTrue(_activityReader.HasInFlightCancellingNonDestroyRequests("eph-50", envSnapshot));
            Assert.IsFalse(_activityReader.HasInFlightCancellingNonDestroyRequests("other-env", envSnapshot));

            Assert.IsTrue(_activityReader.HasActiveDestroyRequest("eph-50"));
            Assert.IsFalse(_activityReader.HasActiveDestroyRequest("other-env"));
            Assert.IsTrue(_activityReader.HasInFlightCancellingNonDestroyRequests("eph-50"));
            Assert.IsFalse(_activityReader.HasInFlightCancellingNonDestroyRequests("other-env"));

            var decisions = _activityReader.SelectInFlightNonDestroyRequests("eph-50", envSnapshot);
            Assert.HasCount(6, decisions);
            Assert.HasCount(6, _activityReader.SelectInFlightNonDestroyRequests("eph-50"));

            var pending = decisions.Single(d => d.Request.Id == 1);
            Assert.AreEqual(DeploymentRequestStatus.Cancelled, pending.NextStatus);
            Assert.IsFalse(pending.RequiresWaitForCancellation);

            var running = decisions.Single(d => d.Request.Id == 2);
            Assert.AreEqual(DeploymentRequestStatus.Cancelling, running.NextStatus);
            Assert.IsTrue(running.RequiresWaitForCancellation);

            var requesting = decisions.Single(d => d.Request.Id == 3);
            Assert.AreEqual(DeploymentRequestStatus.Cancelling, requesting.NextStatus);
            Assert.IsTrue(requesting.RequiresWaitForCancellation);

            var paused = decisions.Single(d => d.Request.Id == 6);
            Assert.AreEqual(DeploymentRequestStatus.Cancelled, paused.NextStatus);
            Assert.IsFalse(paused.RequiresWaitForCancellation);

            var cancelling = decisions.Single(d => d.Request.Id == 7);
            Assert.IsNull(cancelling.NextStatus);
            Assert.IsTrue(cancelling.RequiresWaitForCancellation);

            var restarting = decisions.Single(d => d.Request.Id == 8);
            Assert.AreEqual(DeploymentRequestStatus.Cancelling, restarting.NextStatus);
            Assert.IsTrue(restarting.RequiresWaitForCancellation);
        }

        [TestMethod]
        public void BuildDestroyBatchProperties_AndBackfillSiblingDestroyRequestIds_ProduceConsistentMetadata()
        {
            var batch = new EphemeralTeardownBatch(
                new ProjectApiModel { ProjectId = 1, ProjectName = "ProjA" },
                new List<ComponentApiModel>
                {
                    new() { ComponentId = 101, ComponentName = "CompA" },
                    new() { ComponentId = 102, ComponentName = "CompB" }
                });

            var props = EphemeralTeardownPlanner.BuildDestroyBatchProperties(
                environmentId: 42,
                batch: batch,
                provisionedRequestProperties: new[] { new RequestProperty { PropertyName = "CustomProp", PropertyValue = "val" } },
                totalBatchCount: 2,
                deleteEnvironmentOnSuccess: true,
                batchCorrelationId: "corr-123",
                priorSiblingDestroyRequestIds: new[] { 9 });
            Assert.AreEqual(TerraformDestroyOperationConstants.DestroyValue, props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.PropertyName).PropertyValue);
            Assert.AreEqual("corr-123", props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName).PropertyValue);
            Assert.AreEqual("2", props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyBatchCountPropertyName).PropertyValue);
            Assert.AreEqual("9", props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName).PropertyValue);
            Assert.AreEqual("101,102", props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName).PropertyValue);

            var noDeleteProps = EphemeralTeardownPlanner.BuildDestroyBatchProperties(
                environmentId: 42,
                batch: batch,
                provisionedRequestProperties: null,
                totalBatchCount: 1,
                deleteEnvironmentOnSuccess: false,
                batchCorrelationId: "corr-456");
            Assert.IsFalse(noDeleteProps.Any(p => p.PropertyName == TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName));

            // Empty/single ID backfill is a no-op
            EphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(_requestsSource, Array.Empty<int>());
            EphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(_requestsSource, new[] { 10 });
            _requestsSource.DidNotReceive().GetRequest(Arg.Any<int>());

            // Multi-ID backfill upserts sibling list (excluding self) and correlation ID across XML shapes
            var updatedXml = new Dictionary<int, string>();
            _requestsSource.GetRequest(10).Returns(new DeploymentRequestApiModel
            {
                Id = 10,
                RequestDetails = "<DeploymentRequestDetail><Properties><PropertyPair><Name>DOrcSiblingDestroyRequestIds</Name><Value>old</Value></PropertyPair></Properties></DeploymentRequestDetail>"
            });
            _requestsSource.GetRequest(20).Returns(new DeploymentRequestApiModel
            {
                Id = 20,
                RequestDetails = "<DeploymentRequestDetail></DeploymentRequestDetail>"
            });
            _requestsSource.GetRequest(30).Returns(new DeploymentRequestApiModel
            {
                Id = 30,
                RequestDetails = ""
            });
            _requestsSource.When(s => s.UpdateRequestDetails(Arg.Any<int>(), Arg.Any<string>()))
                .Do(call => updatedXml[call.ArgAt<int>(0)] = call.ArgAt<string>(1));

            EphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(_requestsSource, new[] { 10, 20, 30 }, "corr-123");

            Assert.IsTrue(updatedXml.ContainsKey(10));
            StringAssert.Contains(updatedXml[10], "<Value>20,30</Value>");
            StringAssert.Contains(updatedXml[10], "<Name>DOrcDestroyBatchCorrelationId</Name><Value>corr-123</Value>");
            Assert.IsTrue(updatedXml.ContainsKey(20));
            StringAssert.Contains(updatedXml[20], "<Name>DOrcSiblingDestroyRequestIds</Name><Value>10,30</Value>");
            Assert.IsFalse(updatedXml.ContainsKey(30));
        }

        [TestMethod]
        public void ResolveTeardownPlan_PurePowerShellTemplateWithExplicitTeardownIds_PreservesDeclaredOrderAndEmitsEphemeralDestroyOperation()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "OnPremStack" };
            var provisionSql = new ComponentApiModel { ComponentId = 101, ComponentName = "Create-EphemeralSqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var provisionVm = new ComponentApiModel { ComponentId = 102, ComponentName = "Provision-EphemeralWindowsVm", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var provisionArgo = new ComponentApiModel { ComponentId = 103, ComponentName = "Sync-EphemeralArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var removeArgo = new ComponentApiModel { ComponentId = 201, ComponentName = "Remove-EphemeralArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var decommissionVm = new ComponentApiModel { ComponentId = 202, ComponentName = "Decommission-EphemeralWindowsVm", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var dropSql = new ComponentApiModel { ComponentId = 203, ComponentName = "Drop-EphemeralSqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true };

            var template = new EnvironmentTemplateApiModel
            {
                Id = 10,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101, 102, 103 },
                TeardownComponentIds = new List<int> { 201, 202, 203 }
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 60,
                EnvironmentName = "eph-onprem-60",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            _projectsSource.GetProject(1).Returns(proj);
            _projectsSource.GetComponentsForProject(1).Returns(new[] { provisionSql, provisionVm, provisionArgo, removeArgo, decommissionVm, dropSql });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(60).Returns(new[] { 101, 102, 103 });

            var plan = _planner.ResolveTeardownPlan(env, template);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.HasCount(1, plan.ProjectBatches);
            CollectionAssert.AreEqual(
                new[] { 201, 202, 203 },
                plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());

            var props = EphemeralTeardownPlanner.BuildDestroyBatchProperties(
                environmentId: 60,
                batch: plan.ProjectBatches[0],
                provisionedRequestProperties: null,
                totalBatchCount: 1,
                deleteEnvironmentOnSuccess: true,
                batchCorrelationId: null);
            Assert.AreEqual(
                TerraformDestroyOperationConstants.EphemeralOperationDestroyValue,
                props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.EphemeralOperationPropertyName).PropertyValue);
            Assert.AreEqual(
                TerraformDestroyOperationConstants.DestroyValue,
                props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.PropertyName).PropertyValue);
            Assert.AreEqual(
                "true",
                props.Single(p => p.PropertyName == TerraformDestroyOperationConstants.IsDestroyPropertyName).PropertyValue);
        }

        [TestMethod]
        public void ResolveTeardownPlan_PurePowerShellTemplateWithoutExplicitTeardownIds_PlansProvisionedComponentsInReverseOrder()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "OnPremStack" };
            var sqlComp = new ComponentApiModel { ComponentId = 101, ComponentName = "EphemeralSqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var vmComp = new ComponentApiModel { ComponentId = 102, ComponentName = "EphemeralWindowsVm", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var argoComp = new ComponentApiModel { ComponentId = 103, ComponentName = "EphemeralArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true };

            var template = new EnvironmentTemplateApiModel
            {
                Id = 11,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101, 102, 103 },
                TeardownComponentIds = new List<int>()
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 61,
                EnvironmentName = "eph-onprem-61",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            _projectsSource.GetProject(1).Returns(proj);
            _projectsSource.GetComponentsForProject(1).Returns(new[] { sqlComp, vmComp, argoComp });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(61).Returns(new[] { 101, 102, 103 });

            var plan = _planner.ResolveTeardownPlan(env, template);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.HasCount(1, plan.ProjectBatches);
            CollectionAssert.AreEqual(
                new[] { 103, 102, 101 },
                plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());
        }

        [TestMethod]
        public void ResolveTeardownPlan_HybridPowerShellAndTerraformWithExplicitTeardownIds_RunsExplicitFirstThenRemainingTerraformInReverseOrder()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "HybridStack" };
            var tfVnet = new ComponentApiModel { ComponentId = 301, ComponentName = "Tf-Vnet", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true };
            var tfSubnet = new ComponentApiModel { ComponentId = 302, ComponentName = "Tf-Subnet", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true };
            var psSql = new ComponentApiModel { ComponentId = 303, ComponentName = "Create-EphemeralSqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var psVm = new ComponentApiModel { ComponentId = 304, ComponentName = "Provision-EphemeralWindowsVm", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var removeArgo = new ComponentApiModel { ComponentId = 401, ComponentName = "Remove-EphemeralArgoCdApp", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var decommissionVm = new ComponentApiModel { ComponentId = 402, ComponentName = "Decommission-EphemeralWindowsVm", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var dropSql = new ComponentApiModel { ComponentId = 403, ComponentName = "Drop-EphemeralSqlDb", ComponentType = ComponentType.PowerShell, IsEnabled = true };

            var template = new EnvironmentTemplateApiModel
            {
                Id = 12,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 301, 302, 303, 304 },
                TeardownComponentIds = new List<int> { 401, 402, 403 }
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 62,
                EnvironmentName = "eph-hybrid-62",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            _projectsSource.GetProject(1).Returns(proj);
            _projectsSource.GetComponentsForProject(1).Returns(new[] { tfVnet, tfSubnet, psSql, psVm, removeArgo, decommissionVm, dropSql });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(62).Returns(new[] { 301, 302, 303, 304 });

            var plan = _planner.ResolveTeardownPlan(env, template);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.HasCount(2, plan.ProjectBatches);
            CollectionAssert.AreEqual(
                new[] { 401, 402, 403 },
                plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());
            CollectionAssert.AreEqual(
                new[] { 302, 301 },
                plan.ProjectBatches[1].Components.Select(c => c.ComponentId).ToArray());
        }

        [TestMethod]
        public void ResolveTeardownPlan_ExplicitTeardownIdMissingDisabledOrNonLeaf_FailsClosed()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "OnPremStack" };
            var activePs = new ComponentApiModel { ComponentId = 101, ComponentName = "Create-Db", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var disabledTeardown = new ComponentApiModel { ComponentId = 201, ComponentName = "Drop-Db-Disabled", ComponentType = ComponentType.PowerShell, IsEnabled = false };
            var parentTeardown = new ComponentApiModel
            {
                ComponentId = 202,
                ComponentName = "Teardown-Group",
                ComponentType = ComponentType.PowerShell,
                IsEnabled = true,
                Children = new List<ComponentApiModel>
                {
                    new() { ComponentId = 203, ComponentName = "Drop-Db-Child", ComponentType = ComponentType.PowerShell, IsEnabled = true }
                }
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 63,
                EnvironmentName = "eph-failclosed-63",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            _projectsSource.GetProject(1).Returns(proj);
            _projectsSource.GetComponentsForProject(1).Returns(new[] { activePs, disabledTeardown, parentTeardown });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(63).Returns(new[] { 101 });

            var missingPlan = _planner.ResolveTeardownPlan(env, new EnvironmentTemplateApiModel
            {
                Id = 13,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101 },
                TeardownComponentIds = new List<int> { 999 }
            });
            Assert.IsTrue(missingPlan.HasUnresolvedDurableComponents);
            Assert.IsEmpty(missingPlan.ProjectBatches);

            var disabledPlan = _planner.ResolveTeardownPlan(env, new EnvironmentTemplateApiModel
            {
                Id = 14,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101 },
                TeardownComponentIds = new List<int> { 201 }
            });
            Assert.IsTrue(disabledPlan.HasUnresolvedDurableComponents);
            Assert.IsEmpty(disabledPlan.ProjectBatches);

            var nonLeafPlan = _planner.ResolveTeardownPlan(env, new EnvironmentTemplateApiModel
            {
                Id = 15,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 101 },
                TeardownComponentIds = new List<int> { 202 }
            });
            Assert.IsTrue(nonLeafPlan.HasUnresolvedDurableComponents);
            Assert.IsEmpty(nonLeafPlan.ProjectBatches);
        }

        [TestMethod]
        public void ResolveTeardownPlan_NoTemplateFallback_SweepsOnlyTerraformLeavesAndExcludesPowerShell()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "MixedProj" };
            var tfLeaf = new ComponentApiModel { ComponentId = 501, ComponentName = "Tf-Net", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true };
            var psLeaf = new ComponentApiModel { ComponentId = 502, ComponentName = "Ps-Deploy", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 64,
                EnvironmentName = "eph-notemplate-64",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };

            _environmentsSource.GetMappedProjects("eph-notemplate-64").Returns(new[] { proj });
            _projectsSource.GetComponentsForProject(1).Returns(new[] { tfLeaf, psLeaf });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(64).Returns(Array.Empty<int>());

            var plan = _planner.ResolveTeardownPlan(env, template: null, includeInventoryAndStatusFallback: false);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.HasCount(1, plan.ProjectBatches);
            CollectionAssert.AreEqual(
                new[] { 501 },
                plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());
        }

        [TestMethod]
        public void ResolveTeardownPlan_MixedImplicitTeardown_PreservesTrueReverseOrderAndSeparatesCatalogTerraformFromPowerShell()
        {
            var proj = new ProjectApiModel { ProjectId = 1, ProjectName = "MixedStack" };
            var psFirst = new ComponentApiModel { ComponentId = 601, ComponentName = "Ps-Init", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var tfCatalog = new ComponentApiModel { ComponentId = 602, ComponentName = "Tf-Catalog", ComponentType = ComponentType.Terraform, TerraformSourceType = TerraformSourceType.Catalog, IsEnabled = true };
            var psLast = new ComponentApiModel { ComponentId = 603, ComponentName = "Ps-Post", ComponentType = ComponentType.PowerShell, IsEnabled = true };
            var template = new EnvironmentTemplateApiModel
            {
                Id = 16,
                ProjectId = 1,
                ProvisionComponentIds = new List<int> { 601, 602, 603 },
                TeardownComponentIds = new List<int>()
            };
            var env = new EnvironmentApiModel
            {
                EnvironmentId = 65,
                EnvironmentName = "eph-mixed-65",
                EphemeralState = EphemeralEnvironmentStates.Ready,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(2)
            };

            _projectsSource.GetProject(1).Returns(proj);
            _projectsSource.GetComponentsForProject(1).Returns(new[] { psFirst, tfCatalog, psLast });
            _requestsSource.GetProvisionedComponentIdsForEnvironment(65).Returns(new[] { 601, 602, 603 });

            var plan = _planner.ResolveTeardownPlan(env, template);

            Assert.IsFalse(plan.HasUnresolvedDurableComponents);
            Assert.HasCount(3, plan.ProjectBatches);
            CollectionAssert.AreEqual(new[] { 603 }, plan.ProjectBatches[0].Components.Select(c => c.ComponentId).ToArray());
            CollectionAssert.AreEqual(new[] { 602 }, plan.ProjectBatches[1].Components.Select(c => c.ComponentId).ToArray());
            CollectionAssert.AreEqual(new[] { 601 }, plan.ProjectBatches[2].Components.Select(c => c.ComponentId).ToArray());
        }
    }
}
