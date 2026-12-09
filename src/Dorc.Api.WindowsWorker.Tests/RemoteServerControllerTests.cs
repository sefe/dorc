using System.Net;
using System.Text.Json;
using Dorc.Api.WindowsWorker.Authentication;
using Dorc.Api.WindowsWorker.Controllers;
using Dorc.Api.WindowsWorker.Services;
using Dorc.ApiModel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dorc.Api.WindowsWorker.Tests
{
    [TestClass]
    public class RemoteServerControllerTests
    {
        [TestMethod]
        public void OperatingSystem_ResponseMatchesPreSplitFixture()
        {
            var fixture = LoadFixture();
            var mapped = RemoteRegistryOperatingSystemReader.MapValues(
                fixture.Registry.ProductName,
                fixture.Registry.CurrentVersion);
            var controller = new RemoteServerController(
                new CannedReader(mapped),
                NullLogger<RemoteServerController>.Instance);

            var result = controller.GetOperatingSystem(fixture.Request.ServerName);

            var ok = Assert.IsInstanceOfType<OkObjectResult>(result.Result);
            var body = Assert.IsInstanceOfType<ServerOperatingSystemApiModel>(ok.Value);
            Assert.AreEqual(fixture.Response.ProductName, body.ProductName);
            Assert.AreEqual(fixture.Response.CurrentVersion, body.CurrentVersion);
        }

        [TestMethod]
        public void OperatingSystem_MissingRegistryKeyPreservesPreSplit400()
        {
            var controller = new RemoteServerController(
                new CannedReader(null),
                NullLogger<RemoteServerController>.Instance);

            var result = controller.GetOperatingSystem("SERVER01");

            Assert.IsInstanceOfType<BadRequestObjectResult>(result.Result);
        }

        [TestMethod]
        public void OperatingSystem_InvalidServerNameDoesNotReachRegistryReader()
        {
            var reader = new CannedReader(new ServerOperatingSystemApiModel());
            var controller = new RemoteServerController(
                reader,
                NullLogger<RemoteServerController>.Instance);

            var result = controller.GetOperatingSystem(@"\\attacker\share");

            Assert.IsInstanceOfType<BadRequestObjectResult>(result.Result);
            Assert.AreEqual(0, reader.ReadCount);
        }

        [TestMethod]
        public async Task OperatingSystem_HttpRoute_ReturnsFixtureJsonPayload()
        {
            const string sharedKey = "parity-test-worker-key";
            var fixture = LoadFixture();
            var mapped = RemoteRegistryOperatingSystemReader.MapValues(
                fixture.Registry.ProductName,
                fixture.Registry.CurrentVersion);

            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = sharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<IRemoteServerOperatingSystemReader>(new CannedReader(mapped)));
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, sharedKey);

            var response = await client.GetAsync($"/remote-server/operating-system?serverName={Uri.EscapeDataString(fixture.Request.ServerName)}");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.AreEqual(fixture.Response.ProductName, doc.RootElement.GetProperty("productName").GetString());
            Assert.AreEqual(fixture.Response.CurrentVersion, doc.RootElement.GetProperty("currentVersion").GetString());
        }

        [TestMethod]
        public async Task OperatingSystem_HttpRoute_MissingRegistryKey_Returns400ErrorEnvelope()
        {
            const string sharedKey = "parity-test-worker-key";

            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = sharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.Replace(ServiceDescriptor.Singleton<IRemoteServerOperatingSystemReader>(new CannedReader(null)));
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, sharedKey);

            var response = await client.GetAsync("/remote-server/operating-system?serverName=SERVER01");

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.IsFalse(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
        }

        private static RegistryFixture LoadFixture()
        {
            var path = Path.Join(AppContext.BaseDirectory, "Fixtures", "registry-operating-system.json");
            return JsonSerializer.Deserialize<RegistryFixture>(
                       File.ReadAllText(path),
                       new JsonSerializerOptions(JsonSerializerDefaults.Web))
                   ?? throw new InvalidOperationException("Registry parity fixture is invalid.");
        }

        private sealed class CannedReader : IRemoteServerOperatingSystemReader
        {
            private readonly ServerOperatingSystemApiModel? _result;
            public int ReadCount { get; private set; }

            public CannedReader(ServerOperatingSystemApiModel? result)
            {
                _result = result;
            }

            public ServerOperatingSystemApiModel? Read(string serverName)
            {
                ReadCount++;
                return _result;
            }
        }

        private sealed class RegistryFixture
        {
            public required RegistryRequest Request { get; init; }
            public required RegistryValues Registry { get; init; }
            public required RegistryResponse Response { get; init; }
        }

        private sealed class RegistryRequest
        {
            public required string ServerName { get; init; }
        }

        private sealed class RegistryValues
        {
            public required string ProductName { get; init; }
            public required string CurrentVersion { get; init; }
        }

        private sealed class RegistryResponse
        {
            public required string ProductName { get; init; }
            public required string CurrentVersion { get; init; }
        }
    }
}
