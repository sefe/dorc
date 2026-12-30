using System.Security.Claims;
using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class DaemonStatusControllerTests
    {
        [TestMethod]
        public void PutDaemonState_Returns503WhenProbeReturnsNull()
        {
            var probe = Substitute.For<IDaemonStatusProbe>();
            probe.ChangeDaemonState(Arg.Any<DaemonStatus>(), Arg.Any<ClaimsPrincipal>())
                .Returns((DaemonStatus?)null);

            var environments = Substitute.For<IEnvironmentsPersistentSource>();
            environments.GetEnvironment("DEV-ENV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV-ENV" });

            var privileges = Substitute.For<ISecurityPrivilegesChecker>();
            privileges.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV-ENV").Returns(true);

            var controller = CreateController(probe, privileges, environments);

            var result = controller.PutDaemonState(new DaemonStatusApiModel
            {
                EnvName = "DEV-ENV",
                ServerName = "SRV01",
                DaemonName = "Svc1",
                Status = "Starting"
            });

            var objectResult = result as ObjectResult;
            Assert.IsNotNull(objectResult);
            Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, objectResult.StatusCode);
        }

        [TestMethod]
        public void PutDaemonState_Returns400WhenProbeThrowsUnmappedDaemonTargetException()
        {
            var probe = Substitute.For<IDaemonStatusProbe>();
            probe.ChangeDaemonState(Arg.Any<DaemonStatus>(), Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new UnmappedDaemonTargetException("Service is not mapped."));

            var environments = Substitute.For<IEnvironmentsPersistentSource>();
            environments.GetEnvironment("DEV-ENV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV-ENV" });

            var privileges = Substitute.For<ISecurityPrivilegesChecker>();
            privileges.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV-ENV").Returns(true);

            var controller = CreateController(probe, privileges, environments);

            var result = controller.PutDaemonState(new DaemonStatusApiModel
            {
                EnvName = "DEV-ENV",
                ServerName = "SRV01",
                DaemonName = "Svc1",
                Status = "Starting"
            });

            var objectResult = result as ObjectResult;
            Assert.IsNotNull(objectResult);
            Assert.AreEqual(StatusCodes.Status400BadRequest, objectResult.StatusCode);
            Assert.AreEqual("Service is not mapped.", objectResult.Value);
        }

        [TestMethod]
        public void PutDaemonState_Returns403WhenCallerCannotModifyEnvironment()
        {
            var probe = Substitute.For<IDaemonStatusProbe>();
            var environments = Substitute.For<IEnvironmentsPersistentSource>();
            environments.GetEnvironment("DEV-ENV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV-ENV" });

            var privileges = Substitute.For<ISecurityPrivilegesChecker>();
            privileges.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV-ENV").Returns(false);

            var controller = CreateController(probe, privileges, environments);

            var result = controller.PutDaemonState(new DaemonStatusApiModel
            {
                EnvName = "DEV-ENV",
                ServerName = "SRV01",
                DaemonName = "Svc1",
                Status = "Starting"
            });

            var objectResult = result as ObjectResult;
            Assert.IsNotNull(objectResult);
            Assert.AreEqual(StatusCodes.Status403Forbidden, objectResult.StatusCode);
            probe.DidNotReceiveWithAnyArgs().ChangeDaemonState(default!, default!);
        }

        [TestMethod]
        public void PutDaemonState_Returns200WithMappedStatusOnSuccess()
        {
            var probe = Substitute.For<IDaemonStatusProbe>();
            probe.ChangeDaemonState(Arg.Any<DaemonStatus>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new DaemonStatus
                {
                    EnvName = "DEV-ENV",
                    ServerName = "SRV01",
                    DaemonName = "Svc1",
                    Status = "Running"
                });

            var environments = Substitute.For<IEnvironmentsPersistentSource>();
            environments.GetEnvironment("DEV-ENV", Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentName = "DEV-ENV" });

            var privileges = Substitute.For<ISecurityPrivilegesChecker>();
            privileges.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DEV-ENV").Returns(true);

            var controller = CreateController(probe, privileges, environments);

            var result = controller.PutDaemonState(new DaemonStatusApiModel
            {
                EnvName = "DEV-ENV",
                ServerName = "SRV01",
                DaemonName = "Svc1",
                Status = "Starting"
            });

            var objectResult = result as ObjectResult;
            Assert.IsNotNull(objectResult);
            Assert.AreEqual(StatusCodes.Status200OK, objectResult.StatusCode);
            var model = objectResult.Value as DaemonStatusApiModel;
            Assert.IsNotNull(model);
            Assert.AreEqual("Running", model.Status);
        }

        private static DaemonStatusController CreateController(
            IDaemonStatusProbe probe,
            ISecurityPrivilegesChecker privileges,
            IEnvironmentsPersistentSource environments)
        {
            var controller = new DaemonStatusController(
                probe,
                privileges,
                environments,
                Substitute.For<IEnvironmentMapper>());
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            };
            return controller;
        }
    }
}
