using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class VariableScopeOptionsResolverTests
    {
        [TestMethod]
        [DataRow("IAR DV 07", "DV07")]
        [DataRow("IAR QA 12", "QA12")]
        [DataRow("IAR QA 01", "QA01")]
        [DataRow("Endur DV 10", "DV10")]
        [DataRow("IAR DV 11", "DV11")]
        [DataRow("DOrc DV 03", "DV03")]
        [DataRow("TEVO DV 11", "DV11")]
        [DataRow("IDF DV 01", "DV01")]
        [DataRow("Endur v18 PR", "v18PR")]
        [DataRow("Endur Sandbox Testing", "SandboxTesting")]
        [DataRow("Endur-QA-27", "QA27")]
        [DataRow("DV 07", "DV07")]
        [DataRow("SingleWord", "SingleWord")]
        [DataRow("local", "local")]
        public void GetShortNameFromEnvironmentName_ReturnsExpectedShortName(string environmentName, string expected)
        {
            var result = VariableScopeOptionsResolver.GetShortNameFromEnvironmentName(environmentName);
            Assert.AreEqual(expected, result);
        }

        [TestMethod]
        public void GetGlobalScopeOptionDescriptors_EmitsFixedOptionsAndServerAndDatabaseTagTokens()
        {
            var propsSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IPropertiesPersistentSource>();
            var serversSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IServersPersistentSource>();
            var daemonsSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IDaemonsPersistentSource>();
            var dbsSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IDatabasesPersistentSource>();
            var permsSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IUserPermsPersistentSource>();
            var containersSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IContainersPersistentSource>();
            var cloudSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.ICloudResourcesPersistentSource>();
            var apiSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IApiRegistrationsPersistentSource>();
            var envsSource = NSubstitute.Substitute.For<Dorc.PersistentData.Sources.Interfaces.IEnvironmentsPersistentSource>();
            var user = new System.Security.Claims.ClaimsPrincipal();

            envsSource.GetEnvironments(user).Returns(new[]
            {
                new Dorc.ApiModel.EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "ENV-1", UserEditable = true }
            });

            serversSource.GetServersForEnvId(1).Returns(new[]
            {
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-STRAT-01", Tags = new[] { "STP Strategies" } },
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-WEB-01", Tags = new[] { "Web Tier" } },
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-WEB-02", Tags = new[] { "Web Tier" } },
                new Dorc.ApiModel.ServerApiModel { Name = "", Tags = new[] { "Web Tier" } },
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-UNTAGGED", Tags = null }
            });

            dbsSource.GetDatabasesForEnvId(1).Returns(new[]
            {
                new Dorc.ApiModel.DatabaseApiModel { Id = 10, Name = "DB_ENDUR_01", ServerName = "SQL-01", Tags = new[] { "Endur Core" } },
                new Dorc.ApiModel.DatabaseApiModel { Id = 11, Name = "DB_REP_01", ServerName = "SQL-REP-01", Tags = new[] { "Reporting" } },
                new Dorc.ApiModel.DatabaseApiModel { Id = 12, Name = "DB_REP_02", ServerName = "SQL-REP-02", Tags = new[] { "Reporting" } },
                new Dorc.ApiModel.DatabaseApiModel { Id = 13, Name = "", ServerName = "", Tags = new[] { "Reporting" } },
                new Dorc.ApiModel.DatabaseApiModel { Id = 14, Name = "DB_UNTAGGED", ServerName = "SQL-03", Tags = null }
            });

            var resolver = new VariableScopeOptionsResolver(
                propsSource, serversSource, daemonsSource, dbsSource,
                permsSource, containersSource, cloudSource, apiSource, envsSource);

            var descriptors = resolver.GetGlobalScopeOptionDescriptors(user)
                .ToDictionary(d => d.TokenName, StringComparer.OrdinalIgnoreCase);

            Assert.IsTrue(descriptors.ContainsKey("EnvironmentName"));
            Assert.IsTrue(descriptors.ContainsKey("AllServers"));
            Assert.IsTrue(descriptors.ContainsKey("DatabasePermissions"));
            Assert.IsTrue(descriptors.ContainsKey("ServerNames_STP_Strategies"));
            Assert.IsTrue(descriptors.ContainsKey("ServerNames_Web_Tier"));
            Assert.IsTrue(descriptors.ContainsKey("DbServer_Endur_Core"));
            Assert.IsTrue(descriptors.ContainsKey("DbName_Endur_Core"));
            Assert.IsTrue(descriptors.ContainsKey("DbServer_Reporting"));
            Assert.IsTrue(descriptors.ContainsKey("DbName_Reporting"));

            // Null return branch from sources
            serversSource.GetServersForEnvId(1).Returns((IEnumerable<Dorc.ApiModel.ServerApiModel>)null!);
            dbsSource.GetDatabasesForEnvId(1).Returns((IEnumerable<Dorc.ApiModel.DatabaseApiModel>)null!);
            containersSource.GetForEnvironmentId(1).Returns((IEnumerable<Dorc.ApiModel.ContainerApiModel>)null!);
            cloudSource.GetForEnvironmentId(1).Returns((IEnumerable<Dorc.ApiModel.CloudResourceApiModel>)null!);
            apiSource.GetForEnvironmentId(1).Returns((IEnumerable<Dorc.ApiModel.ApiRegistrationApiModel>)null!);
            var nullDescriptors = resolver.GetGlobalScopeOptionDescriptors(user);
            Assert.IsTrue(nullDescriptors.Any(d => d.TokenName == "EnvironmentName"));

            // Populated containers, cloud resources, and API registrations branches
            containersSource.GetForEnvironmentId(1).Returns(new[]
            {
                new Dorc.ApiModel.ContainerApiModel { Id = 1, Name = "cnt-worker-01", Tags = "Worker;Batch" }
            });
            cloudSource.GetForEnvironmentId(1).Returns(new[]
            {
                new Dorc.ApiModel.CloudResourceApiModel { Id = 1, Name = "kv-dorc-01", Tags = "KeyVault" }
            });
            apiSource.GetForEnvironmentId(1).Returns(new[]
            {
                new Dorc.ApiModel.ApiRegistrationApiModel { Id = 1, Name = "api-trade-01", Tags = "TradeApi" }
            });
            var populated = resolver.GetGlobalScopeOptionDescriptors(user)
                .ToDictionary(d => d.TokenName, StringComparer.OrdinalIgnoreCase);
            Assert.IsTrue(populated.ContainsKey("EnvironmentContainers"));
            Assert.IsTrue(populated.ContainsKey("ContainerNames_Worker"));
            Assert.IsTrue(populated.ContainsKey("EnvironmentCloudResources"));
            Assert.IsTrue(populated.ContainsKey("CloudResourceNames_KeyVault"));
            Assert.IsTrue(populated.ContainsKey("EnvironmentApiRegistrations"));
            Assert.IsTrue(populated.ContainsKey("ApiRegistrationNames_TradeApi"));

            // Collision branch ("A B" vs "A_B")
            serversSource.GetServersForEnvId(1).Returns(new[]
            {
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-1", Tags = new[] { "A B" } },
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-2", Tags = new[] { "A_B" } },
                new Dorc.ApiModel.ServerApiModel { Name = "SRV-3", Tags = new[] { "A B", "SafeTag" } }
            });
            var collisionDescriptors = resolver.GetGlobalScopeOptionDescriptors(user)
                .ToDictionary(d => d.TokenName, StringComparer.OrdinalIgnoreCase);
            Assert.IsTrue(collisionDescriptors.TryGetValue("ServerNames_A_B", out var collidingDescriptor));
            Assert.IsTrue(collidingDescriptor.HasCollision);
            Assert.IsTrue(collisionDescriptors.TryGetValue("ServerNames_SafeTag", out var safeTagDescriptor));
            Assert.IsFalse(safeTagDescriptor.HasCollision);
        }
    }
}
