using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System.Security.Claims;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class DaemonStatusControllerTests
    {
        private IDaemonStatusProbe _probe = null!;
        private ISecurityPrivilegesChecker _security = null!;
        private IEnvironmentsPersistentSource _environments = null!;
        private DaemonStatusController _controller = null!;

        [TestInitialize]
        public void Setup()
        {
            _probe = Substitute.For<IDaemonStatusProbe>();
            _security = Substitute.For<ISecurityPrivilegesChecker>();
            _environments = Substitute.For<IEnvironmentsPersistentSource>();

            _controller = new DaemonStatusController(
                _probe,
                _security,
                _environments,
                Substitute.For<IEnvironmentMapper>())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal() }
                }
            };
        }

        [TestMethod]
        public void GetById_WhenProbeThrowsPlatformNotSupported_Returns503()
        {
            _probe.GetDaemonStatuses(5).Throws(new PlatformNotSupportedException("Windows only"));

            var result = _controller.Get(5) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        }

        [TestMethod]
        public void GetByName_WhenProbeThrowsPlatformNotSupported_Returns503()
        {
            _probe.GetDaemonStatuses("DEV", Arg.Any<ClaimsPrincipal>())
                .Throws(new PlatformNotSupportedException("Windows only"));

            var result = _controller.Get("DEV") as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        }

        [TestMethod]
        public void DiscoverDaemons_WhenProbeThrowsPlatformNotSupported_Returns503()
        {
            _environments.GetEnvironment("DEV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV" });
            _security.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV").Returns(true);
            _probe.DiscoverAndMapDaemons("DEV", Arg.Any<ClaimsPrincipal>())
                .Throws(new PlatformNotSupportedException("Windows only"));

            var result = _controller.DiscoverDaemons("DEV") as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        }

        [TestMethod]
        public void PutDaemonState_WhenProbeThrowsPlatformNotSupported_Returns503()
        {
            _environments.GetEnvironment("DEV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV" });
            _security.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV").Returns(true);
            _probe.ChangeDaemonState(Arg.Any<DaemonStatus>(), Arg.Any<ClaimsPrincipal>())
                .Throws(new PlatformNotSupportedException("Windows only"));

            var result = _controller.PutDaemonState(new DaemonStatusApiModel { EnvName = "DEV" }) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        }
    }
}
