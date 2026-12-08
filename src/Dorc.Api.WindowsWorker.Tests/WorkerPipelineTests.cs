using System.Net;
using Dorc.Api.WindowsWorker.Authentication;
using Microsoft.AspNetCore.Hosting;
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
        private static WebApplicationFactory<Program> CreateFactory(string? sharedKey)
        {
            return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                    services.AddControllers().AddApplicationPart(typeof(TestProbeController).Assembly);
                });
            });
        }

        [TestMethod]
        public async Task Health_AllowsAnonymousAccess()
        {
            await using var factory = CreateFactory("super-secret-worker-key");
            using var client = factory.CreateClient();

            var response = await client.GetAsync("/health");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_MissingKey_Returns401()
        {
            await using var factory = CreateFactory("super-secret-worker-key");
            using var client = factory.CreateClient();

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_WrongKey_Returns401()
        {
            await using var factory = CreateFactory("super-secret-worker-key");
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, "wrong-key");

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_WhitespaceConfiguredKey_Returns401()
        {
            await using var factory = CreateFactory("   ");
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, "   ");

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [TestMethod]
        public async Task ProtectedController_ValidKey_Returns200()
        {
            await using var factory = CreateFactory("super-secret-worker-key");
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(WorkerKeyAuthenticationOptions.HeaderName, "super-secret-worker-key");

            var response = await client.GetAsync("/api/_test-probe");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("pong", await response.Content.ReadAsStringAsync());
        }
    }
}
