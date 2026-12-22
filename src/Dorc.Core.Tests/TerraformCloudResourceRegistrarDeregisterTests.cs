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
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_FallsBackToComponentProvenanceViaDeploymentResult()
        {
            var all = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 7, CloudResourceId = 301, DatabaseId = 401 },
                new TerraformInventoryProvenanceApiModel { ComponentId = 8, CloudResourceId = 302, DatabaseId = 402 }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(5, 55).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(5, null).Returns(all);
            _requestsSource.GetDeploymentResults(55).Returns(new DeploymentResultApiModel { Id = 55, ComponentId = 7 });

            _registrar.DeregisterEnvironmentResources(5, 55);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(301, 5, null);
            _cloudSource.DidNotReceive().DetachAndDeleteIfOrphaned(302, 5, Arg.Any<int?>());
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(5, 401, null);
            _dbSource.DidNotReceive().DetachAndDeleteDatabaseIfOrphaned(5, 402, Arg.Any<int?>());
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(5, null);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_FallsBackToReceiptComponentAndCleansProvenanceWhenLast()
        {
            var all = new[]
            {
                new TerraformInventoryProvenanceApiModel { ComponentId = 9, CloudResourceId = 501, DatabaseId = null }
            };
            _requestsSource.GetTerraformInventoryForEnvironment(6, 66).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(6, null).Returns(all);
            _requestsSource.GetDeploymentResults(66).Returns((DeploymentResultApiModel)null!);
            _requestsSource.GetTerraformDeploymentReceipt(66).Returns(new TerraformDeploymentReceipt { ComponentId = 9 });

            _registrar.DeregisterEnvironmentResources(6, 66);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(501, 6, null);
            _requestsSource.Received(1).DeleteTerraformInventoryProvenance(6, null);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedProvenance_UnknownComponent_FallsBackToAllEnvironmentProvenance()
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

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(601, 7, null);
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(7, 701, null);
            _requestsSource.Received(1).DeleteTerraformInventoryProvenance(7, null);

            // Also cover null receipt (with null result) and component with zero matching fallback provenance rows
            _requestsSource.GetDeploymentResults(79).Returns((DeploymentResultApiModel)null!);
            _requestsSource.GetTerraformDeploymentReceipt(79).Returns((TerraformDeploymentReceipt?)null);
            _requestsSource.GetTerraformInventoryForEnvironment(7, 79).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _registrar.DeregisterEnvironmentResources(7, 79);

            _requestsSource.GetDeploymentResults(78).Returns(new DeploymentResultApiModel { Id = 78, ComponentId = 999 });
            _requestsSource.GetTerraformInventoryForEnvironment(7, 78).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _registrar.DeregisterEnvironmentResources(7, 78);
            _requestsSource.DidNotReceive().DeleteTerraformInventoryProvenance(7, 78);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_EmptyScopedAndEmptyEnvironmentProvenance_FallsBackToEnvironmentLinks()
        {
            _requestsSource.GetTerraformInventoryForEnvironment(8, 88).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _requestsSource.GetTerraformInventoryForEnvironment(8, null).Returns(Array.Empty<TerraformInventoryProvenanceApiModel>());
            _cloudSource.GetForEnvironmentId(8).Returns(new[] { new CloudResourceApiModel { Id = 801 }, new CloudResourceApiModel { Id = 0 } });
            _dbSource.GetDatabasesForEnvId(8).Returns(new[] { new DatabaseApiModel { Id = 901 }, new DatabaseApiModel { Id = 0 } });

            _registrar.DeregisterEnvironmentResources(8, 88);

            _cloudSource.Received(1).DetachAndDeleteIfOrphaned(801, 8, null);
            _dbSource.Received(1).DetachAndDeleteDatabaseIfOrphaned(8, 901, null);

            // Also cover null returns from GetForEnvironmentId/GetDatabasesForEnvId and null requestsPersistentSource with resultId
            var registrarWithoutRequests = new TerraformCloudResourceRegistrar(
                _logger, _cloudSource, _auditSource, _envSource, _dbSource, requestsPersistentSource: null);
            _cloudSource.GetForEnvironmentId(10).Returns((IEnumerable<CloudResourceApiModel>)null!);
            _dbSource.GetDatabasesForEnvId(10).Returns((IEnumerable<DatabaseApiModel>)null!);
            registrarWithoutRequests.DeregisterEnvironmentResources(10, 100);
        }

        [TestMethod]
        public void DeregisterEnvironmentResources_WithoutResultIdAndWithErrors_AggregatesAndThrows()
        {
            var registrarWithoutRequests = new TerraformCloudResourceRegistrar(
                _logger, _cloudSource, _auditSource, _envSource, _dbSource, requestsPersistentSource: null);

            _cloudSource.GetForEnvironmentId(9).Returns(new[] { new CloudResourceApiModel { Id = 1001 } });
            _dbSource.GetDatabasesForEnvId(9).Returns(new[] { new DatabaseApiModel { Id = 1002 } });
            _cloudSource.When(s => s.DetachAndDeleteIfOrphaned(1001, 9, null))
                .Do(_ => throw new InvalidOperationException("cloud fail"));
            _dbSource.When(s => s.DetachAndDeleteDatabaseIfOrphaned(9, 1002, null))
                .Do(_ => throw new InvalidOperationException("db fail"));

            var ex = Assert.Throws<InvalidOperationException>(() =>
                registrarWithoutRequests.DeregisterEnvironmentResources(9, null));
            StringAssert.Contains(ex.Message, "Failed to deregister");
        }
    }
}
