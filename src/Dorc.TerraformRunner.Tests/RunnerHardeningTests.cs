using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Runner.Logger;
using Dorc.Terraform.Catalog;
using Dorc.TerraformRunner.CodeSources;
using Dorc.TerraformRunner.Pipes;
using Dorc.TerraformRunner.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Dorc.TerraformRunner.Tests
{
    [TestClass]
    public class RunnerHardeningTests
    {
        private sealed class StubPipeClient : IScriptGroupPipeClient
        {
            private readonly ScriptGroup _group;
            public StubPipeClient(ScriptGroup group) => _group = group;
            public ScriptGroup GetScriptGroupProperties(string pipeName) => _group;
        }

        private sealed class DelegateHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

            public DelegateHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request, cancellationToken);
        }

        private static IRunnerLogger CreateMockLogger()
        {
            var logger = Substitute.For<IRunnerLogger>();
            logger.FileLogger.Returns(NullLogger.Instance);
            return logger;
        }

        private static ScriptGroup CreateConfiguredGroup(string storageAccount = "stvalid01") => new()
        {
            TerraformStateStorageAccount = storageAccount,
            TerraformStateContainerName = "tfstate",
            TerraformStateKey = "proj/comp/env.tfstate",
            CommonProperties = new Dictionary<string, VariableValue>()
        };

        [TestMethod]
        public async Task StateBlobCleaner_RejectsInvalidStorageAccountNamesBeforeHttpCalls()
        {
            Assert.IsTrue(TerraformStateBlobCleaner.IsValidStorageAccountName("abc"));
            Assert.IsTrue(TerraformStateBlobCleaner.IsValidStorageAccountName("st1234567890123456789012"));

            var invalidNames = new[]
            {
                null,
                "",
                "   ",
                "ab",
                "st12345678901234567890123",
                "ST01",
                "st-01",
                "st_01",
                "evil.com#",
                "st01.evil.com",
                "st01/path"
            };

            var httpCalled = false;
            var logger = CreateMockLogger();
            var cleaner = new TerraformStateBlobCleaner(
                logger,
                null,
                new HttpClient(new DelegateHttpMessageHandler((_, _) =>
                {
                    httpCalled = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })),
                key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

            foreach (var invalid in invalidNames)
            {
                Assert.IsFalse(TerraformStateBlobCleaner.IsValidStorageAccountName(invalid), $"Expected '{invalid}' to be invalid.");
                if (!string.IsNullOrWhiteSpace(invalid))
                {
                    var group = CreateConfiguredGroup(invalid);
                    Assert.IsFalse(await cleaner.DeleteStateBlobIfConfiguredAsync(group));
                }
            }

            Assert.IsFalse(httpCalled);
        }

        [TestMethod]
        public async Task StateBlobCleaner_FailsClosedWhenETagIsMissing()
        {
            var putOrDeleteCalled = false;
            var cleaner = new TerraformStateBlobCleaner(
                CreateMockLogger(),
                null,
                new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Get)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                        });
                    }

                    putOrDeleteCalled = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                })),
                key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

            Assert.IsFalse(await cleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup()));
            Assert.IsFalse(putOrDeleteCalled);
        }

        [TestMethod]
        public async Task StateBlobCleaner_ReleasesLeaseInFinallyWhenDeleteThrowsOrCancels()
        {
            var originalRetryDelay = TerraformStateBlobCleaner.RetryBaseDelay;
            TerraformStateBlobCleaner.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            try
            {
                // 1) DELETE throws HttpRequestException across all retries; lease is released each attempt even if release returns 500
                var releaseAttempts = 0;
                var deleteAttempts = 0;
                var throwingDeleteCleaner = new TerraformStateBlobCleaner(
                    CreateMockLogger(),
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue($"\"0x{deleteAttempts + 1}\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                releaseAttempts++;
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", $"lease-{deleteAttempts}");
                            return Task.FromResult(leaseResp);
                        }
                        deleteAttempts++;
                        throw new HttpRequestException("Simulated transient network drop");
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                Assert.IsFalse(await throwingDeleteCleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup()));
                Assert.AreEqual(3, deleteAttempts);
                Assert.AreEqual(3, releaseAttempts);

                // 2) DELETE is cancelled; lease is still released in finally (even if release throws) and OperationCanceledException propagates
                var cancelReleaseCalled = false;
                using var cts = new CancellationTokenSource();
                var cancellingCleaner = new TerraformStateBlobCleaner(
                    CreateMockLogger(),
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue("\"0xC1\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                cancelReleaseCalled = true;
                                throw new HttpRequestException("Release failed during cancellation");
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", "lease-cancel");
                            return Task.FromResult(leaseResp);
                        }
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    cancellingCleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup(), cts.Token));
                Assert.IsTrue(cancelReleaseCalled);
            }
            finally
            {
                TerraformStateBlobCleaner.RetryBaseDelay = originalRetryDelay;
            }
        }

        [TestMethod]
        public async Task StateBlobCleaner_RetriesTransientFailuresWithFreshETagAndSucceeds()
        {
            var originalRetryDelay = TerraformStateBlobCleaner.RetryBaseDelay;
            TerraformStateBlobCleaner.RetryBaseDelay = TimeSpan.FromMilliseconds(1);
            try
            {
                var getCount = 0;
                var seenDeleteEtags = new List<string>();
                var cleaner = new TerraformStateBlobCleaner(
                    CreateMockLogger(),
                    null,
                    new HttpClient(new DelegateHttpMessageHandler((req, _) =>
                    {
                        if (req.Method == HttpMethod.Get)
                        {
                            getCount++;
                            if (getCount == 1)
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
                            }
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent("{\"version\":4,\"resources\":[]}", Encoding.UTF8, "application/json")
                            };
                            resp.Headers.ETag = new EntityTagHeaderValue($"\"0xETAG{getCount}\"");
                            return Task.FromResult(resp);
                        }
                        if (req.Method == HttpMethod.Put)
                        {
                            if (req.Headers.TryGetValues("x-ms-lease-action", out var actions) && actions.Contains("release"))
                            {
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                            }
                            var leaseResp = new HttpResponseMessage(HttpStatusCode.Created);
                            leaseResp.Headers.TryAddWithoutValidation("x-ms-lease-id", $"lease-{getCount}");
                            return Task.FromResult(leaseResp);
                        }

                        seenDeleteEtags.Add(req.Headers.IfMatch.ToString());
                        if (seenDeleteEtags.Count == 1)
                        {
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
                    })),
                    key => key == "ARM_ACCESS_TOKEN" ? "tok" : null);

                Assert.IsTrue(await cleaner.DeleteStateBlobIfConfiguredAsync(CreateConfiguredGroup()));
                Assert.AreEqual(3, getCount);
                Assert.HasCount(2, seenDeleteEtags);
                Assert.AreEqual("\"0xETAG2\"", seenDeleteEtags[0]);
                Assert.AreEqual("\"0xETAG3\"", seenDeleteEtags[1]);
            }
            finally
            {
                TerraformStateBlobCleaner.RetryBaseDelay = originalRetryDelay;
            }
        }

        [TestMethod]
        public void StateBlobCleaner_ConfigureCliProcessStartInfo_HandlesWindowsAndUnixSafely()
        {
            var args = new[] { "account", "get-access-token", "--resource", "https://storage.azure.com/", "--query", "accessToken", "-o", "tsv" };

            var winPsi = new System.Diagnostics.ProcessStartInfo();
            TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(winPsi, "az.cmd", useCmdWrapper: true, args);
            Assert.AreEqual("cmd.exe", winPsi.FileName);
            Assert.AreEqual("/d", winPsi.ArgumentList[0]);
            Assert.AreEqual("/s", winPsi.ArgumentList[1]);
            Assert.AreEqual("/c", winPsi.ArgumentList[2]);
            Assert.AreEqual("az", winPsi.ArgumentList[3]);
            Assert.AreEqual("account", winPsi.ArgumentList[4]);
            Assert.IsTrue(winPsi.RedirectStandardOutput);
            Assert.IsTrue(winPsi.RedirectStandardError);

            // Shell metacharacters are rejected on Windows
            Assert.ThrowsExactly<ArgumentException>(() =>
                TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(new System.Diagnostics.ProcessStartInfo(), "az.cmd", useCmdWrapper: true, new[] { "account", "&calc" }));
            Assert.ThrowsExactly<ArgumentException>(() =>
                TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(new System.Diagnostics.ProcessStartInfo(), "az.cmd", useCmdWrapper: true, new[] { "account", "bad\"arg" }));

            // Non-Windows invokes executable directly without cmd.exe
            var unixPsi = new System.Diagnostics.ProcessStartInfo();
            TerraformStateBlobCleaner.ConfigureCliProcessStartInfo(unixPsi, "az", useCmdWrapper: false, args);
            Assert.AreEqual("az", unixPsi.FileName);
            Assert.HasCount(args.Length, unixPsi.ArgumentList);
            Assert.AreEqual("account", unixPsi.ArgumentList[0]);
        }

        private sealed class RecordingProcessor : TerraformProcessor
        {
            private readonly string _workRoot;
            public Dictionary<string, string> PlannedSource { get; } = [];

            public RecordingProcessor(
                string workRoot,
                IRunnerLogger logger,
                IScriptGroupPipeClient pipe,
                ITemplateCatalog catalog,
                IParameterValidator parameterValidator)
                : base(logger, pipe, catalog, CreateLocalFactory(logger), parameterValidator: parameterValidator)
            {
                _workRoot = workRoot;
            }

            private static ITerraformCodeSourceProviderFactory CreateLocalFactory(IRunnerLogger logger)
            {
                var factory = Substitute.For<ITerraformCodeSourceProviderFactory>();
                factory.GetProvider(Arg.Any<TerraformSourceType>()).Returns(new SharedFolderCodeSourceProvider(logger));
                return factory;
            }

            protected override string CreateTerraformWorkingDirectory(int requestId)
            {
                var dir = Path.Join(_workRoot, "work-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                return dir;
            }

            protected override Task<string> RunTerraformCommandAsync(
                string workingDir, TerraformCommand command, IReadOnlyList<string> args, CancellationToken cancellationToken)
            {
                if (command == TerraformCommand.Init)
                {
                    var lockFile = Path.Join(workingDir, ".terraform.lock.hcl");
                    if (!File.Exists(lockFile)) File.WriteAllText(lockFile, "# lock");
                }
                if (command == TerraformCommand.PlanDetailedExitCode)
                {
                    var outArg = args.FirstOrDefault(a => a.StartsWith("-out=", StringComparison.Ordinal));
                    if (outArg is not null)
                    {
                        File.WriteAllText(outArg["-out=".Length..], "fake-plan");
                    }
                    foreach (var file in Directory.EnumerateFiles(workingDir))
                    {
                        PlannedSource[Path.GetFileName(file)] = File.ReadAllText(file);
                    }
                }
                return Task.FromResult("plan output");
            }
        }

        [TestMethod]
        public async Task TerraformProcessor_UsesInjectedValidatorAndPreservesNonStringEphemeralCatalogInputs()
        {
            var root = Path.Join(Directory.GetCurrentDirectory(), "hardening-proc-" + Guid.NewGuid().ToString("N"));
            var sourceDir = Path.Join(root, "source");
            Directory.CreateDirectory(sourceDir);
            File.WriteAllText(Path.Join(sourceDir, "main.tf"), "# module");
            try
            {
                var manifest = new TerraformTemplateManifest(
                    "sample-mod",
                    "1.0.0",
                    new TerraformTemplateSource("shared-folder", sourceDir, "v1"),
                    [
                        new TerraformTemplateParameter("allowed_cidrs", TerraformParameterType.List, true, null, null, null, null, null, null),
                        new TerraformTemplateParameter("enable_audit", TerraformParameterType.Bool, false, null, null, null, null, null, null),
                        new TerraformTemplateParameter("node_count", TerraformParameterType.Number, false, null, null, null, null, null, null),
                        new TerraformTemplateParameter("termination_protection", TerraformParameterType.Bool, false, null, "true", null, null, null, null),
                        new TerraformTemplateParameter("service_termination_protection", TerraformParameterType.Bool, false, null, "true", null, null, null, null)
                    ],
                    Array.Empty<TerraformTemplateOutput>(),
                    null,
                    Array.Empty<string>(),
                    null,
                    new Dictionary<string, string>(),
                    ">= 1.5.0",
                    null,
                    false,
                    null);

                var catalog = Substitute.For<ITemplateCatalog>();
                catalog.GetAsync("sample-mod", "1.0.0", Arg.Any<CancellationToken>()).Returns(manifest);

                var realValidator = new ParameterValidator();
                var injectedValidator = Substitute.For<IParameterValidator>();
                IReadOnlyDictionary<string, string?>? capturedParams = null;
                injectedValidator
                    .EnforceEphemeralInvariants(manifest, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<bool>())
                    .Returns(callInfo => realValidator.EnforceEphemeralInvariants(
                        manifest,
                        callInfo.ArgAt<IReadOnlyDictionary<string, string?>>(1),
                        callInfo.ArgAt<bool>(2)));
                injectedValidator
                    .Validate(manifest, Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<bool>(), Arg.Any<bool>())
                    .Returns(callInfo =>
                    {
                        capturedParams = callInfo.ArgAt<IReadOnlyDictionary<string, string?>>(1);
                        return new ParameterValidationResult(true, Array.Empty<ParameterValidationError>());
                    });
                var errors = new List<string>();
                var logger = CreateMockLogger();
                logger.When(l => l.Error(Arg.Any<string>())).Do(ci => errors.Add(ci.Arg<string>()));
                logger.When(l => l.Error(Arg.Any<Exception>(), Arg.Any<string>())).Do(ci => errors.Add($"{ci.Arg<string>()}: {ci.Arg<Exception>()}"));
                var scriptGroup = new ScriptGroup
                {
                    TerraformSourceType = TerraformSourceType.Catalog,
                    TerraformTemplateName = "sample-mod",
                    TerraformTemplateVersion = "1.0.0",
                    ScriptsLocation = sourceDir,
                    TerraformStateStorageAccount = "stvalid01",
                    TerraformStateContainerName = "tfstate",
                    TerraformStateKey = "proj/comp/env.tfstate",
                    TerraformStateSubscriptionId = "11111111-1111-1111-1111-111111111111",
                    TerraformGitBranch = "main",
                    TerraformResolvedGitSha = "approved-sha",
                    CommonProperties = new Dictionary<string, VariableValue>
                    {
                        [TerraformProcessor.IsEphemeralPropertyName] = new() { Value = "true", Type = typeof(string) },
                        ["allowed_cidrs"] = new() { Value = new[] { "10.0.0.0/24", "10.0.1.0/24" }, Type = typeof(string[]) },
                        ["enable_audit"] = new() { Value = true, Type = typeof(bool) },
                        ["node_count"] = new() { Value = 3, Type = typeof(int) },
                        ["termination_protection"] = new() { Value = true, Type = typeof(bool) },
                        ["service_termination_protection"] = new() { Value = "true", Type = typeof(string) }
                    }
                };

                var pipe = new StubPipeClient(scriptGroup);

                var processor = new RecordingProcessor(root, logger, pipe, catalog, injectedValidator);
                var planPath = Path.Join(root, "plan.bin");
                var planTextPath = Path.Join(root, "plan.txt");
                var lockPath = Path.Join(root, "lock.hcl");

                Assert.IsTrue(await processor.PreparePlanAsync("pipe", 1, planPath, planTextPath, lockPath, CancellationToken.None), string.Join(" | ", errors));

                injectedValidator.Received(1).EnforceEphemeralInvariants(manifest, Arg.Any<IReadOnlyDictionary<string, string?>>(), true);
                injectedValidator.Received(1).Validate(manifest, Arg.Any<IReadOnlyDictionary<string, string?>>(), true, false);
                Assert.IsNotNull(capturedParams);
                Assert.AreEqual("false", capturedParams["termination_protection"]);
                Assert.AreEqual("false", capturedParams["service_termination_protection"]);
                Assert.AreEqual("true", capturedParams["enable_audit"]);
                Assert.AreEqual("3", capturedParams["node_count"]);

                // Non-string original VariableValue types are preserved in terraform.tfvars (not stringified into "System.String[]")
                var tfvars = processor.PlannedSource["terraform.tfvars"];
                Assert.Contains("10.0.0.0/24", tfvars);
                Assert.DoesNotContain("System.String[]", tfvars);
                Assert.Contains("enable_audit = true", tfvars);
                Assert.Contains("node_count = 3", tfvars);
                Assert.Contains("termination_protection = false", tfvars);
                Assert.Contains("service_termination_protection = false", tfvars);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [TestMethod]
        public async Task Program_RunAsync_CoversPlanApplyDestroyErrorsAndDispatch()
        {
            // ParseRequestIdFromPipeName
            Assert.AreEqual(42, Program.ParseRequestIdFromPipeName("dorc-tf-42"));
            Assert.ThrowsExactly<FormatException>(() => Program.ParseRequestIdFromPipeName("dorc-tf-notanumber"));

            // ResolveCatalogManifestsDirectory
            var emptyCfg = new ConfigurationBuilder().Build();
            Assert.AreEqual(
                Path.Join(AppContext.BaseDirectory, "stock-modules-manifests"),
                Program.ResolveCatalogManifestsDirectory(emptyCfg));

            var configuredCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Terraform:Catalog:ManifestsDirectory"] = @"C:\custom\manifests" })
                .Build();
            Assert.AreEqual(@"C:\custom\manifests", Program.ResolveCatalogManifestsDirectory(configuredCfg));

            // Default bootstrap factories smoke test
            var mockRunnerLogger = CreateMockLogger();
            Assert.IsInstanceOfType<ScriptGroupFileReader>(
                RunnerBootstrap.Default.CreateScriptGroupReader(new Options { UseFile = true }, NullLogger.Instance));
            Assert.IsInstanceOfType<ScriptGroupPipeClient>(
                RunnerBootstrap.Default.CreateScriptGroupReader(new Options { UseFile = false, ServerSid = "S-1-5-18" }, NullLogger.Instance));
            Assert.IsInstanceOfType<TerraformProcessor>(
                RunnerBootstrap.Default.CreateProcessor(mockRunnerLogger, new StubPipeClient(new ScriptGroup()), Directory.GetCurrentDirectory(), null));

            // DispatchOperationAsync covers all 4 operations + unknown operation fallback
            var processor = Substitute.For<ITerraformProcessor>();
            processor.PreparePlanAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);
            processor.ExecuteConfirmedPlanAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(true);

            var baseOpts = new Options
            {
                PipeName = "pipe-1",
                PlanFilePath = "plan.bin",
                PlanContentFilePath = "plan.txt",
                LockFilePath = "lock.hcl",
                AppliedResourcesFilePath = "applied.json",
                SourceArchiveFilePath = "src.zip"
            };
            baseOpts.Operation = (int)TerraformRunnerOperations.CreatePlan;
            Assert.IsTrue(await Program.DispatchOperationAsync(processor, baseOpts, 1, CancellationToken.None));
            baseOpts.Operation = (int)TerraformRunnerOperations.ApplyPlan;
            Assert.IsTrue(await Program.DispatchOperationAsync(processor, baseOpts, 1, CancellationToken.None));
            baseOpts.Operation = (int)TerraformRunnerOperations.CreateDestroyPlan;
            Assert.IsTrue(await Program.DispatchOperationAsync(processor, baseOpts, 1, CancellationToken.None));
            baseOpts.Operation = (int)TerraformRunnerOperations.ApplyDestroyPlan;
            Assert.IsTrue(await Program.DispatchOperationAsync(processor, baseOpts, 1, CancellationToken.None));
            baseOpts.Operation = 999;
            Assert.IsFalse(await Program.DispatchOperationAsync(processor, baseOpts, 1, CancellationToken.None));

            // RunAsync with fake bootstrap
            var writtenLines = new List<string>();
            var readKeyCount = 0;
            var cfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Terraform:DefaultSubscriptionId"] = "sub-1" })
                .Build();

            RunnerBootstrap BuildBootstrap(bool interactive = false) => new(
                LoadConfiguration: () => cfg,
                InitializeLogger: (_, _) => (mockRunnerLogger, "runner.log"),
                CreateScriptGroupReader: (_, _) => new StubPipeClient(new ScriptGroup()),
                CreateProcessor: (_, _, _, _) => processor,
                GetProcessOwner: _ => "TEST\\runner",
                IsUserInteractive: () => interactive,
                ReadKey: () => readKeyCount++,
                WriteLine: line => writtenLines.Add(line));

            // Invalid CLI args -> exit -1
            Assert.AreEqual(-1, await Program.RunAsync(["--unknown-arg"], BuildBootstrap()));

            // Plan success (0)
            var planArgs = new[] { "-p", "pipe-123", "-l", "log.txt", "-t", "plan.bin", "-c", "plan.txt", "-k", "lock.hcl", "-o", "1", "-f" };
            Assert.AreEqual(0, await Program.RunAsync(planArgs, BuildBootstrap(interactive: true)));
            Assert.IsNotEmpty(writtenLines);

            // Plan failure (1)
            processor.PreparePlanAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(false);
            Assert.AreEqual(1, await Program.RunAsync(planArgs, BuildBootstrap()));

            // Apply success (0) & failure (1)
            var applyArgs = new[] { "-p", "pipe-456", "-l", "log.txt", "-t", "plan.bin", "-k", "lock.hcl", "-r", "applied.json", "-z", "src.zip", "-o", "2" };
            Assert.AreEqual(0, await Program.RunAsync(applyArgs, BuildBootstrap()));

            processor.ExecuteConfirmedPlanAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns(false);
            Assert.AreEqual(1, await Program.RunAsync(applyArgs, BuildBootstrap()));

            // Exception inside processor -> caught, logged, returns -1
            processor.ExecuteConfirmedPlanAsync(
                Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
                .Returns<Task<bool>>(_ => throw new InvalidOperationException("boom"));
            Assert.AreEqual(-1, await Program.RunAsync(applyArgs, BuildBootstrap()));
            mockRunnerLogger.Received().Error(Arg.Is<Exception>(ex => ex.Message == "boom"), Arg.Is<string>(s => s.Contains("Terraform runner execution")));
        }
    }
}
