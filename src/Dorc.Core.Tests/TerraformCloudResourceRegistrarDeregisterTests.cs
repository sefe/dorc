using Dorc.ApiModel;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class TerraformCloudResourceRegistrarDeregisterTests
    {
        private ILogger _logger = null!;
        private ICloudResourcesPersistentSource _cloudSource = null!;
        private ICloudResourceAuditPersistentSource _auditSource = null!;
        private IEnvironmentsPersistentSource _envSource = null!;
        private IDatabasesPersistentSource _dbSource = null!;
        private IRequestsPersistentSource _requestsSource = null!;
        private TerraformCloudResourceRegistrar _registrar = null!;

        [TestInitialize]
        public void Initialize()
        {
            _logger = Substitute.For<ILogger>();
            _cloudSource = Substitute.For<ICloudResourcesPersistentSource>();
            _auditSource = Substitute.For<ICloudResourceAuditPersistentSource>();
            _envSource = Substitute.For<IEnvironmentsPersistentSource>();
            _dbSource = Substitute.For<IDatabasesPersistentSource>();
            _requestsSource = Substitute.For<IRequestsPersistentSource>();

            _cloudSource.ExecuteMutation(Arg.Any<Func<int>>())
                .Returns(call => call.Arg<Func<int>>()());

            _registrar = new TerraformCloudResourceRegistrar(
                _logger,
                _cloudSource,
                _auditSource,
                _envSource,
                _dbSource,
                _requestsSource);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_NonPositiveEnvironmentId_NoOps()
        {
            _registrar.DeregisterEnvironmentResources(0, 10);
            _cloudSource.DidNotReceive().ExecuteMutation(Arg.Any<Func<int>>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_ScopedProvenancePresent_DetachesOnlyUnretainedAndDeletesScopedProvenance()
        {
            var scoped = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 1, CloudResourceId = 100, DatabaseId = 200 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 1, CloudResourceId = 101, DatabaseId = 201 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 1, CloudResourceId = 0, DatabaseId = 0 }
            };
            var all = new[]
            {
                scoped[0],
                scoped[1],
                scoped[2],
                new TerraformInventoryProvenanceApiModel { ComponentId = 2, CloudResourceId = 101, DatabaseId = 201 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 2, CloudResourceId = 0, DatabaseId = 0 }
            };

            _requestsSource.GetTerraformInventoryForEnvironment(5, 99).Returns(scoped);
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(all);

            _registrar.DeregisterEnvironmentResources(5, 99);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(100, 5, 99);
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(101, 5, Arg.Any<int?>());
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(5, 200, 99);
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(5, 201, Arg.Any<int?>());
            _requestsSource.Received(1).DeleteTerraformInventoryProvenance(5, 99);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_FallsBackToComponentProvenanceViaDeploymentResultAndDeletesOnlyThatComponent()
        {
            var projARow = new TerraformInventoryProvenanceApiModel { ComponentId = 7, CloudResourceId = 301, DatabaseId = 401 };
            var all = new[]
            {
                projARow,
                new TerraformInventoryProvenanceApiModel { ComponentId = 8, CloudResourceId = 302, DatabaseId = 402 }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(5, 55).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(all);
            _requestsSource.GetDeploymentResults(55).Returns(new DeploymentResultApiModel { Id = 55, RequestId = 550, ComponentId = 7 });
            _requestsSource.GetRequest(550).Returns(new DeploymentRequestApiModel { Id = 550, Project = "ProjectA" });
            _requestsSource.GetTerraformInventoryProvenanceForComponent(5, 7, "ProjectA").Returns(new[] { projARow });

            _registrar.DeregisterEnvironmentResources(5, 55);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(301, 5, null);
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(302, 5, Arg.Any<int?>());
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(5, 401, null);
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(5, 402, Arg.Any<int?>());
            _requestsSource.Received(1).DeleteTerraformInventoryProvenanceForComponent(5, 7, "ProjectA");
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(5, Arg.Any<int?>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_FallsBackToReceiptComponentAndDeletesOnlyThatComponentProvenance()
        {
            var projARow = new TerraformInventoryProvenanceApiModel { ComponentId = 9, CloudResourceId = 501, DatabaseId = null };
            var all = new[] { projARow };
            _requestsSource.GetTerraformInventoryForEnvironment(6, 66).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(6, null).Returns(all);
            _requestsSource.GetDeploymentResults(66).Returns((DeploymentResultApiModel)null!);
            _requestsSource.GetTerraformDeploymentReceipt(66).Returns(new TerraformDeploymentReceipt { ComponentId = 9, ProjectName = "ProjectA" });
            _requestsSource.GetTerraformInventoryProvenanceForComponent(6, 9, "ProjectA").Returns(new[] { projARow });

            _registrar.DeregisterEnvironmentResources(6, 66);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(501, 6, null);
            _requestsSource.Received(1).DeleteTerraformInventoryProvenanceForComponent(6, 9, "ProjectA");
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(6, Arg.Any<int?>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_UnresolvedProjectName_SkipsFallbackWithoutDetachingOrDeleting()
        {
            var all = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 7, CloudResourceId = 301, DatabaseId = 401 }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(5, 55).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(all);
            _requestsSource.GetDeploymentResults(55).Returns(new DeploymentResultApiModel { Id = 55, RequestId = 0, ComponentId = 7 });
            _requestsSource.GetTerraformDeploymentReceipt(55).Returns((TerraformDeploymentReceipt?)null);

            _registrar.DeregisterEnvironmentResources(5, 55);

            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _requestsSource.DidNotReceive().GetTerraformInventoryProvenanceForComponent(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenanceForComponent(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(Arg.Any<int>(), Arg.Any<int?>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_UnknownComponent_DoesNotDeregisterOtherComponents()
        {
            var all = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 12, CloudResourceId = 601, DatabaseId = 701 }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(7, 77).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(7, null).Returns(all);
            _requestsSource.GetDeploymentResults(77).Returns(new DeploymentResultApiModel { Id = 77, ComponentId = 0 });
            _requestsSource.GetTerraformDeploymentReceipt(77).Returns(new TerraformDeploymentReceipt { ComponentId = 0 });

            _registrar.DeregisterEnvironmentResources(7, 77);

            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(7, Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenanceForComponent(7, Arg.Any<int>());

            // Null receipt with null result also skips safely
            _requestsSource.GetDeploymentResults(79).Returns((DeploymentResultApiModel)null!);
            _requestsSource.GetTerraformDeploymentReceipt(79).Returns((TerraformDeploymentReceipt?)null);
            _requestsSource.GetTerraformInventoryForEnvironment(7, 79).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _registrar.DeregisterEnvironmentResources(7, 79);

            // Component with zero matching fallback provenance rows also skips safely
            _requestsSource.GetDeploymentResults(78).Returns(new DeploymentResultApiModel { Id = 78, ComponentId = 999 });
            _requestsSource.GetTerraformInventoryForEnvironment(7, 78).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _registrar.DeregisterEnvironmentResources(7, 78);

            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenanceForComponent(7, Arg.Any<int>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_NoTerraformProvenance_PreservesManuallyAttachedGlobalResources()
        {
            _requestsSource.GetTerraformInventoryForEnvironment(8, 88).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(8, null).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _cloudSource.GetForEnvironmentId(8).Returns(new[] { new CloudResourceApiModel { Id = 801 } });
            _dbSource.GetDatabasesForEnvId(8).Returns(new[] { new DatabaseApiModel { Id = 901 } });

            _registrar.DeregisterEnvironmentResources(8, 88);
            _registrar.DeregisterEnvironmentResources(8, null);

            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(8, Arg.Any<int?>());

            // Without requestsPersistentSource, provenance cannot be verified -> preserves manual resources
            var registrarWithoutRequests = new TerraformCloudResourceRegistrar(
                _logger, _cloudSource, _auditSource, _envSource, _dbSource, requestsPersistentSource: null);
            registrarWithoutRequests.DeregisterEnvironmentResources(8, 88);
            registrarWithoutRequests.DeregisterEnvironmentResources(8, null);

            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_WithoutResultId_DeregistersAllProvenancedResourcesAndAggregatesErrors()
        {
            var all = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 1, CloudResourceId = 1001, DatabaseId = 1002 }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(9, null).Returns(all);
            _cloudSource.When(s => s.DetachAndDeleteIfOrphaned(1001, 9, null))
                .Do(_ => throw new InvalidOperationException("cloud fail"));
            _dbSource.When(s => s.DetachAndDeleteDatabaseIfOrphaned(9, 1002, null))
                .Do(_ => throw new InvalidOperationException("db fail"));

            var ex = Assert.Throws<InvalidOperationException>(() =>
                _registrar.DeregisterEnvironmentResources(9, null));
            StringAssert.Contains(ex.Message, "Failed to deregister");
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(9, null);

            // When detaching succeeds without resultId, all environment provenance is cleaned up
            _requestsSource.GetTerraformInventoryForEnvironment(10, null).Returns(new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 1, CloudResourceId = 1101, DatabaseId = 1102 }
            });
            _registrar.DeregisterEnvironmentResources(10, null);
            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(1101, 10, null);
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(10, 1102, null);
            _requestsSource.Received(1).DeleteTerraformInventoryProvenance(10, null);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_ProjectADestroyDoesNotDeleteProjectBProvenanceForSharedComponent()
        {
            var projectBProvenance = new[]
            {
                new TerraformInventoryProvenanceApiModel
                {
                    ComponentId = 7,
                    EnvironmentId = 5,
                    CloudResourceId = 301,
                    DatabaseId = 401,
                    FirstSeenResultId = 200,
                    LastSeenResultId = 200
                }
            };

            _requestsSource.GetTerraformInventoryForEnvironment(5, 100).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(projectBProvenance);
            _requestsSource.GetDeploymentResults(100).Returns(new DeploymentResultApiModel { Id = 100, RequestId = 1000, ComponentId = 7 });
            _requestsSource.GetRequest(1000).Returns(new DeploymentRequestApiModel { Id = 1000, Project = "ProjectA" });
            _requestsSource.GetTerraformInventoryProvenanceForComponent(5, 7, "ProjectA")
                .Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());

            _registrar.DeregisterEnvironmentResources(5, 100);

            _requestsSource.Received(1).GetTerraformInventoryProvenanceForComponent(5, 7, "ProjectA");
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenanceForComponent(5, 7, Arg.Any<string?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(5, Arg.Any<int?>());
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_SharedComponentWithProjectAProjectBUnattributedAndMixedRows_OnlyDetachesProjectA()
        {
            var projectAOnly = new[]
            {
                new TerraformInventoryProvenanceApiModel
                {
                    ComponentId = 7,
                    EnvironmentId = 5,
                    CloudResourceId = 501,
                    DatabaseId = 601,
                    FirstSeenResultId = 100,
                    LastSeenResultId = 100
                }
            };
            var allRows = new[]
            {
                projectAOnly[0],
                new TerraformInventoryProvenanceApiModel { ComponentId = 7, EnvironmentId = 5, CloudResourceId = 502, DatabaseId = 602, FirstSeenResultId = 200, LastSeenResultId = 200 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 7, EnvironmentId = 5, CloudResourceId = 503, DatabaseId = 603, FirstSeenResultId = 999, LastSeenResultId = 999 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 7, EnvironmentId = 5, CloudResourceId = 504, DatabaseId = 604, FirstSeenResultId = 100, LastSeenResultId = 200 }
            };

            _requestsSource.GetTerraformInventoryForEnvironment(5, 100).Returns(projectAOnly);
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(allRows);

            _registrar.DeregisterEnvironmentResources(5, 100);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(501, 5, 100);
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(5, 601, 100);
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(502, Arg.Any<int>(), Arg.Any<int?>());
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(503, Arg.Any<int>(), Arg.Any<int?>());
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(504, Arg.Any<int>(), Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), 602, Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), 603, Arg.Any<int?>());
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(Arg.Any<int>(), 604, Arg.Any<int?>());
            _requestsSource.Received(1).DeleteTerraformInventoryProvenance(5, 100);
        }
    }
}
