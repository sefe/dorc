using Dorc.Core.BuildServer;
using Dorc.PersistentData.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.IO.Compression;
using System.Net;
using System.Text;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class GitHubArtifactDownloaderTests
    {
        private ILogger<GitHubArtifactDownloader> _logger = null!;
        private IHttpClientFactory _httpClientFactory = null!;
        private IGitHubHostValidator _hostValidator = null!;
        private IConfiguration _configuration = null!;
        private ISourceHostAllowList _sourceHosts = null!;
        private readonly List<HttpClient> _trackedClients = new();

        [TestInitialize]
        public void Setup()
        {
            _logger = Substitute.For<ILogger<GitHubArtifactDownloader>>();

            _httpClientFactory = Substitute.For<IHttpClientFactory>();
            _httpClientFactory.CreateClient(Arg.Any<string>()).Returns(TrackClient(new HttpClient()));

            _hostValidator = Substitute.For<IGitHubHostValidator>();

            _configuration = Substitute.For<IConfiguration>();
            var appSettings = Substitute.For<IConfigurationSection>();
            appSettings[Arg.Any<string>()].Returns((string?)null);
            _configuration.GetSection("AppSettings").Returns(appSettings);

            _sourceHosts = BuildAllowList("api.github.com", "github.mycorp.local");
        }

        [TestCleanup]
        public void Cleanup()
        {
            foreach (var client in _trackedClients)
                client.Dispose();
            _trackedClients.Clear();
        }

        private HttpClient TrackClient(HttpClient client)
        {
            _trackedClients.Add(client);
            return client;
        }

        private GitHubArtifactDownloader CreateSut(ISourceHostAllowList? sourceHosts = null) =>
            new(_logger, _httpClientFactory, _hostValidator, _configuration, sourceHosts ?? _sourceHosts);

        private static ISourceHostAllowList BuildAllowList(params string[] artefactHosts)
        {
            var entries = new Dictionary<string, string?>();
            for (var i = 0; i < artefactHosts.Length; i++)
            {
                entries[$"{SourceHostAllowList.ArtefactHostsSetting}:{i}"] = artefactHosts[i];
            }

            return new SourceHostAllowList(new ConfigurationBuilder().AddInMemoryCollection(entries).Build());
        }

        // -------- IsGitHubArtifactUrl --------

        [TestMethod]
        public void IsGitHubArtifactUrl_ReturnsTrueForCanonicalArtifactUrl()
        {
            var sut = CreateSut();

            Assert.IsTrue(sut.IsGitHubArtifactUrl(
                "https://api.github.com/repos/owner/repo/actions/artifacts/12345/zip"));
        }

        [TestMethod]
        public void IsGitHubArtifactUrl_ReturnsTrueForEnterpriseArtifactUrl()
        {
            var sut = CreateSut();

            Assert.IsTrue(sut.IsGitHubArtifactUrl(
                "https://github.mycorp.local/api/v3/repos/o/r/actions/artifacts/1/zip"));
        }

        [TestMethod]
        public void IsGitHubArtifactUrl_ReturnsFalseForUrlWithoutArtifactsSegment()
        {
            var sut = CreateSut();

            Assert.IsFalse(sut.IsGitHubArtifactUrl("https://api.github.com/repos/owner/repo/commits"));
        }

        [TestMethod]
        public void IsGitHubArtifactUrl_ReturnsFalseForNonHttps()
        {
            var sut = CreateSut();

            Assert.IsFalse(sut.IsGitHubArtifactUrl(
                "http://api.github.com/repos/owner/repo/actions/artifacts/1/zip"));
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        public void IsGitHubArtifactUrl_ReturnsFalseForEmpty(string? url)
        {
            var sut = CreateSut();

            Assert.IsFalse(sut.IsGitHubArtifactUrl(url!));
        }

        // -------- DownloadAndExtract SSRF guard --------
        //
        // These test that the host/scheme validation fires BEFORE any network
        // call. That's the security-critical invariant: a crafted DropLocation
        // must never cause the configured bearer token to be attached to a
        // request bound for an unexpected host.

        [TestMethod]
        public void DownloadAndExtract_RejectsNonAbsoluteUrl()
        {
            var sut = CreateSut();

            var ex = Assert.Throws<ArgumentException>(() =>
                sut.DownloadAndExtract("not-a-url"));

            StringAssert.Contains(ex.Message, "absolute https");
            // Host validator must not have been consulted once the URL is
            // rejected at the scheme level.
            _hostValidator.DidNotReceiveWithAnyArgs().ValidateHost(default!);
        }

        [TestMethod]
        public void DownloadAndExtract_RejectsHttpScheme()
        {
            var sut = CreateSut();

            var ex = Assert.Throws<ArgumentException>(() =>
                sut.DownloadAndExtract("http://api.github.com/repos/o/r/actions/artifacts/1/zip"));

            StringAssert.Contains(ex.Message, "absolute https");
            _hostValidator.DidNotReceiveWithAnyArgs().ValidateHost(default!);
        }

        [TestMethod]
        public void DownloadAndExtract_RejectsNonDefaultHttpsPort()
        {
            var sut = CreateSut();

            var ex = Assert.Throws<ArgumentException>(() =>
                sut.DownloadAndExtract("https://github.mycorp.local:8443/api/v3/repos/o/r/actions/artifacts/1/zip"));

            StringAssert.Contains(ex.Message, "default port 443");
            _hostValidator.DidNotReceiveWithAnyArgs().ValidateHost(default!);
        }

        [TestMethod]
        public void DownloadAndExtract_FailsClosedBeforeHttpCallWhenArtefactAllowListUnconfigured()
        {
            _httpClientFactory.ClearReceivedCalls();
            var sut = CreateSut(BuildAllowList());

            var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
                sut.DownloadAndExtract("https://api.github.com/repos/owner/repo/actions/artifacts/1/zip"));

            StringAssert.Contains(ex.Message, SourceHostAllowList.ArtefactHostsSetting);
            _httpClientFactory.DidNotReceiveWithAnyArgs().CreateClient(default!);
        }

        [TestMethod]
        public void DownloadAndExtract_FailsClosedBeforeHttpCallWhenHostNotInArtefactAllowList()
        {
            _httpClientFactory.ClearReceivedCalls();
            var sut = CreateSut(BuildAllowList("github.mycorp.local"));

            var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
                sut.DownloadAndExtract("https://api.github.com/repos/owner/repo/actions/artifacts/1/zip"));

            StringAssert.Contains(ex.Message, "not permitted");
            _httpClientFactory.DidNotReceiveWithAnyArgs().CreateClient(default!);
        }

        [TestMethod]
        public void DownloadAndExtract_DelegatesHostValidationToValidator()
        {
            var sut = CreateSut();
            // Arrange the validator to reject this specific host
            _hostValidator
                .When(v => v.ValidateHost("evil.example"))
                .Do(_ => throw new ArgumentException("host not allowed"));

            var ex = Assert.Throws<ArgumentException>(() =>
                sut.DownloadAndExtract("https://evil.example/repos/o/r/actions/artifacts/1/zip"));

            StringAssert.Contains(ex.Message, "host not allowed");
            _hostValidator.Received(1).ValidateHost("evil.example");
        }

        [TestMethod]
        public void DownloadAndExtract_PassesGitHubHostThroughToValidator()
        {
            // api.github.com should be accepted by a real validator, but the
            // point of this test is just to prove we hand the exact host off
            // to IGitHubHostValidator — we don't try to complete the download
            // because that would require a full HttpClient mock.
            _hostValidator.ValidateHost("api.github.com"); // no throw = allowed

            // Point the downloader at a writable temp folder so it doesn't
            // fall back to DorcProgramData.Root (%ProgramData%\dorc on Windows,
            // /usr/share/dorc on macOS/Linux — write-protected on non-Windows).
            var tempRoot = Path.Join(Path.GetTempPath(), "dorc-test-" + Guid.NewGuid().ToString("N"));
            var appSettings = Substitute.For<IConfigurationSection>();
            appSettings["GitHubArtifactDownloadFolder"].Returns(tempRoot);
            appSettings[Arg.Is<string>(k => k != "GitHubArtifactDownloadFolder")].Returns((string?)null);
            _configuration.GetSection("AppSettings").Returns(appSettings);

            var sut = CreateSut();

            // The download itself will fail (no HTTP mocking), but the host
            // validation should have been consulted first for the right host.
            try
            {
                sut.DownloadAndExtract("https://api.github.com/repos/o/r/actions/artifacts/1/zip");
            }
            catch (Exception ex) when (ex is HttpRequestException
                                       or TaskCanceledException
                                       or IOException
                                       or UnauthorizedAccessException)
            {
                // expected — real HttpClient against api.github.com without
                // auth returns 404 → HttpRequestException; without network,
                // TaskCanceledException or IOException. UnauthorizedAccessException
                // can occur if the temp path is unexpectedly restricted.
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }

            _hostValidator.Received().ValidateHost("api.github.com");
        }

        // -------- DownloadAndExtract happy path --------

        /// <summary>
        /// End-to-end-ish check: given a successful HTTP response carrying a
        /// valid zip payload, the downloader writes it under the configured
        /// folder, extracts into a "drop" subfolder, and returns the parent
        /// path so the caller (PendingRequestProcessor) can clean up later.
        /// </summary>
        [TestMethod]
        public void DownloadAndExtract_HappyPath_ExtractsUnderConfiguredFolderAndReturnsPath()
        {
            // Arrange — an isolated download folder for this test
            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-download-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);

            try
            {
                // Configuration: point the downloader at the isolated folder
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                appSettings["GitHubToken"].Returns("test-token");
                _configuration.GetSection("AppSettings").Returns(appSettings);

                // HttpClient returns a valid zip containing "Server/hello.txt"
                var zipBytes = BuildZipArchive(
                    ("Server/hello.txt", "payload for the installer"));
                _httpClientFactory.CreateClient("GitHubActions").Returns(
                    TrackClient(new HttpClient(new StubHttpHandler(HttpStatusCode.OK, zipBytes))));

                var sut = CreateSut();

                // Act
                var returnedPath = sut.DownloadAndExtract(
                    "https://api.github.com/repos/o/r/actions/artifacts/1/zip");

                // Assert — returned path lives under the configured root
                Assert.IsTrue(returnedPath.StartsWith(downloadRoot, StringComparison.OrdinalIgnoreCase),
                    $"Expected returned path to live under '{downloadRoot}', was '{returnedPath}'");
                Assert.IsTrue(Directory.Exists(returnedPath));

                // Artifact zip was extracted into a "drop" subfolder, preserving
                // the zip's internal layout
                var dropFolder = Path.Join(returnedPath, "drop");
                Assert.IsTrue(Directory.Exists(dropFolder), "Expected 'drop' subfolder to exist");
                var extracted = Path.Join(dropFolder, "Server", "hello.txt");
                Assert.IsTrue(File.Exists(extracted), $"Expected extracted file at '{extracted}'");
                Assert.AreEqual("payload for the installer", File.ReadAllText(extracted));

                // The intermediate zip file must have been deleted so it can't
                // be re-invoked or inflate cleanup size
                Assert.IsFalse(File.Exists(Path.Join(returnedPath, "artifact.zip")),
                    "artifact.zip should be deleted after extraction");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
            }
        }

        [TestMethod]
        public void DownloadAndExtract_HttpFailure_CleansUpAndRethrows()
        {
            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-download-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);

            try
            {
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                _configuration.GetSection("AppSettings").Returns(appSettings);

                _httpClientFactory.CreateClient("GitHubActions").Returns(
                    TrackClient(new HttpClient(new StubHttpHandler(HttpStatusCode.Unauthorized, Array.Empty<byte>()))));

                var sut = CreateSut();

                Assert.Throws<HttpRequestException>(() =>
                    sut.DownloadAndExtract("https://api.github.com/repos/o/r/actions/artifacts/1/zip"));

                // Cleanup guarantee: no leftover per-request directory inside
                // the configured root — every subdir we created was rolled
                // back on failure.
                var leftovers = Directory.GetDirectories(downloadRoot);
                Assert.AreEqual(0, leftovers.Length,
                    $"Expected no leftover download dirs; found: {string.Join(", ", leftovers)}");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
            }
        }

        [TestMethod]
        public void DownloadAndExtract_RefusesConfiguredLocalRootGrantingNonPrivilegedChildDeletionOrCreation()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-unsafe-download-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);

            try
            {
                var acl = new DirectoryInfo(downloadRoot).GetAccessControl();
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.BuiltinUsersSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.CreateDirectories
                    | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                    System.Security.AccessControl.InheritanceFlags.None,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(downloadRoot).SetAccessControl(acl);

                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                appSettings["GitHubToken"].Returns("test-token");
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var zipBytes = BuildZipArchive(("Server/hello.txt", "payload"));
                _httpClientFactory.CreateClient("GitHubActions").Returns(
                    TrackClient(new HttpClient(new StubHttpHandler(HttpStatusCode.OK, zipBytes))));

                var sut = CreateSut();

                var ex = Assert.Throws<IOException>(() =>
                    sut.DownloadAndExtract("https://api.github.com/repos/o/r/actions/artifacts/1/zip"));
                StringAssert.Contains(ex.Message, "DACL grants write, child-creation, or child-deletion rights");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
            }
        }

        [TestMethod]
        public void DownloadAndExtract_AllowsConfiguredPrivilegedRootWithCreatorOwnerInheritOnlyRule()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-creator-owner-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);

            try
            {
                var restrictedBaseAcl = new System.Security.AccessControl.DirectorySecurity();
                restrictedBaseAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    if (identity.User != null)
                    {
                        restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                            identity.User,
                            System.Security.AccessControl.FileSystemRights.FullControl,
                            System.Security.AccessControl.InheritanceFlags.ContainerInherit
                            | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                            System.Security.AccessControl.PropagationFlags.None,
                            System.Security.AccessControl.AccessControlType.Allow));
                    }
                }
                restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.LocalSystemSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit
                    | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit
                    | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.CreatorOwnerSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit
                    | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.InheritOnly,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(downloadRoot).SetAccessControl(restrictedBaseAcl);

                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                appSettings["GitHubToken"].Returns("test-token");
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var archive = BuildZipArchive(("deploy.ps1", "Write-Host 'ok'"));
                using var handler = new StubHttpHandler(HttpStatusCode.OK, archive);
                _httpClientFactory.CreateClient("GitHubActions").Returns(
                    TrackClient(new HttpClient(handler, disposeHandler: false)));

                var sut = CreateSut();

                var extractedDir = sut.DownloadAndExtract(
                    "https://api.github.com/repos/o/r/actions/artifacts/1/zip");

                Assert.IsTrue(File.Exists(Path.Join(extractedDir, "drop", "deploy.ps1")));
                var childAcl = new DirectoryInfo(extractedDir).GetAccessControl();
                Assert.IsTrue(childAcl.AreAccessRulesProtected);
                var creatorOwnerSid = new System.Security.Principal.SecurityIdentifier(
                    System.Security.Principal.WellKnownSidType.CreatorOwnerSid,
                    null);
                var childRules = childAcl
                    .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier))
                    .Cast<System.Security.AccessControl.FileSystemAccessRule>();
                Assert.IsEmpty(childRules.Where(r => creatorOwnerSid.Equals(r.IdentityReference)));
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                {
                    Directory.Delete(downloadRoot, recursive: true);
                }
            }
        }

        [TestMethod]
        public void DownloadAndExtract_RefusesConfiguredLocalRootUnderUnsafeAncestorDirectory()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var unsafeAncestor = Path.Join(Path.GetTempPath(),
                "dorc-unsafe-ancestor-test-" + Guid.NewGuid().ToString("N"));
            var downloadRoot = Path.Join(unsafeAncestor, "artifacts");
            Directory.CreateDirectory(unsafeAncestor);
            Directory.CreateDirectory(downloadRoot);

            try
            {
                // Harden baseDir itself so only the enclosing ancestor permits non-privileged replacement.
                var restrictedBaseAcl = new System.Security.AccessControl.DirectorySecurity();
                restrictedBaseAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    if (identity.User != null)
                    {
                        restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                            identity.User,
                            System.Security.AccessControl.FileSystemRights.FullControl,
                            System.Security.AccessControl.InheritanceFlags.ContainerInherit
                            | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                            System.Security.AccessControl.PropagationFlags.None,
                            System.Security.AccessControl.AccessControlType.Allow));
                    }
                }
                restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.LocalSystemSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit
                    | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                restrictedBaseAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit
                    | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(downloadRoot).SetAccessControl(restrictedBaseAcl);

                var ancestorAcl = new DirectoryInfo(unsafeAncestor).GetAccessControl();
                ancestorAcl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.BuiltinUsersSid,
                        null),
                    System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                    System.Security.AccessControl.InheritanceFlags.None,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(unsafeAncestor).SetAccessControl(ancestorAcl);

                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                appSettings["GitHubToken"].Returns("test-token");
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var zipBytes = BuildZipArchive(("Server/hello.txt", "payload"));
                _httpClientFactory.CreateClient("GitHubActions").Returns(
                    TrackClient(new HttpClient(new StubHttpHandler(HttpStatusCode.OK, zipBytes))));

                var sut = CreateSut();

                var ex = Assert.Throws<IOException>(() =>
                    sut.DownloadAndExtract("https://api.github.com/repos/o/r/actions/artifacts/1/zip"));
                StringAssert.Contains(ex.Message, "ancestor directory");
            }
            finally
            {
                if (Directory.Exists(unsafeAncestor))
                    Directory.Delete(unsafeAncestor, recursive: true);
            }
        }

        [TestMethod]
        public void DownloadAndExtract_PinsRequestDirectoryAgainstMidFlightRenameOrReplacement()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-pinned-download-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);

            try
            {
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                appSettings["GitHubToken"].Returns("test-token");
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var zipBytes = BuildZipArchive(("Server/hello.txt", "payload"));
                var midFlightRenameRejected = false;
                var handler = new CallbackHttpHandler(() =>
                {
                    var createdDirs = Directory.GetDirectories(downloadRoot);
                    Assert.AreEqual(1, createdDirs.Length, "Request directory must exist and be pinned before HTTP response body is read.");
                    var renamedTarget = createdDirs[0] + "-swapped";
                    Assert.Throws<IOException>(() => Directory.Move(createdDirs[0], renamedTarget));
                    midFlightRenameRejected = true;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                });

                _httpClientFactory.CreateClient("GitHubActions").Returns(TrackClient(new HttpClient(handler)));

                var sut = CreateSut();
                var returnedPath = sut.DownloadAndExtract("https://api.github.com/repos/o/r/actions/artifacts/1/zip");

                Assert.IsTrue(midFlightRenameRejected);
                Assert.IsTrue(File.Exists(Path.Join(returnedPath, "drop", "Server", "hello.txt")));
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
            }
        }

        // -------- Cleanup path-traversal guard --------

        [TestMethod]
        public void Cleanup_RefusesPathOutsideConfiguredArtifactBase()
        {
            // Arrange — configured base folder plus a sibling directory that
            // sits outside that base. Cleanup must refuse to touch the sibling
            // even though it exists on disk.
            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-download-test-" + Guid.NewGuid().ToString("N"));
            var outsideRoot = Path.Join(Path.GetTempPath(),
                "dorc-outside-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);
            Directory.CreateDirectory(outsideRoot);

            try
            {
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var sut = CreateSut();

                // Act
                sut.Cleanup(outsideRoot);

                // Assert — the outside directory is untouched
                Assert.IsTrue(Directory.Exists(outsideRoot),
                    "Cleanup must not delete paths outside the configured artifact base.");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
                if (Directory.Exists(outsideRoot))
                    Directory.Delete(outsideRoot, recursive: true);
            }
        }

        [TestMethod]
        public void Cleanup_DeletesPathInsideConfiguredArtifactBase()
        {
            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-download-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);
            var insidePath = Path.Join(downloadRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(insidePath);

            try
            {
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var sut = CreateSut();

                sut.Cleanup(insidePath);

                Assert.IsFalse(Directory.Exists(insidePath),
                    "Cleanup should delete paths that canonicalise under the artifact base.");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
            }
        }

        [TestMethod]
        public void Cleanup_RejectsTraversalEscapingConfiguredBase()
        {
            // Arrange — base folder + a traversal path that syntactically
            // references the base but escapes it via `..`.
            var downloadRoot = Path.Join(Path.GetTempPath(),
                "dorc-download-test-" + Guid.NewGuid().ToString("N"));
            var siblingOutside = Path.Join(Path.GetTempPath(),
                "dorc-sibling-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(downloadRoot);
            Directory.CreateDirectory(siblingOutside);

            var traversal = Path.Join(downloadRoot, "..",
                Path.GetFileName(siblingOutside));

            try
            {
                var appSettings = Substitute.For<IConfigurationSection>();
                appSettings["GitHubArtifactDownloadFolder"].Returns(downloadRoot);
                _configuration.GetSection("AppSettings").Returns(appSettings);

                var sut = CreateSut();

                sut.Cleanup(traversal);

                Assert.IsTrue(Directory.Exists(siblingOutside),
                    "Cleanup must block `..`-style traversal escaping the artifact base.");
            }
            finally
            {
                if (Directory.Exists(downloadRoot))
                    Directory.Delete(downloadRoot, recursive: true);
                if (Directory.Exists(siblingOutside))
                    Directory.Delete(siblingOutside, recursive: true);
            }
        }

        // -------- helpers --------

        private static byte[] BuildZipArchive(params (string Path, string Content)[] files)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, content) in files)
                {
                    var entry = zip.CreateEntry(path);
                    using var es = entry.Open();
                    var bytes = Encoding.UTF8.GetBytes(content);
                    es.Write(bytes, 0, bytes.Length);
                }
            }
            return ms.ToArray();
        }

        private sealed class StubHttpHandler : HttpMessageHandler
        {
            private readonly HttpStatusCode _status;
            private readonly byte[] _body;
            private readonly List<IDisposable> _tracked = new();

            public StubHttpHandler(HttpStatusCode status, byte[] body)
            {
                _status = status;
                _body = body;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // Track every IDisposable we create so this handler's Dispose
                // has a concrete disposal path the static analyser can see.
                // HttpResponseMessage / HttpContent dispose calls are
                // idempotent, so overlap with HttpClient's own disposal of
                // the response is safe.
                var content = new ByteArrayContent(_body);
                _tracked.Add(content);
                var response = new HttpResponseMessage(_status) { Content = content };
                _tracked.Add(response);
                return Task.FromResult(response);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    foreach (var d in _tracked)
                        d.Dispose();
                    _tracked.Clear();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class CallbackHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpResponseMessage> _factory;

            public CallbackHttpHandler(Func<HttpResponseMessage> factory)
            {
                _factory = factory;
            }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken) =>
                Task.FromResult(_factory());
        }

        [TestMethod]
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        public void DorcProgramData_GetTrustedMonitorSids_ParsesValidDistinctSidsAndIgnoresMalformed()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows SID parsing test.");
            }

            var previous = Environment.GetEnvironmentVariable(DorcProgramData.TrustedMonitorSidsEnvVar);
            try
            {
                Environment.SetEnvironmentVariable(DorcProgramData.TrustedMonitorSidsEnvVar, null);
                Assert.AreEqual(0, DorcProgramData.GetTrustedMonitorSids().Count);

                Environment.SetEnvironmentVariable(
                    DorcProgramData.TrustedMonitorSidsEnvVar,
                    "S-1-5-19; invalid-sid , S-1-5-20; S-1-5-19");
                var sids = DorcProgramData.GetTrustedMonitorSids();
                Assert.AreEqual(2, sids.Count);
                Assert.AreEqual("S-1-5-19", sids[0].Value);
                Assert.AreEqual("S-1-5-20", sids[1].Value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(DorcProgramData.TrustedMonitorSidsEnvVar, previous);
            }
        }
    }
}
