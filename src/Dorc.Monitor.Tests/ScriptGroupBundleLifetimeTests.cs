using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Configuration;
using Dorc.Monitor;
using Dorc.Monitor.Pipes;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Text;

namespace Dorc.Monitor.Tests
{
    /// <summary>
    /// The script group handed to a Runner carries every resolved deployment property,
    /// secrets included. Two things follow, and neither held before.
    ///
    /// It must reach the account the Runner is started as - which is resolved per deployment
    /// from the environment's production flag, not the account the Monitor happens to run
    /// under. Granting only the Monitor's own identity worked solely because the two coincide
    /// in the current deployment topology.
    ///
    /// And it must not outlive that Runner. Expiry belongs on the failure path as much as the
    /// success path: a deployment that fails is exactly when a host gets looked at by someone
    /// who is not the deployment account.
    /// </summary>
    [TestClass]
    public class ScriptGroupBundleLifetimeTests
    {
        private const string Domain = "CORP";
        private const string ProdAccount = "svc-dorc-prod";
        private const string NonProdAccount = "svc-dorc-nonprod";

        private IScriptGroupPipeServer _pipeServer = null!;
        private IConfigValuesPersistentSource _configValues = null!;
        private IConfigurationSettings _configurationSettings = null!;

        [TestInitialize]
        public void Setup()
        {
            _pipeServer = Substitute.For<IScriptGroupPipeServer>();

            _configValues = Substitute.For<IConfigValuesPersistentSource>();
            _configValues.GetConfigValue("DORC_ProdDeployUsername").Returns(ProdAccount);
            _configValues.GetConfigValue("DORC_ProdDeployPassword").Returns("prod-password");
            _configValues.GetConfigValue("DORC_NonProdDeployUsername").Returns(NonProdAccount);
            _configValues.GetConfigValue("DORC_NonProdDeployPassword").Returns("nonprod-password");

            _configurationSettings = Substitute.For<IConfigurationSettings>();
            _configurationSettings.GetConfigurationDomainNameIntra().Returns(Domain);
        }

        private ScriptDispatcher NewDispatcher() =>
            new(
                Substitute.For<IDeploymentRequestProcessesPersistentSource>(),
                _configValues,
                Substitute.For<ILogger<ScriptDispatcher>>(),
                _pipeServer,
                _configurationSettings,
                Substitute.For<IRequestsPersistentSource>(),
                Substitute.For<IPowerShellEvidenceCapture>());

        /// <summary>
        /// Dispatch is driven to the point where the Runner's security context is built and no
        /// further. Building it is Windows interop against a real account, which a test host
        /// cannot satisfy - so the credential is deliberately incomplete and the resulting
        /// failure is the vehicle for observing what happened before it.
        ///
        /// The exception TYPE is not asserted on purpose. Which one surfaces depends on how
        /// far the host gets before refusing, and on what ProcessSecurityContextBuilder
        /// happens to throw today; pinning it would make these tests fail for reasons that
        /// have nothing to do with the bundle lifetime they exist to cover. Assert.Throws
        /// accepts any derived type, so the indifference is expressed without a catch-all
        /// clause that would swallow an assertion failure with it.
        /// </summary>
        private static Exception DispatchExpectingFailure(ScriptDispatcher dispatcher, bool isProduction)
        {
            return Assert.Throws<Exception>(
                () => dispatcher.Dispatch(
                    @"\\host\share\Scripts",
                    new ScriptApiModel { Path = "Deploy.ps1", PowerShellVersionNumber = "7.4" },
                    new Dictionary<string, VariableValue>(),
                    requestId: 42,
                    deploymentRequestId: 42,
                    isProduction: isProduction,
                    environmentName: "SOME-ENV",
                    new StringBuilder(),
                    CancellationToken.None),
                "Dispatch was expected to fail while building the Runner's security context. If it now" +
                " succeeds on this host, these tests are no longer observing what they claim to.");
        }

        [TestMethod]
        [DataRow(true, ProdAccount)]
        [DataRow(false, NonProdAccount)]
        public void TheBundleIsMadeReadableByTheAccountTheRunnerWillBeStartedAs(bool isProduction, string expectedAccount)
        {
            // No domain: ProcessSecurityContextBuilder refuses an anonymous context, which
            // fails the dispatch after the bundle has been published but before any interop.
            _configurationSettings.GetConfigurationDomainNameIntra().Returns(string.Empty);

            DispatchExpectingFailure(NewDispatcher(), isProduction);

            _pipeServer.Received(1).Start(
                Arg.Any<string>(),
                Arg.Any<ScriptGroup>(),
                Arg.Is<ScriptGroupReaderIdentity>(identity => identity.UserName == expectedAccount),
                Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public void TheReaderIdentityCarriesTheConfiguredDomain()
        {
            // With a domain present the dispatch fails later, in the logon interop itself. The
            // identity has still been handed over by then, which is what is under test.
            DispatchExpectingFailure(NewDispatcher(), isProduction: true);

            _pipeServer.Received(1).Start(
                Arg.Any<string>(),
                Arg.Any<ScriptGroup>(),
                Arg.Is<ScriptGroupReaderIdentity>(identity =>
                    identity.QualifiedAccountName == $@"{Domain}\{ProdAccount}"),
                Arg.Any<CancellationToken>());
        }

        [TestMethod]
        public void TheBundleIsExpiredWhenTheDispatchFails()
        {
            _configurationSettings.GetConfigurationDomainNameIntra().Returns(string.Empty);

            DispatchExpectingFailure(NewDispatcher(), isProduction: true);

            _pipeServer.Received(1).Expire(Arg.Any<string>());
        }

        [TestMethod]
        public void TheExpiredBundleIsTheOneThatWasPublished()
        {
            _configurationSettings.GetConfigurationDomainNameIntra().Returns(string.Empty);

            string? published = null;
            _pipeServer
                .When(server => server.Start(
                    Arg.Any<string>(), Arg.Any<ScriptGroup>(),
                    Arg.Any<ScriptGroupReaderIdentity>(), Arg.Any<CancellationToken>()))
                .Do(call => published = call.ArgAt<string>(0));

            DispatchExpectingFailure(NewDispatcher(), isProduction: true);

            Assert.IsNotNull(published);
            _pipeServer.Received(1).Expire(published);
        }

        [TestMethod]
        [DataRow("v7", "dotnetcore-runner.exe")]
        [DataRow("", "dotnetcore-runner.exe")]
        [DataRow(null, "dotnetcore-runner.exe")]
        [DataRow("5.1", "dotnetcore-runner.exe")]
        [DataRow("v5.1", "netfx-runner.exe")]
        public void SelectsTheNetFrameworkRunnerOnlyWhenExplicitlyRequestedAsV5_1(
            string? powerShellVersionNumber,
            string expectedExeSuffix)
        {
            var originalAppSettings = File.ReadAllText("appsettings.json");
            var tempDir = Path.Join(Path.GetTempPath(), "dorc-runner-select-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var netfxRunner = Path.Join(tempDir, "netfx-runner.exe");
            var netcoreRunner = Path.Join(tempDir, "dotnetcore-runner.exe");
            File.WriteAllText(netfxRunner, string.Empty);
            File.WriteAllText(netcoreRunner, string.Empty);

            try
            {
                _configurationSettings.GetDotNetFrameworkDeploymentRunnerPath().Returns((string?)null);
                _configurationSettings.GetDotNetCoreDeploymentRunnerPath().Returns((string?)null);

                File.WriteAllText(
                    "appsettings.json",
                    $$"""
                    {
                      "AppSettings": {
                        "RefDataApiUrl": "http://localhost/test",
                        "DotNetFrameworkDeploymentRunnerPath": "{{netfxRunner.Replace("\\", "\\\\")}}",
                        "DotNetCoreDeploymentRunnerPath": "{{netcoreRunner.Replace("\\", "\\\\")}}"
                      }
                    }
                    """);

                var method = typeof(ScriptDispatcher).GetMethod(
                    "GetDeploymentRunnerFileFullName",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                var resolvedPath = (string)method.Invoke(NewDispatcher(), new object?[] { powerShellVersionNumber })!;
                StringAssert.EndsWith(resolvedPath, expectedExeSuffix);

                File.Delete(resolvedPath);
                var ex = Assert.ThrowsExactly<System.Reflection.TargetInvocationException>(
                    () => method.Invoke(NewDispatcher(), new object?[] { powerShellVersionNumber }));
                Assert.IsInstanceOfType<InvalidOperationException>(ex.InnerException);
            }
            finally
            {
                File.WriteAllText("appsettings.json", originalAppSettings);
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [TestMethod]
        [DataRow("v7", "dotnetcore-runner.exe")]
        [DataRow("", "dotnetcore-runner.exe")]
        [DataRow(null, "dotnetcore-runner.exe")]
        [DataRow("v5.1", "netfx-runner.exe")]
        public void SelectsRunnerFromConfigurationSettingsEngineWithoutMutatingAppSettings(
            string? powerShellVersionNumber,
            string expectedExeSuffix)
        {
            var tempDir = Path.Join(Path.GetTempPath(), "dorc-runner-cfg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var netfxRunner = Path.Join(tempDir, "netfx-runner.exe");
            var netcoreRunner = Path.Join(tempDir, "dotnetcore-runner.exe");
            File.WriteAllText(netfxRunner, string.Empty);
            File.WriteAllText(netcoreRunner, string.Empty);

            try
            {
                _configurationSettings.GetDotNetFrameworkDeploymentRunnerPath().Returns(netfxRunner);
                _configurationSettings.GetDotNetCoreDeploymentRunnerPath().Returns(netcoreRunner);

                var method = typeof(ScriptDispatcher).GetMethod(
                    "GetDeploymentRunnerFileFullName",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                var resolvedPath = (string)method.Invoke(NewDispatcher(), new object?[] { powerShellVersionNumber })!;
                StringAssert.EndsWith(resolvedPath, expectedExeSuffix);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [TestClass]
    public class ScriptGroupReaderIdentityTests
    {
        [TestMethod]
        public void QualifiesABareUserNameWithTheConfiguredDomain()
        {
            Assert.AreEqual(@"CORP\svc-dorc",
                new ScriptGroupReaderIdentity("CORP", "svc-dorc").QualifiedAccountName);
        }

        /// <summary>
        /// A configured user name that already names its own domain must be used as it stands.
        /// Prefixing it again would resolve to a different account - or to nothing - and the
        /// bundle would be granted to the wrong principal or fail to be granted at all.
        /// </summary>
        [TestMethod]
        [DataRow(@"OTHER\svc-dorc")]
        [DataRow("svc-dorc@other.example.com")]
        public void LeavesAnAlreadyQualifiedUserNameAlone(string userName)
        {
            Assert.AreEqual(userName, new ScriptGroupReaderIdentity("CORP", userName).QualifiedAccountName);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void FallsBackToTheBareUserNameWithoutADomain(string? domain)
        {
            Assert.AreEqual("svc-dorc", new ScriptGroupReaderIdentity(domain, "svc-dorc").QualifiedAccountName);
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void RefusesToNameNoAccountAtAll(string? userName)
        {
            Assert.ThrowsExactly<ArgumentException>(() => new ScriptGroupReaderIdentity("CORP", userName!));
        }
    }
}
