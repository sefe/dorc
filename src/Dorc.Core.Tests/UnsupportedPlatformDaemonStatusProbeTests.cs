using Dorc.ApiModel;
using Dorc.Core;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class UnsupportedPlatformDaemonStatusProbeTests
    {
        private IConfigValuesPersistentSource _config = null!;
        private IEnvironmentsPersistentSource _environments = null!;
        private IServersPersistentSource _servers = null!;
        private IDaemonsPersistentSource _daemons = null!;
        private UnsupportedPlatformDaemonStatusProbe _sut = null!;

        [TestInitialize]
        public void Setup()
        {
            _config = Substitute.For<IConfigValuesPersistentSource>();
            _environments = Substitute.For<IEnvironmentsPersistentSource>();
            _servers = Substitute.For<IServersPersistentSource>();
            _daemons = Substitute.For<IDaemonsPersistentSource>();

            _sut = new UnsupportedPlatformDaemonStatusProbe(
                _config,
                NullLogger<UnsupportedPlatformDaemonStatusProbe>.Instance,
                _environments,
                _servers,
                _daemons);
        }

        [TestMethod]
        public void GetDaemonStatuses_WithoutWindowsProbeCredentials_ReturnsDbBackedList()
        {
            var principal = new ClaimsPrincipal();
            var env = new EnvironmentApiModel { EnvironmentId = 7, EnvironmentName = "DEV", EnvironmentIsProd = false };
            _environments.GetEnvironment(7, principal).Returns(env);
            _servers.GetServersForEnvId(7).Returns(new[] { new ServerApiModel { ServerId = 11, Name = "srv-01" } });
            _daemons.GetDaemonsForServer(11).Returns(new[] { new DaemonApiModel { Id = 3, Name = "DorcAgent" } });

            var result = _sut.GetDaemonStatuses(7, principal);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("srv-01", result[0].ServerName);
            Assert.AreEqual("DorcAgent", result[0].DaemonName);
            Assert.AreEqual("DEV", result[0].EnvName);
            Assert.AreEqual("Unsupported", result[0].Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(result[0].ErrorMessage));
        }

        [TestMethod]
        public void GetDaemonStatuses_WithWindowsProbeCredentials_ThrowsPlatformNotSupported()
        {
            var env = new EnvironmentApiModel { EnvironmentId = 8, EnvironmentName = "PROD", EnvironmentIsProd = true };
            _environments.GetEnvironment("PROD", Arg.Any<ClaimsPrincipal>()).Returns(env);
            _config.GetConfigValue("DORC_ProdDeployUsername").Returns("svc_deploy");
            _config.GetConfigValue("DORC_ProdDeployPassword").Returns("secret");

            Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                _sut.GetDaemonStatuses("PROD", new ClaimsPrincipal()));
        }

        [TestMethod]
        public void ChangeDaemonState_ThrowsPlatformNotSupported()
        {
            Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                _sut.ChangeDaemonState(new DaemonStatus { EnvName = "DEV" }, new ClaimsPrincipal()));
        }

        [TestMethod]
        public void DiscoverAndMapDaemons_ThrowsPlatformNotSupported()
        {
            Assert.ThrowsExactly<PlatformNotSupportedException>(() =>
                _sut.DiscoverAndMapDaemons("DEV", new ClaimsPrincipal()));
        }
    }
}
