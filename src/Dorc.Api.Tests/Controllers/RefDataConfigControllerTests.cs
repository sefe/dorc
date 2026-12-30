using System.Security.Claims;
using Dorc.Api.Controllers;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class RefDataConfigControllerTests
    {
        [TestMethod]
        public void PutScriptVisibility_ReturnsBadRequestWhenModelIsNull()
        {
            var configSource = Substitute.For<IConfigValuesPersistentSource>();
            var roles = Substitute.For<IRolePrivilegesChecker>();
            roles.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);

            var controller = CreateController(configSource, roles);

            var result = controller.PutScriptVisibility(12, null);

            Assert.IsInstanceOfType(result, typeof(BadRequestObjectResult));
            configSource.DidNotReceiveWithAnyArgs().UpdateConfigValueScriptVisibility(default, default);
        }

        [TestMethod]
        public void PutScriptVisibility_ReturnsForbidWhenCallerIsNotAdmin()
        {
            var configSource = Substitute.For<IConfigValuesPersistentSource>();
            var roles = Substitute.For<IRolePrivilegesChecker>();
            roles.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);

            var controller = CreateController(configSource, roles);

            var result = controller.PutScriptVisibility(12, new ConfigValueScriptVisibilityApiModel { VisibleToScripts = true });

            Assert.IsInstanceOfType(result, typeof(ForbidResult));
            configSource.DidNotReceiveWithAnyArgs().UpdateConfigValueScriptVisibility(default, default);
        }

        [TestMethod]
        public void PutScriptVisibility_ReturnsOkWithUpdatedModel()
        {
            var expected = new ConfigValueApiModel { Id = 12, Key = "MySecret", Secure = true, VisibleToScripts = false };
            var configSource = Substitute.For<IConfigValuesPersistentSource>();
            configSource.UpdateConfigValueScriptVisibility(12, false).Returns(expected);

            var roles = Substitute.For<IRolePrivilegesChecker>();
            roles.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);

            var controller = CreateController(configSource, roles);

            var result = controller.PutScriptVisibility(12, new ConfigValueScriptVisibilityApiModel { VisibleToScripts = false });

            var ok = result as OkObjectResult;
            Assert.IsNotNull(ok);
            Assert.AreSame(expected, ok.Value);
        }

        private static RefDataConfigController CreateController(
            IConfigValuesPersistentSource configSource,
            IRolePrivilegesChecker roles)
        {
            var controller = new RefDataConfigController(configSource, roles);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            };
            return controller;
        }
    }
}
