using Dorc.ApiModel;
using Dorc.Core.BuildServer;
using Dorc.Core.Models;
using Dorc.PersistentData.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class DeployableArtefactResolverTests
    {
        private ILoggerFactory _loggerFactory = null!;
        private IProjectsPersistentSource _projectsPds = null!;
        private IComponentsPersistentSource _componentsPds = null!;
        private IEnvironmentsPersistentSource _environmentsPds = null!;
        private IBuildServerClientFactory _buildServerClientFactory = null!;
        private IBuildServerClient _mockBuildClient = null!;
        private ISourceHostAllowList _sourceHosts = null!;

        [TestInitialize]
        public void Setup()
        {
            _loggerFactory = Substitute.For<ILoggerFactory>();
            _loggerFactory.CreateLogger(Arg.Any<string>()).Returns(Substitute.For<ILogger>());
            _projectsPds = Substitute.For<IProjectsPersistentSource>();
            _componentsPds = Substitute.For<IComponentsPersistentSource>();
            _environmentsPds = Substitute.For<IEnvironmentsPersistentSource>();
            _buildServerClientFactory = Substitute.For<IBuildServerClientFactory>();
            _mockBuildClient = Substitute.For<IBuildServerClient>();
            _buildServerClientFactory.Create(Arg.Any<SourceControlType>()).Returns(_mockBuildClient);
            _sourceHosts = BuildAllowList();
        }

        private DeployableArtefactResolver CreateSut(ISourceHostAllowList? sourceHosts = null)
        {
            return new DeployableArtefactResolver(_loggerFactory, _projectsPds, _componentsPds,
                _environmentsPds, _buildServerClientFactory, sourceHosts ?? _sourceHosts);
        }

        private static ISourceHostAllowList BuildAllowList(params string[] artefactHosts)
        {
            var entries = new Dictionary<string, string?>();
            for (var i = 0; i < artefactHosts.Length; i++)
            {
                entries[$"{SourceHostAllowList.ArtefactHostsSetting}:{i}"] = artefactHosts[i];
            }

            return new SourceHostAllowList(new ConfigurationBuilder().AddInMemoryCollection(entries).Build());
        }

        // --- GetBuildDefinitions ---

        [TestMethod]
        public void GetBuildDefinitions_NullProject_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = sut.GetBuildDefinitions(null);
            Assert.IsFalse(result.Any());
        }

        [TestMethod]
        public void GetBuildDefinitions_FileShareProject_ReturnsNotCiCdMessage()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "file://some/path",
                SourceControlType = SourceControlType.AzureDevOps
            };

            var sut = CreateSut();
            var result = sut.GetBuildDefinitions(project).ToList();

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("Not a CI/CD Server Project", result[0].Name);
        }

        [TestMethod]
        public void GetBuildDefinitions_HttpProject_AzureDevOps_DelegatesToFactory()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "https://dev.azure.com/org",
                ArtefactsSubPaths = "MyProject",
                ArtefactsBuildRegex = ".*",
                SourceControlType = SourceControlType.AzureDevOps
            };

            _mockBuildClient.GetDefinitions(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns(new List<DeployableArtefact> { new() { Id = "1", Name = "Build1" } });

            var sut = CreateSut();
            var result = sut.GetBuildDefinitions(project).ToList();

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("Build1", result[0].Name);
            _buildServerClientFactory.Received(1).Create(SourceControlType.AzureDevOps);
        }

        [TestMethod]
        public void GetBuildDefinitions_HttpProject_GitHub_DelegatesToFactory()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "https://api.github.com/repos/owner/repo",
                ArtefactsSubPaths = "build.yml",
                ArtefactsBuildRegex = ".*",
                SourceControlType = SourceControlType.GitHub
            };

            _mockBuildClient.GetDefinitions(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns(new List<DeployableArtefact> { new() { Id = "42", Name = "CI Workflow" } });

            var sut = CreateSut();
            var result = sut.GetBuildDefinitions(project).ToList();

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("CI Workflow", result[0].Name);
            _buildServerClientFactory.Received(1).Create(SourceControlType.GitHub);
        }

        // --- GetBuildsAsync ---

        [TestMethod]
        public async Task GetBuildsAsync_NullProjectId_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = await sut.GetBuildsAsync(null, "env", "def");
            Assert.IsFalse(result.Any());
        }

        [TestMethod]
        public async Task GetBuildsAsync_EmptyDefinitionName_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = await sut.GetBuildsAsync(1, "env", "");
            Assert.IsFalse(result.Any());
        }

        [TestMethod]
        public async Task GetBuildsAsync_HttpProject_DelegatesToBuildClient()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "https://dev.azure.com/org",
                ArtefactsSubPaths = "MyProject",
                ArtefactsBuildRegex = ".*",
                SourceControlType = SourceControlType.AzureDevOps
            };
            _projectsPds.GetProject(1).Returns(project);
            _environmentsPds.EnvironmentIsProd("dev").Returns(false);
            _environmentsPds.EnvironmentIsSecure("dev").Returns(false);

            _mockBuildClient.GetBuildsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string>(), false)
                .Returns(new List<DeployableArtefact>
                {
                    new() { Id = "1", Name = "Build 1", Date = DateTime.Now },
                    new() { Id = "2", Name = "Build 2", Date = DateTime.Now.AddHours(-1) }
                });

            var sut = CreateSut();
            var result = (await sut.GetBuildsAsync(1, "dev", "MyProject; MyDef")).ToList();

            Assert.AreEqual(2, result.Count);
            _buildServerClientFactory.Received(1).Create(SourceControlType.AzureDevOps);
        }

        [TestMethod]
        public async Task GetBuildsAsync_ProdEnvironment_PassesPinnedTrue()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "https://dev.azure.com/org",
                ArtefactsSubPaths = "MyProject",
                ArtefactsBuildRegex = ".*",
                SourceControlType = SourceControlType.AzureDevOps
            };
            _projectsPds.GetProject(1).Returns(project);
            _environmentsPds.EnvironmentIsProd("prod").Returns(true);

            _mockBuildClient.GetBuildsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string>(), true)
                .Returns(new List<DeployableArtefact>());

            var sut = CreateSut();
            await sut.GetBuildsAsync(1, "prod", "MyProject; MyDef");

            await _mockBuildClient.Received(1).GetBuildsAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), true);
        }

        [TestMethod]
        public async Task GetBuildsAsync_GitHubProject_DelegatesToGitHubClient()
        {
            var project = new ProjectApiModel
            {
                ArtefactsUrl = "https://api.github.com/repos/owner/repo",
                ArtefactsSubPaths = "build.yml",
                ArtefactsBuildRegex = ".*",
                SourceControlType = SourceControlType.GitHub
            };
            _projectsPds.GetProject(1).Returns(project);
            _environmentsPds.EnvironmentIsProd("dev").Returns(false);
            _environmentsPds.EnvironmentIsSecure("dev").Returns(false);

            _mockBuildClient.GetBuildsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string>(), false)
                .Returns(new List<DeployableArtefact> { new() { Id = "100", Name = "Run #1" } });

            var sut = CreateSut();
            var result = (await sut.GetBuildsAsync(1, "dev", "CI Build")).ToList();

            Assert.AreEqual(1, result.Count);
            _buildServerClientFactory.Received(1).Create(SourceControlType.GitHub);
        }

        [TestMethod]
        public async Task GetBuildsAsync_FileShareProjectWithMultipleRoots_EnumeratesAllRootsAndOrdersByDate()
        {
            var root1 = Path.Join(Path.GetTempPath(), $"dorc_builds_r1_{Guid.NewGuid():N}");
            var root2 = Path.Join(Path.GetTempPath(), $"dorc_builds_r2_{Guid.NewGuid():N}");
            var buildA = Path.Join(root1, "Build_A");
            var buildB = Path.Join(root2, "Build_B");
            Directory.CreateDirectory(buildA);
            Directory.CreateDirectory(buildB);

            try
            {
                Directory.SetLastWriteTimeUtc(buildA, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                Directory.SetLastWriteTimeUtc(buildB, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

                var project = new ProjectApiModel
                {
                    ProjectId = 1,
                    ProjectName = "MultiRootShareProject",
                    ArtefactsUrl = $"{new Uri(root1).AbsoluteUri};{new Uri(root2).AbsoluteUri}",
                    SourceControlType = SourceControlType.FileShare
                };
                _projectsPds.GetProject(1).Returns(project);

                var sut = CreateSut();
                var result = (await sut.GetBuildsAsync(1, "dev", "Not a CI/CD Server Project")).ToList();

                Assert.AreEqual(2, result.Count);
                Assert.AreEqual("Build_B", result[0].Name);
                Assert.AreEqual("Build_A", result[1].Name);
            }
            finally
            {
                if (Directory.Exists(root1)) Directory.Delete(root1, recursive: true);
                if (Directory.Exists(root2)) Directory.Delete(root2, recursive: true);
            }
        }

        [TestMethod]
        public async Task GetBuildsAsync_FileShareProjectInvalidRoot_LogsAndRethrows()
        {
            var missingRoot = Path.Join(Path.GetTempPath(), $"dorc_missing_root_{Guid.NewGuid():N}");
            var project = new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "MissingRootShareProject",
                ArtefactsUrl = new Uri(missingRoot).AbsoluteUri,
                SourceControlType = SourceControlType.FileShare
            };
            _projectsPds.GetProject(1).Returns(project);

            var sut = CreateSut();
            await Assert.ThrowsExactlyAsync<DirectoryNotFoundException>(() =>
                sut.GetBuildsAsync(1, "dev", "Not a CI/CD Server Project"));
        }

        // --- GetComponents ---

        [TestMethod]
        public void GetComponents_NullProjectId_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = sut.GetComponents(null);
            Assert.IsFalse(result.Any());
        }

        [TestMethod]
        public void GetComponents_WithParentId_NullProjectId_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = sut.GetComponents(null, 1);
            Assert.IsFalse(result.Any());
        }

        [TestMethod]
        public void GetComponents_ValidProject_ReturnsComponents()
        {
            _projectsPds.GetComponentsForProject(1).Returns(new List<ComponentApiModel>
            {
                new() { ComponentId = 10, ComponentName = "CompA", ParentId = 0, ScriptPath = "s.ps1", IsEnabled = true, Children = new List<ComponentApiModel>() },
                new() { ComponentId = 20, ComponentName = "CompB", ParentId = 0, ScriptPath = "s2.ps1", IsEnabled = false, Children = new List<ComponentApiModel>() }
            });

            var sut = CreateSut();
            var result = sut.GetComponents(1).ToList();

            Assert.AreEqual(2, result.Count);
            Assert.AreEqual("CompA", result[0].Name);
            Assert.IsTrue(result[0].IsEnabled);
            Assert.AreEqual("CompB", result[1].Name);
            Assert.IsFalse(result[1].IsEnabled);
        }

        [TestMethod]
        public void GetComponents_WithParentId_PreservesIsEnabled()
        {
            _projectsPds.GetComponentsForProject(1).Returns(new List<ComponentApiModel>
            {
                new() { ComponentId = 10, ComponentName = "Parent", ParentId = 0, IsEnabled = true, Children = new List<ComponentApiModel>() },
                new() { ComponentId = 11, ComponentName = "EnabledChild", ParentId = 10, IsEnabled = true, Children = new List<ComponentApiModel>() },
                new() { ComponentId = 12, ComponentName = "DisabledChild", ParentId = 10, IsEnabled = false, Children = new List<ComponentApiModel>() }
            });

            var sut = CreateSut();
            var result = sut.GetComponents(1, 10).ToList();

            Assert.AreEqual(2, result.Count);
            Assert.AreEqual("DisabledChild", result[0].Name);
            Assert.IsFalse(result[0].IsEnabled);
            Assert.AreEqual("EnabledChild", result[1].Name);
            Assert.IsTrue(result[1].IsEnabled);
        }

        // --- GetBundleComponentsAsync ---

        [TestMethod]
        public async Task GetBundleComponentsAsync_NonBundleBuild_ReturnsEmpty()
        {
            var sut = CreateSut();
            var result = await sut.GetBundleComponentsAsync(1, "ETRMs; StandardBuild", "https://dev.azure.com/org/proj/_apis/build/Builds/100");
            Assert.AreEqual(0, result.Count);
        }

        [TestMethod]
        public async Task GetBundleComponentsAsync_ValidBundle_ReturnsValidatedComponents()
        {
            var project = new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "SampleProject",
                ArtefactsUrl = "https://dev.azure.com/org",
                SourceControlType = SourceControlType.AzureDevOps
            };
            _projectsPds.GetProject(1).Returns(project);
            _projectsPds.GetComponentsForProject(1).Returns(new List<ComponentApiModel>
            {
                new() { ComponentId = 10, ComponentName = "ComponentA" },
                new() { ComponentId = 20, ComponentName = "ComponentB" }
            });

            _mockBuildClient.GetBuildArtifactDownloadUrlAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns("https://dev.azure.com/org/proj/_apis/build/builds/100/artifacts?artifactName=drop");

            _mockBuildClient.TryReadArtifactFileTextAsync(
                project.ArtefactsUrl,
                Arg.Any<string>(),
                "bundle.json")
                .Returns(@"{
                    ""items"": [
                        { ""BuildDefinition"": ""DefA"", ""Component"": ""ComponentA"", ""Build"": ""Build_1"" },
                        { ""BuildDefinition"": ""DefB"", ""Component"": ""ComponentB"", ""Build"": ""Build_2"" }
                    ]
                }");

            var sut = CreateSut();
            var result = await sut.GetBundleComponentsAsync(
                1,
                "Folder; SampleApp.Bundle",
                "https://dev.azure.com/org/proj/_apis/build/Builds/100");

            CollectionAssert.AreEqual(new[] { "ComponentA", "ComponentB" }, result.ToArray());
        }

        [TestMethod]
        public async Task GetBundleComponentsAsync_MissingProjectComponent_ThrowsInvalidOperationException()
        {
            var project = new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "SampleProject",
                ArtefactsUrl = "https://dev.azure.com/org",
                SourceControlType = SourceControlType.AzureDevOps
            };
            _projectsPds.GetProject(1).Returns(project);
            _projectsPds.GetComponentsForProject(1).Returns(new List<ComponentApiModel>
            {
                new() { ComponentId = 10, ComponentName = "ComponentA" }
            });

            _mockBuildClient.GetBuildArtifactDownloadUrlAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>())
                .Returns("https://dev.azure.com/org/proj/_apis/build/builds/100/artifacts?artifactName=drop");

            _mockBuildClient.TryReadArtifactFileTextAsync(
                project.ArtefactsUrl,
                Arg.Any<string>(),
                "bundle.json")
                .Returns(@"{
                    ""items"": [
                        { ""BuildDefinition"": ""DefA"", ""Component"": ""ComponentA"", ""Build"": ""Build_1"" },
                        { ""BuildDefinition"": ""DefB"", ""Component"": ""UnknownComp"", ""Build"": ""Build_2"" }
                    ]
                }");

            var sut = CreateSut();
            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                sut.GetBundleComponentsAsync(
                    1,
                    "Folder; SampleApp.Bundle",
                    "https://dev.azure.com/org/proj/_apis/build/Builds/100"));

            StringAssert.Contains(ex.Message, "UnknownComp");
        }

        [TestMethod]
        [DataRow(@"\\attacker.corp\drops")]
        [DataRow(@"\\?\UNC\attacker.corp\drops")]
        [DataRow(@"\\attacker.corp@SSL@443\DavWWWRoot\drops")]
        public async Task GetBuildsAsync_RemoteUncFileShareFailsClosedWhenAllowListUnconfiguredOrDisallowed(string artefactsUrl)
        {
            _projectsPds.GetProject(1).Returns(new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "UncProj",
                ArtefactsUrl = artefactsUrl,
                SourceControlType = SourceControlType.FileShare
            });

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                CreateSut(BuildAllowList()).GetBuildsAsync(1, "dev", "any"));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                CreateSut(BuildAllowList("trusted.corp")).GetBuildsAsync(1, "dev", "any"));
        }

        [TestMethod]
        [DataRow(@"\\attacker.corp\drops\bundle.json")]
        [DataRow(@"\\?\UNC\attacker.corp\drops\bundle.json")]
        [DataRow(@"\\attacker.corp@SSL@443\drops\bundle.json")]
        public async Task GetBundleComponentsAsync_RemoteUncFileShareFailsClosedWhenUnconfiguredOrDisallowed(string buildUrl)
        {
            _projectsPds.GetProject(1).Returns(new ProjectApiModel
            {
                ProjectId = 1,
                ProjectName = "UncBundleProj",
                ArtefactsUrl = @"\\attacker.corp\drops",
                SourceControlType = SourceControlType.FileShare
            });

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                CreateSut(BuildAllowList()).GetBundleComponentsAsync(1, "Bundle", buildUrl));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                CreateSut(BuildAllowList("trusted.corp")).GetBundleComponentsAsync(1, "Bundle", buildUrl));
        }
    }
}
