using System.Security.Claims;
using Dorc.Api.Controllers;
using Dorc.ApiModel;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class RequestStatusesControllerPatchTests
    {
        private IRequestsPersistentSource _requests = null!;
        private IRequestsStatusPersistentSource _requestStatuses = null!;
        private IRolePrivilegesChecker _rolePrivilegesChecker = null!;
        private RequestStatusesController _controller = null!;

        [TestInitialize]
        public void Setup()
        {
            _requests = Substitute.For<IRequestsPersistentSource>();
            _requestStatuses = Substitute.For<IRequestsStatusPersistentSource>();
            _rolePrivilegesChecker = Substitute.For<IRolePrivilegesChecker>();

            _controller = new RequestStatusesController(
                _requests,
                _requestStatuses,
                _rolePrivilegesChecker,
                Substitute.For<ILogger<RequestStatusesController>>())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"))
                    }
                }
            };
        }

        [TestMethod]
        public void Patch_NonAdminCaller_ReturnsForbidAndDoesNotAppendLog()
        {
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);

            var response = _controller.Patch(requestId: 10, deploymentResultId: 42, log: "forged");

            Assert.IsInstanceOfType<ForbidResult>(response);
            _requestStatuses.DidNotReceiveWithAnyArgs().AppendLogToJob(default, default!);
        }

        [TestMethod]
        public void Patch_AdminCallerWithMismatchedRequestId_ReturnsNotFoundAndDoesNotAppendLog()
        {
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _requests.GetDeploymentResults(42).Returns(new DeploymentResultApiModel { Id = 42, RequestId = 99 });

            var response = _controller.Patch(requestId: 10, deploymentResultId: 42, log: "diagnostic");

            Assert.IsInstanceOfType<NotFoundObjectResult>(response);
            _requestStatuses.DidNotReceiveWithAnyArgs().AppendLogToJob(default, default!);
        }

        [TestMethod]
        public void Patch_AdminCallerWithMatchingResult_AppendsLogAndReturnsOk()
        {
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _requests.GetDeploymentResults(42).Returns(new DeploymentResultApiModel { Id = 42, RequestId = 10 });

            var response = _controller.Patch(requestId: 10, deploymentResultId: 42, log: "trusted-note");

            Assert.IsInstanceOfType<OkResult>(response);
            _requestStatuses.Received(1).AppendLogToJob(42, "trusted-note");
        }
    }
}
