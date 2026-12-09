using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.Api.Models;
using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.OpenSearchData.Sources.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class ChangeRequestValidationTests
    {
        private sealed class StubHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public HttpRequestMessage? LastRequest { get; private set; }

            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastRequest = request;
                return Task.FromResult(_responder(request));
            }
        }

        private static ServiceNowService CreateServiceNow(
            bool enabled,
            string apiUrl,
            Func<HttpRequestMessage, HttpResponseMessage>? responder = null)
        {
            var config = Substitute.For<IConfigValuesPersistentSource>();
            config.GetConfigValue("UseServiceNow", "false").Returns(enabled ? "true" : "false");
            config.GetConfigValue("ServiceNowApiUrl", string.Empty).Returns(apiUrl);
            config.GetConfigValue("ServiceNowApiSubscriptionKey", string.Empty).Returns("sub-key");
            config.GetConfigValue("ServiceNowAadScope", string.Empty).Returns(string.Empty);

            var tokenService = Substitute.For<IAzureAdTokenService>();
            var handler = new StubHandler(responder ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)));
            return new ServiceNowService(
                new HttpClient(handler),
                Substitute.For<ILogger<ServiceNowService>>(),
                config,
                tokenService);
        }

        private static HttpResponseMessage JsonCrResponse(
            string number,
            string state,
            string approval,
            string? startDate,
            string? endDate)
        {
            var payload = new
            {
                result = new[]
                {
                    new
                    {
                        number,
                        state,
                        approval,
                        short_description = "Deploy release",
                        start_date = startDate,
                        end_date = endDate
                    }
                }
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        }

        [TestMethod]
        public async Task ServiceNowService_ValidateChangeRequest_EnforcesFailClosedAndStateApprovalWindow()
        {
            // Empty CR
            var svcDisabled = CreateServiceNow(false, string.Empty);
            Assert.IsFalse((await svcDisabled.ValidateChangeRequestAsync("   ")).IsValid);

            // Disabled skips validation
            Assert.IsTrue((await svcDisabled.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Enabled + missing URL MUST fail closed
            var svcMissingUrl = CreateServiceNow(true, "   ");
            var missingUrlRes = await svcMissingUrl.ValidateChangeRequestAsync("CHG0012345");
            Assert.IsFalse(missingUrlRes.IsValid);
            StringAssert.Contains(missingUrlRes.Message, "not configured");

            // Closed CR MUST be rejected (no reuse of old closed CRs)
            var now = DateTime.UtcNow;
            var startOk = now.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss");
            var endOk = now.AddHours(1).ToString("yyyy-MM-dd HH:mm:ss");

            var svcClosed = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Closed", "Approved", startOk, endOk));
            Assert.IsFalse((await svcClosed.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Review CR rejected
            var svcReview = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Review", "Approved", startOk, endOk));
            Assert.IsFalse((await svcReview.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Implement + unapproved rejected
            var svcUnapproved = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Implement", "Requested", startOk, endOk));
            Assert.IsFalse((await svcUnapproved.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Implement + Approved + unparseable/missing dates MUST fail closed
            var svcBadDates = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Implement", "Approved", "not-a-date", endOk));
            Assert.IsFalse((await svcBadDates.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Implement + Approved + outside window rejected
            var svcExpired = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Implement", "Approved",
                    now.AddHours(-3).ToString("yyyy-MM-dd HH:mm:ss"),
                    now.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss")));
            Assert.IsFalse((await svcExpired.ValidateChangeRequestAsync("CHG0012345")).IsValid);

            // Implement + Approved + inside window passes
            var svcValid = CreateServiceNow(true, "https://sn.local/api",
                _ => JsonCrResponse("CHG0012345", "Implement", "Approved", startOk, endOk));
            var validRes = await svcValid.ValidateChangeRequestAsync("CHG0012345");
            Assert.IsTrue(validRes.IsValid);
        }

        [TestMethod]
        public async Task ChangeRequestController_ValidateAndCreate_HandlesValidationAndCrInputsMerge()
        {
            var sn = Substitute.For<IServiceNowService>();
            var inputsProvider = Substitute.For<ICrInputsProvider>();
            var controller = new ChangeRequestController(
                sn, inputsProvider, Substitute.For<ILogger<ChangeRequestController>>())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "Test"))
                    }
                }
            };

            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.ValidateChangeRequest(" "));

            sn.ValidateChangeRequestAsync("CHG001").Returns(new ChangeRequestValidationResult { IsValid = true, CrNumber = "CHG001" });
            var valResult = await controller.ValidateChangeRequest("CHG001");
            Assert.IsInstanceOfType<OkObjectResult>(valResult);
            var valOk = (OkObjectResult)valResult;
            Assert.IsTrue(((ChangeRequestValidationResult)valOk.Value!).IsValid);

            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.CreateChangeRequest(null!));

            inputsProvider.GetCrInputsAsync("Endur").Returns(new CrInputsModel
            {
                AssignmentGroup = "Endur Support",
                BusinessService = "Endur"
            });
            sn.CreateChangeRequestAsync(Arg.Any<CreateChangeRequestInput>())
                .Returns(call => new CreateChangeRequestResult
                {
                    Success = true,
                    CrNumber = "CHG999"
                });

            var input = new CreateChangeRequestInput { ProjectName = "Endur", Environment = "Prod" };
            var createOk = await controller.CreateChangeRequest(input) as OkObjectResult;
            Assert.IsNotNull(createOk);
            Assert.AreEqual("Endur Support", input.AssignmentGroup);
            Assert.AreEqual("alice", input.RequestedBy);
            Assert.IsTrue(input.CrInputsFetched);
        }

        [TestMethod]
        public async Task RequestController_Post_ProdCrGateAndOverrideEmailFailureTolerance()
        {
            var requestService = Substitute.For<IRequestService>();
            var requestsSource = Substitute.For<IRequestsPersistentSource>();
            var projectsSource = Substitute.For<IProjectsPersistentSource>();
            var security = Substitute.For<ISecurityPrivilegesChecker>();
            var claimsReader = Substitute.For<IClaimsPrincipalReader>();
            var envSource = Substitute.For<IEnvironmentsPersistentSource>();
            var emailService = Substitute.For<IEmailNotificationService>();
            var snService = Substitute.For<IServiceNowService>();

            var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "DOMAIN\\alice") }, "Test"));
            claimsReader.GetUserFullDomainName(user).Returns("DOMAIN\\alice");
            projectsSource.GetProject("ProjA").Returns(new ProjectApiModel { ProjectName = "ProjA", NotificationEmail = "support@sefe.eu" });
            projectsSource.GetComponentsForProject("ProjA").Returns(new List<ComponentApiModel> { new() { ComponentName = "Comp1" } });
            security.CanModifyEnvironment(user, "ProdEnv").Returns(true);
            envSource.GetEnvironment("ProdEnv").Returns(new EnvironmentApiModel { EnvironmentName = "ProdEnv" });
            envSource.EnvironmentIsProd("ProdEnv").Returns(true);
            requestService.CreateRequest(Arg.Any<RequestDto>(), user).Returns(new RequestStatusDto { Id = 123, Status = "Pending" });

            var controller = new RequestController(
                requestService,
                security,
                Substitute.For<ILogger<RequestController>>(),
                Substitute.For<IDeployableArtefactResolver>(),
                requestsSource,
                projectsSource,
                claimsReader,
                Substitute.For<IDeploymentEventsPublisher>(),
                emailService,
                snService,
                Substitute.For<IConfigurationSettings>(),
                envSource,
                Substitute.For<IDirectorySearcherFactory>(),
                Substitute.For<IDeploymentLogService>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
            };

            RequestDto MakeReq(string? cr = null, bool overrideCr = false) => new()
            {
                Project = "ProjA",
                Environment = "ProdEnv",
                BuildNum = "1.0.0",
                BuildUrl = "https://dev.azure.com/build/1",
                Components = new List<string> { "Comp1" },
                ChangeRequestNumber = cr,
                OverrideCr = overrideCr
            };

            // 1. Missing CR and OverrideCr=false -> 400
            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.Post(MakeReq()));

            // 2. Invalid CR -> 400
            snService.ValidateChangeRequestAsync("CHG_BAD").Returns(new ChangeRequestValidationResult { IsValid = false, Message = "Closed" });
            Assert.IsInstanceOfType<BadRequestObjectResult>(await controller.Post(MakeReq(cr: "CHG_BAD")));

            // 3. Valid CR -> 200
            snService.ValidateChangeRequestAsync("CHG_OK").Returns(new ChangeRequestValidationResult { IsValid = true });
            Assert.IsInstanceOfType<OkObjectResult>(await controller.Post(MakeReq(cr: "CHG_OK")));

            // 4. OverrideCr=true when email service throws MUST still return 200 (deployment already queued)
            emailService.SendCrOverrideNotificationAsync(
                    Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns<Task>(_ => throw new InvalidOperationException("SMTP down"));

            var rawOverrideResult = await controller.Post(MakeReq(overrideCr: true));
            Assert.IsInstanceOfType<OkObjectResult>(rawOverrideResult);
            var overrideResult = (OkObjectResult)rawOverrideResult;
            Assert.AreEqual(123, ((RequestStatusDto)overrideResult.Value!).Id);
        }
    }
}
