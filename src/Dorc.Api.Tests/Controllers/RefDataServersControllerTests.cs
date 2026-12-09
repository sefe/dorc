using System.Security.Claims;
using System.Text.Json;
using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class RefDataServersControllerTests
    {
        private ISecurityPrivilegesChecker _securityPrivilegesChecker = null!;
        private IServersPersistentSource _serversPersistentSource = null!;
        private IServersAuditPersistentSource _serversAuditPersistentSource = null!;
        private IEnvironmentsPersistentSource _environmentsPersistentSource = null!;
        private IDaemonsPersistentSource _daemonsPersistentSource = null!;
        private IClaimsPrincipalReader _claimsPrincipalReader = null!;
        private IWindowsWorkerClient _windowsWorkerClient = null!;
        private RefDataServersController _controller = null!;
        private ClaimsPrincipal _user = null!;

        [TestInitialize]
        public void Setup()
        {
            _securityPrivilegesChecker = Substitute.For<ISecurityPrivilegesChecker>();
            _serversPersistentSource = Substitute.For<IServersPersistentSource>();
            _serversAuditPersistentSource = Substitute.For<IServersAuditPersistentSource>();
            _environmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            _daemonsPersistentSource = Substitute.For<IDaemonsPersistentSource>();
            _claimsPrincipalReader = Substitute.For<IClaimsPrincipalReader>();
            _windowsWorkerClient = Substitute.For<IWindowsWorkerClient>();

            _controller = new RefDataServersController(
                _securityPrivilegesChecker,
                _serversPersistentSource,
                _serversAuditPersistentSource,
                _environmentsPersistentSource,
                _daemonsPersistentSource,
                _claimsPrincipalReader,
                _windowsWorkerClient)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            _user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "TestUser")
            }));
            _controller.HttpContext.User = _user;

            _claimsPrincipalReader.GetUserFullDomainName(Arg.Any<System.Security.Principal.IPrincipal>())
                .Returns("DOMAIN\\TestUser");
        }

        [TestMethod]
        public async Task OperatingSystemProbeRejectsUnregisteredServer()
        {
            _serversPersistentSource.GetServer("attacker.example", _controller.User)
                .Returns((ServerApiModel?)null);

            var result = await _controller.GetServerOperatingFromTarget(
                "attacker.example",
                CancellationToken.None);

            Assert.IsInstanceOfType<NotFoundObjectResult>(result);
            await _windowsWorkerClient.DidNotReceive()
                .GetServerOperatingSystemAsync(
                    Arg.Any<string>(),
                    Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public async Task OperatingSystemProbeAllowsAdminForUnregisteredServer()
        {
            _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "AdminUser"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"));
            _serversPersistentSource.GetServer("new-server.corp.example", _controller.User)
                .Returns((ServerApiModel?)null);
            _windowsWorkerClient
                .GetServerOperatingSystemAsync("new-server.corp.example", CancellationToken.None)
                .Returns(new ServerOperatingSystemApiModel { ProductName = "Windows Server 2022" });

            var result = await _controller.GetServerOperatingFromTarget(
                "new-server.corp.example",
                CancellationToken.None);

            Assert.IsInstanceOfType<OkObjectResult>(result);
            await _windowsWorkerClient.Received(1)
                .GetServerOperatingSystemAsync("new-server.corp.example", CancellationToken.None);
        }

        [TestMethod]
        public async Task OperatingSystemProbeUsesRegisteredCanonicalServerName()
        {
            _serversPersistentSource.GetServer("server01", _controller.User)
                .Returns(new ServerApiModel { ServerId = 12, Name = "SERVER01.corp.example" });
            _windowsWorkerClient
                .GetServerOperatingSystemAsync("SERVER01.corp.example", CancellationToken.None)
                .Returns(new ServerOperatingSystemApiModel());

            var result = await _controller.GetServerOperatingFromTarget(
                "server01",
                CancellationToken.None);

            Assert.IsInstanceOfType<OkObjectResult>(result);
            await _windowsWorkerClient.Received(1)
                .GetServerOperatingSystemAsync(
                    "SERVER01.corp.example",
                    CancellationToken.None);
        }

        [TestMethod]
        public void Post_WithoutAdminOrPowerUserRole_Returns403()
        {
            var newServer = new ServerApiModel { Name = "attacker.example" };

            var actionResult = _controller.Post(newServer);

            var result = Assert.IsInstanceOfType<ObjectResult>(actionResult);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            _serversPersistentSource.DidNotReceive().AddServer(Arg.Any<ServerApiModel>(), Arg.Any<ClaimsPrincipal>());
        }

        [TestMethod]
        public async Task OperatingSystemProbe_EndToEndClientJson_MatchesPrimaryAndWorkerContract()
        {
            const string workerPayload = """{"productName":"Windows Server 2022 Datacenter","currentVersion":"10.0"}""";
            using var httpClient = new HttpClient(new StubHttpHandler(System.Net.HttpStatusCode.OK, workerPayload))
            {
                BaseAddress = new Uri("http://127.0.0.1:5005/")
            };
            var workerClient = new Dorc.Api.Services.HttpWindowsWorkerClient(httpClient);
            var controller = new RefDataServersController(
                _securityPrivilegesChecker,
                _serversPersistentSource,
                _serversAuditPersistentSource,
                _environmentsPersistentSource,
                _daemonsPersistentSource,
                _claimsPrincipalReader,
                workerClient)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = _user }
                }
            };
            _serversPersistentSource.GetServer("SERVER01", _user)
                .Returns(new ServerApiModel { ServerId = 12, Name = "SERVER01" });

            var actionResult = await controller.GetServerOperatingFromTarget("SERVER01", CancellationToken.None);

            var ok = Assert.IsInstanceOfType<OkObjectResult>(actionResult);
            var primaryJson = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions { PropertyNamingPolicy = null });
            using var doc = JsonDocument.Parse(primaryJson);
            Assert.AreEqual("Windows Server 2022 Datacenter", doc.RootElement.GetProperty("ProductName").GetString());
            Assert.AreEqual("10.0", doc.RootElement.GetProperty("CurrentVersion").GetString());
        }

        [TestMethod]
        public void Post_WithTagsArray_PersistsTagsAndWritesAuditWithTagsArray()
        {
            var adminUser = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Name, "TestUser"),
                new Claim(ClaimTypes.Role, "Admin")
            }, "TestAuth"));
            _controller.HttpContext.User = adminUser;

            var newServer = new ServerApiModel
            {
                Name = "NPVM01",
                OsName = "Windows Server 2022",
                Tags = new[] { "PATCH", "PATCH_SCOPE_NP", "PATCH_MODE_AUTO" },
                UserEditable = true
            };
            var createdServer = new ServerApiModel
            {
                ServerId = 101,
                Name = "NPVM01",
                OsName = "Windows Server 2022",
                Tags = new[] { "PATCH", "PATCH_SCOPE_NP", "PATCH_MODE_AUTO" },
                UserEditable = true
            };

            _serversPersistentSource.GetServer("NPVM01", adminUser).Returns((ServerApiModel)null!);
            _serversPersistentSource.AddServer(newServer, adminUser).Returns(createdServer);

            var actionResult = _controller.Post(newServer);
            Assert.IsInstanceOfType<OkObjectResult>(actionResult);
            var result = (OkObjectResult)actionResult;
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            Assert.IsInstanceOfType<ServerApiModel>(result.Value);
            var returned = (ServerApiModel)result.Value;
            Assert.AreEqual(101, returned.ServerId);
            CollectionAssert.AreEqual(new[] { "PATCH", "PATCH_SCOPE_NP", "PATCH_MODE_AUTO" }, returned.Tags.ToArray());

            _serversAuditPersistentSource.Received(1).InsertServerAudit(
                "DOMAIN\\TestUser",
                ActionType.Create,
                101,
                Arg.Is<string?>(before => before == null),
                Arg.Is<string>(json =>
                    json.Contains("\"Tags\"") &&
                    json.Contains("\"PATCH_SCOPE_NP\"") &&
                    !json.Contains("ApplicationTags")));
        }

        [TestMethod]
        public void Put_WithUpdatedTagsArray_UpdatesServerAndWritesBeforeAfterAuditWithTagsArray()
        {
            var beforeServer = new ServerApiModel
            {
                ServerId = 200,
                Name = "PRVM01",
                OsName = "Windows Server 2022",
                Tags = new[] { "AppServer" },
                EnvironmentNames = new List<string> { "Application Production" },
                UserEditable = true
            };
            var updateRequest = new ServerApiModel
            {
                ServerId = 200,
                Name = "PRVM01",
                OsName = "Windows Server 2022",
                Tags = new[] { "AppServer", "PATCH", "PATCH_SCOPE_PR", "PATCH_MODE_MANUAL" },
                EnvironmentNames = new List<string> { "Application Production" },
                UserEditable = true
            };

            _serversPersistentSource.GetEnvironmentNamesForServerId(200)
                .Returns(new List<string> { "Application Production" });
            _environmentsPersistentSource.GetEnvironment("Application Production", _user)
                .Returns(new EnvironmentApiModel { EnvironmentName = "Application Production" });
            _securityPrivilegesChecker.CanModifyEnvironment(_user, "Application Production").Returns(true);
            _serversPersistentSource.GetServer("PRVM01", _user).Returns(beforeServer);
            _serversPersistentSource.GetServer(200, _user).Returns(beforeServer, updateRequest);
            _serversPersistentSource.UpdateServer(200, updateRequest, _user).Returns(updateRequest);

            var actionResult = _controller.Put(200, updateRequest);
            Assert.IsInstanceOfType<OkObjectResult>(actionResult);
            var result = (OkObjectResult)actionResult;
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            Assert.IsInstanceOfType<ServerApiModel>(result.Value);
            var returned = (ServerApiModel)result.Value;
            CollectionAssert.AreEqual(
                new[] { "AppServer", "PATCH", "PATCH_SCOPE_PR", "PATCH_MODE_MANUAL" },
                returned.Tags.ToArray());

            _serversAuditPersistentSource.Received(1).InsertServerAudit(
                "DOMAIN\\TestUser",
                ActionType.Update,
                200,
                Arg.Is<string>(fromJson =>
                    fromJson.Contains("\"Tags\"") &&
                    fromJson.Contains("\"AppServer\"") &&
                    !fromJson.Contains("ApplicationTags")),
                Arg.Is<string>(toJson =>
                    toJson.Contains("\"Tags\"") &&
                    toJson.Contains("\"PATCH_MODE_MANUAL\"") &&
                    !toJson.Contains("ApplicationTags")));
        }

        [TestMethod]
        public void GetAppServersByEnvName_MapsTagLinksToTagsArray()
        {
            var serverEntity = new Server
            {
                Id = 301,
                Name = "APPSRV01",
                OsName = "Windows Server 2022",
                TagLinks = new List<ServerTag>
                {
                    new ServerTag { ServerId = 301, Tag = "appserv" },
                    new ServerTag { ServerId = 301, Tag = "PATCH" }
                },
                Environments = new List<Dorc.PersistentData.Model.Environment>
                {
                    new Dorc.PersistentData.Model.Environment { Id = 11, Name = "Endur DV 01" }
                }
            };
            var serverWithNulls = new Server
            {
                Id = 302,
                Name = null!,
                OsName = null!,
                TagLinks = null!
            };
            _serversPersistentSource.GetAppServerDetails("Endur DV 01")
                .Returns(new List<Server> { serverEntity, serverWithNulls });

            var actionResult = _controller.GetAppServersByEnvName("Endur DV 01");
            Assert.IsInstanceOfType<OkObjectResult>(actionResult);
            var result = (OkObjectResult)actionResult;
            Assert.IsInstanceOfType<List<ServerApiModel>>(result.Value);
            var list = (List<ServerApiModel>)result.Value;
            Assert.AreEqual(2, list.Count);
            CollectionAssert.AreEqual(new[] { "appserv", "PATCH" }, list[0].Tags.ToArray());
            CollectionAssert.AreEqual(new[] { "Endur DV 01" }, list[0].EnvironmentNames.ToArray());
            Assert.AreEqual(string.Empty, list[1].Name);
            Assert.AreEqual(string.Empty, list[1].OsName);
            Assert.AreEqual(0, list[1].Tags.Length);
        }

        [TestMethod]
        public void ServerApiModel_JsonSerializationAndDeserialization_UsesTagsStringArrayAndIgnoresLegacyApplicationTags()
        {
            const string legacyPayload = """
                {
                    "ServerId": 200,
                    "Name": "PRVM01",
                    "OsName": "Windows Server 2022",
                    "ApplicationTags": "PATCH;PATCH_SCOPE_PR;PATCH_MODE_MANUAL"
                }
                """;
            var deserializedFromLegacy = JsonSerializer.Deserialize<ServerApiModel>(legacyPayload);
            Assert.IsNotNull(deserializedFromLegacy);
            Assert.IsEmpty(deserializedFromLegacy.Tags,
                "Sending the removed ApplicationTags string property without Tags (string[]) leaves Tags empty.");

            const string validPayload = """
                {
                    "ServerId": 200,
                    "Name": "PRVM01",
                    "OsName": "Windows Server 2022",
                    "Tags": ["PATCH", "PATCH_SCOPE_PR", "PATCH_MODE_MANUAL"]
                }
                """;
            var deserializedFromTags = JsonSerializer.Deserialize<ServerApiModel>(validPayload);
            Assert.IsNotNull(deserializedFromTags);
            CollectionAssert.AreEqual(
                new[] { "PATCH", "PATCH_SCOPE_PR", "PATCH_MODE_MANUAL" },
                deserializedFromTags.Tags.ToArray());

            var serialized = JsonSerializer.Serialize(deserializedFromTags);
            StringAssert.Contains(serialized, "\"Tags\":[\"PATCH\",\"PATCH_SCOPE_PR\",\"PATCH_MODE_MANUAL\"]");
            Assert.IsFalse(serialized.Contains("ApplicationTags", StringComparison.OrdinalIgnoreCase),
                "Serialized ServerApiModel must never contain ApplicationTags.");
        }

        [TestMethod]
        public async Task Put_RenameUnlinkedServer_WithoutAdminOrPowerUserRole_Returns403_AndProbeRejectsTarget()
        {
            var existingServer = new ServerApiModel
            {
                ServerId = 205,
                Name = "LEGIT01",
                EnvironmentNames = new List<string>()
            };
            var renameRequest = new ServerApiModel
            {
                ServerId = 205,
                Name = "attacker.internal",
                EnvironmentNames = new List<string>()
            };

            _serversPersistentSource.GetEnvironmentNamesForServerId(205)
                .Returns(new List<string>());
            _serversPersistentSource.GetServer("attacker.internal", _user)
                .Returns((ServerApiModel?)null);
            _serversPersistentSource.GetServer(205, _user)
                .Returns(existingServer);

            var putResult = _controller.Put(205, renameRequest);
            var forbidden = Assert.IsInstanceOfType<ObjectResult>(putResult);
            Assert.AreEqual(StatusCodes.Status403Forbidden, forbidden.StatusCode);
            _serversPersistentSource.DidNotReceive().UpdateServer(Arg.Any<int>(), Arg.Any<ServerApiModel>(), Arg.Any<ClaimsPrincipal>());

            var probeResult = await _controller.GetServerOperatingFromTarget("attacker.internal", CancellationToken.None);
            Assert.IsInstanceOfType<NotFoundObjectResult>(probeResult);
            await _windowsWorkerClient.DidNotReceive()
                .GetServerOperatingSystemAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly System.Net.HttpStatusCode _statusCode;
            private readonly string _body;

            public StubHttpHandler(System.Net.HttpStatusCode statusCode, string body)
            {
                _statusCode = statusCode;
                _body = body;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                return new HttpResponseMessage(_statusCode)
                {
                    Content = new StringContent(_body, System.Text.Encoding.UTF8, "application/json")
                };
            }
        }
    }
}
