using Dorc.Api.Controllers;
using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Core.Models;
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
    public class RequestControllerGetBuildsTests
    {
        private IDeployableArtefactResolver _artefactResolver = null!;
        private RequestController _controller = null!;

        [TestInitialize]
        public void Setup()
        {
            _artefactResolver = Substitute.For<IDeployableArtefactResolver>();
            var directorySearcherFactory = Substitute.For<IDirectorySearcherFactory>();
            directorySearcherFactory.GetEntraSearcher().Returns(Substitute.For<IActiveDirectorySearcher>());

            _controller = new RequestController(
                Substitute.For<IRequestService>(),
                Substitute.For<ISecurityPrivilegesChecker>(),
                Substitute.For<ILogger<RequestController>>(),
                _artefactResolver,
                Substitute.For<IRequestsPersistentSource>(),
                Substitute.For<IProjectsPersistentSource>(),
                Substitute.For<IClaimsPrincipalReader>(),
                Substitute.For<IDeploymentEventsPublisher>(),
                Substitute.For<IConfigurationSettings>(),
                Substitute.For<IEnvironmentsPersistentSource>(),
                directorySearcherFactory,
                Substitute.For<IDeploymentLogService>());
        }

        [TestMethod]
        public async Task GetBuilds_ForwardsCancellationTokenAndReturnsOk()
        {
            using var cts = new CancellationTokenSource();
            _artefactResolver.GetBuildsAsync(1, "Dev", "DefA", cts.Token)
                .Returns(new List<DeployableArtefact>
                {
                    new DeployableArtefact { Id = "100", Name = "Build 100" }
                });

            var result = await _controller.GetBuilds(1, "Dev", "DefA", cts.Token);

            if (result is not OkObjectResult ok)
            {
                Assert.Fail($"Expected OkObjectResult but got {result?.GetType().Name ?? "null"}");
                return;
            }
            if (ok.Value is not List<DeployArtefactDto> dtos)
            {
                Assert.Fail($"Expected List<DeployArtefactDto> but got {ok.Value?.GetType().Name ?? "null"}");
                return;
            }
            Assert.AreEqual(1, dtos.Count);
            Assert.AreEqual("Build 100", dtos[0].Name);
            await _artefactResolver.Received(1).GetBuildsAsync(1, "Dev", "DefA", cts.Token);
        }

        [TestMethod]
        public async Task GetBuilds_WhenClientCancels_RethrowsOperationCanceledExceptionInsteadOfReturning500()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            _artefactResolver.GetBuildsAsync(1, "Dev", "DefA", cts.Token)
                .Returns<Task<IEnumerable<DeployableArtefact>>>(_ =>
                    Task.FromCanceled<IEnumerable<DeployableArtefact>>(cts.Token));

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
                _controller.GetBuilds(1, "Dev", "DefA", cts.Token));
        }

        [TestMethod]
        public async Task GetBuilds_WhenInternalOperationCanceledExceptionOccurs_Returns500()
        {
            using var cts = new CancellationTokenSource();
            _artefactResolver.GetBuildsAsync(1, "Dev", "DefA", cts.Token)
                .Returns<Task<IEnumerable<DeployableArtefact>>>(_ =>
                    Task.FromException<IEnumerable<DeployableArtefact>>(new TaskCanceledException("Upstream HTTP timeout")));

            var result = await _controller.GetBuilds(1, "Dev", "DefA", cts.Token);

            if (result is not ObjectResult statusResult)
            {
                Assert.Fail($"Expected ObjectResult but got {result?.GetType().Name ?? "null"}");
                return;
            }
            Assert.AreEqual(StatusCodes.Status500InternalServerError, statusResult.StatusCode);
        }
    }
}
