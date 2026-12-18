using Dorc.Core.AzureDevOpsServer;
using Dorc.Core.BuildServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Org.OpenAPITools.Model;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class BuildServerCancellationTests
    {
        private sealed class CapturingCancellationHandler : HttpMessageHandler
        {
            public CancellationToken LastToken { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                LastToken = cancellationToken;
                cancellationToken.ThrowIfCancellationRequested();
                await Task.CompletedTask;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"workflows\":[]}")
                };
            }
        }

        [TestMethod]
        public async Task AzureDevOps_GetBuildsAsync_PropagatesCancellationTokenToDefinitionsAndBuilds()
        {
            var webClient = Substitute.For<IAzureDevOpsServerWebClient>();
            using var cts = new CancellationTokenSource();
            var token = cts.Token;

            var defRef = new BuildDefinitionReference
            {
                Id = 10,
                Name = "MyDef",
                Project = new TeamProjectReference { Name = "MyProject" }
            };

            webClient.GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token)
                .Returns(new List<BuildDefinitionReference> { defRef });
            webClient.GetBuildsFromDefinitionsAsync(
                    "https://dev.azure.com/org",
                    Arg.Any<List<BuildDefinitionReference>>(),
                    Arg.Any<int>(),
                    token)
                .Returns(new List<Build>
                {
                    new Build
                    {
                        Id = 42,
                        BuildNumber = "1.0.42",
                        Url = "https://dev.azure.com/org/build/42",
                        Status = Build.StatusEnum.Completed,
                        Result = Build.ResultEnum.Succeeded,
                        KeepForever = false
                    }
                });

            var sut = new AzureDevOpsBuildServerClient(NullLoggerFactory.Instance, _ => webClient);

            var result = (await sut.GetBuildsAsync(
                "https://dev.azure.com/org",
                "MyProject",
                ".*",
                "MyProject; MyDef",
                filterPinnedOnly: false,
                cancellationToken: token)).ToList();

            Assert.HasCount(1, result);
            Assert.AreEqual("1.0.42", result[0].Name);
            await webClient.Received(1).GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token);
            await webClient.Received(1).GetBuildsFromDefinitionsAsync(
                "https://dev.azure.com/org",
                Arg.Any<List<BuildDefinitionReference>>(),
                Arg.Any<int>(),
                token);
        }

        [TestMethod]
        public async Task AzureDevOps_GetBuildsAsync_WhenDefinitionsFetchCancelled_ThrowsOperationCanceledException()
        {
            var webClient = Substitute.For<IAzureDevOpsServerWebClient>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            webClient.GetBuildDefinitionsForProjectsAsync(
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    cts.Token)
                .Returns<Task<List<BuildDefinitionReference>>>(_ => Task.FromCanceled<List<BuildDefinitionReference>>(cts.Token));

            var sut = new AzureDevOpsBuildServerClient(NullLoggerFactory.Instance, _ => webClient);

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => sut.GetBuildsAsync(
                "https://dev.azure.com/org",
                "MyProject",
                ".*",
                "MyProject; MyDef",
                filterPinnedOnly: false,
                cancellationToken: cts.Token));
        }

        [TestMethod]
        public async Task AzureDevOps_GetBuildArtifactDownloadUrlAsync_PropagatesCancellationToken()
        {
            var webClient = Substitute.For<IAzureDevOpsServerWebClient>();
            using var cts = new CancellationTokenSource();
            var token = cts.Token;

            var defRef = new BuildDefinitionReference
            {
                Id = 10,
                Name = "MyDef",
                Project = new TeamProjectReference { Name = "MyProject" }
            };

            webClient.GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token)
                .Returns(new List<BuildDefinitionReference> { defRef });
            webClient.GetBuildsFromDefinitionsAsync(
                    "https://dev.azure.com/org",
                    Arg.Any<List<BuildDefinitionReference>>(),
                    Arg.Any<int>(),
                    token)
                .Returns(new List<Build>
                {
                    new Build
                    {
                        Id = 42,
                        BuildNumber = "1.0.42",
                        Url = "https://dev.azure.com/org/build/42",
                        Uri = "vstfs:///Build/Build/42",
                        Project = new TeamProjectReference { Name = "MyProject" }
                    }
                });
            webClient.GetBuildArtifacts("https://dev.azure.com/org", "MyProject", 42)
                .Returns(new List<BuildArtifact>
                {
                    new BuildArtifact
                    {
                        Name = "drop",
                        Resource = new ArtifactResource { DownloadUrl = "https://download/drop.zip" }
                    }
                });

            var sut = new AzureDevOpsBuildServerClient(NullLoggerFactory.Instance, _ => webClient);

            var url = await sut.GetBuildArtifactDownloadUrlAsync(
                "https://dev.azure.com/org",
                "MyProject",
                ".*",
                "MyProject; MyDef",
                "vstfs:///Build/Build/42",
                cancellationToken: token);

            Assert.AreEqual("https://download/drop.zip", url);
            await webClient.Received(1).GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token);
            await webClient.Received(1).GetBuildsFromDefinitionsAsync(
                "https://dev.azure.com/org",
                Arg.Any<List<BuildDefinitionReference>>(),
                Arg.Any<int>(),
                token);
        }

        [TestMethod]
        public async Task AzureDevOps_ValidateBuildAsync_PropagatesCancellationToken()
        {
            var webClient = Substitute.For<IAzureDevOpsServerWebClient>();
            using var cts = new CancellationTokenSource();
            var token = cts.Token;

            var defRef = new BuildDefinitionReference
            {
                Id = 10,
                Name = "MyDef",
                Project = new TeamProjectReference { Name = "MyProject" }
            };

            webClient.GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token)
                .Returns(new List<BuildDefinitionReference> { defRef });
            webClient.GetBuildsFromBuildNumberAsync(
                    "https://dev.azure.com/org",
                    "1.0.42",
                    "MyProject",
                    Arg.Any<int>(),
                    token)
                .Returns(new List<Build>
                {
                    new Build
                    {
                        Id = 42,
                        BuildNumber = "1.0.42",
                        Uri = "vstfs:///Build/Build/42",
                        Project = new TeamProjectReference { Name = "MyProject" },
                        Definition = new DefinitionReference { Name = "MyDef" }
                    }
                });

            var sut = new AzureDevOpsBuildServerClient(NullLoggerFactory.Instance, _ => webClient);

            var buildInfo = await sut.ValidateBuildAsync(
                "https://dev.azure.com/org",
                "MyProject",
                ".*",
                "1.0.42",
                "1.0.42",
                "vstfs:///Build/Build/42",
                pinnedOnly: false,
                cancellationToken: token);

            Assert.IsNotNull(buildInfo);
            Assert.AreEqual(42, buildInfo.BuildId);
            await webClient.Received(1).GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token);
            await webClient.Received(1).GetBuildsFromBuildNumberAsync(
                "https://dev.azure.com/org",
                "1.0.42",
                "MyProject",
                Arg.Any<int>(),
                token);
        }

        [TestMethod]
        public async Task AzureDevOps_ValidateBuildAsync_WithDefinitionText_PropagatesCancellationToken()
        {
            var webClient = Substitute.For<IAzureDevOpsServerWebClient>();
            using var cts = new CancellationTokenSource();
            var token = cts.Token;

            var defRef = new BuildDefinitionReference
            {
                Id = 10,
                Name = "MyDef",
                Project = new TeamProjectReference { Name = "MyProject" }
            };

            webClient.GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token)
                .Returns(new List<BuildDefinitionReference> { defRef });
            webClient.GetBuildsFromDefinitionsAsync(
                    "https://dev.azure.com/org",
                    Arg.Any<List<BuildDefinitionReference>>(),
                    Arg.Any<int>(),
                    token)
                .Returns(new List<Build>
                {
                    new Build
                    {
                        Id = 42,
                        BuildNumber = "1.0.42",
                        Url = "https://dev.azure.com/org/build/42",
                        Uri = "vstfs:///Build/Build/42",
                        Project = new TeamProjectReference { Name = "MyProject" },
                        Definition = new DefinitionReference { Name = "MyDef" }
                    }
                });

            var sut = new AzureDevOpsBuildServerClient(NullLoggerFactory.Instance, _ => webClient);

            var buildInfo = await sut.ValidateBuildAsync(
                "https://dev.azure.com/org",
                "MyProject",
                ".*",
                "MyProject; MyDef",
                "1.0.42",
                "vstfs:///Build/Build/42",
                pinnedOnly: false,
                cancellationToken: token);

            Assert.IsNotNull(buildInfo);
            Assert.AreEqual(42, buildInfo.BuildId);
            await webClient.Received(1).GetBuildDefinitionsForProjectsAsync("https://dev.azure.com/org", "MyProject", ".*", token);
            await webClient.Received(1).GetBuildsFromDefinitionsAsync(
                "https://dev.azure.com/org",
                Arg.Any<List<BuildDefinitionReference>>(),
                Arg.Any<int>(),
                token);
        }

        [TestMethod]
        public async Task GitHubActions_GetBuildsAsync_WhenCancelled_PropagatesTokenAndThrowsOperationCanceledException()
        {
            using var handler = new CapturingCancellationHandler();
            using var httpClient = new HttpClient(handler);
            var httpClientFactory = Substitute.For<IHttpClientFactory>();
            httpClientFactory.CreateClient(Arg.Any<string>()).Returns(httpClient);

            var hostValidator = Substitute.For<IGitHubHostValidator>();
            hostValidator.GetApiBase(Arg.Any<string>()).Returns("https://api.github.com");

            var configuration = Substitute.For<IConfiguration>();
            var section = Substitute.For<IConfigurationSection>();
            configuration.GetSection("AppSettings").Returns(section);

            var sut = new GitHubActionsBuildServerClient(
                NullLogger<GitHubActionsBuildServerClient>.Instance,
                configuration,
                httpClientFactory,
                hostValidator);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAsync<OperationCanceledException>(() => sut.GetBuildsAsync(
                "https://api.github.com/repos/owner/repo",
                "build.yml",
                ".*",
                "CI",
                filterPinnedOnly: false,
                cancellationToken: cts.Token));

            Assert.IsTrue(handler.LastToken.IsCancellationRequested);
        }
    }
}
