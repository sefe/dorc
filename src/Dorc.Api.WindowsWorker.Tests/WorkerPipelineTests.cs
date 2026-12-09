using System.Net;
using System.Text;
using Dorc.Api.WindowsWorker.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dorc.Api.WindowsWorker.Tests
{
    [ApiController]
    [Route("api/_test-probe")]
    public class TestProbeController : ControllerBase
    {
        [HttpGet]
        public IActionResult Ping() => Ok("pong");
    }

    [TestClass]
    public class WorkerPipelineTests
    {
        private const string ValidSharedKey = "super-secret-worker-key";

        [TestMethod]
        public async Task RealKestrel_IgnoresKestrelEndpointsConfig_AndBindsLoopbackOnly()
        {
            await using var app = Program.BuildWorkerApp(new[]
            {
                "--WindowsWorker:Port=0",
                "--Kestrel:Endpoints:Public:Url=http://0.0.0.0:5099",
                "--http_ports=5099",
                "--preferHostingUrls=true"
            });

            await app.StartAsync();
            try
            {
                var addresses = app.Services
                    .GetRequiredService<IServer>()
                    .Features
                    .Get<IServerAddressesFeature>()!
                    .Addresses;

                Assert.AreEqual(1, addresses.Count, $"Expected a single loopback listener, got: {string.Join(", ", addresses)}");
                var boundUri = new Uri(addresses.Single());
                Assert.AreEqual("127.0.0.1", boundUri.Host);
            }
            finally
            {
                await app.StopAsync();
            }
        }

        [TestMethod]
        public async Task Health_AllowsAnonymousAccess()
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = ValidSharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();

            var response = await client.GetAsync("/health");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_MissingKey_Returns401()
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = ValidSharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_WrongKey_Returns401()
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = ValidSharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, "wrong-key");

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_SameLengthWrongKey_Returns401()
        {
            var sameLengthWrongKey = ValidSharedKey[..^1] + "z";
            Assert.AreEqual(Encoding.UTF8.GetByteCount(ValidSharedKey), Encoding.UTF8.GetByteCount(sameLengthWrongKey));

            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = ValidSharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, sameLengthWrongKey);

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_WhitespaceConfiguredKey_Returns401()
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = "   "
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, "   ");

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_ValidKey_Returns200()
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["WindowsWorker:SharedKey"] = ValidSharedKey
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, ValidSharedKey);

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("pong", await response.Content.ReadAsStringAsync());
        }
    }
}
