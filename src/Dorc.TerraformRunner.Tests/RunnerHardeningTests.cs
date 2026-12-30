using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Runner.Logger;
using Dorc.Terraform.Catalog;
using Dorc.TerraformRunner.CodeSources;
using Dorc.TerraformRunner.Pipes;
using Dorc.TerraformRunner.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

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

        private static IRunnerLogger CreateMockLogger()
        {
            var logger = Substitute.For<IRunnerLogger>();
            logger.FileLogger.Returns(NullLogger.Instance);
            return logger;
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
                    .Validate(
                        manifest,
                        Arg.Any<IReadOnlyDictionary<string, string?>>(),
                        Arg.Any<bool>(),
                        Arg.Any<bool>(),
                        Arg.Any<IReadOnlyCollection<string>?>())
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
                injectedValidator.Received(1).Validate(
                    manifest,
                    Arg.Any<IReadOnlyDictionary<string, string?>>(),
                    true,
                    false,
                    Arg.Any<IReadOnlyCollection<string>?>());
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
        public async Task TerraformProcessor_PassesInheritedSharedHostsAndAllowsNonEphemeralDvCreateService()
        {
            var root = Path.Join(Directory.GetCurrentDirectory(), "hardening-host-" + Guid.NewGuid().ToString("N"));
            var sourceDir = Path.Join(root, "source");
            Directory.CreateDirectory(sourceDir);
            File.WriteAllText(Path.Join(sourceDir, "main.tf"), "# module");
            try
            {
                var manifest = new TerraformTemplateManifest(
                    "host-mod",
                    "1.0.0",
                    new TerraformTemplateSource("shared-folder", sourceDir, "v1"),
                    [
                        new TerraformTemplateParameter("create_service", TerraformParameterType.Bool, false, null, "true", null, null, null, null),
                        new TerraformTemplateParameter("service_name", TerraformParameterType.String, false, null, null, null, null, null, null),
                        new TerraformTemplateParameter("environment_tier", TerraformParameterType.String, false, null, null, null, null, null, null)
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
                catalog.GetAsync("host-mod", "1.0.0", Arg.Any<CancellationToken>()).Returns(manifest);
                var validator = new ParameterValidator();

                ScriptGroup BuildGroup(Dictionary<string, VariableValue> props) => new()
                {
                    TerraformSourceType = TerraformSourceType.Catalog,
                    TerraformTemplateName = "host-mod",
                    TerraformTemplateVersion = "1.0.0",
                    ScriptsLocation = sourceDir,
                    TerraformStateStorageAccount = "stvalid01",
                    TerraformStateContainerName = "tfstate",
                    TerraformStateKey = "proj/comp/env.tfstate",
                    TerraformStateSubscriptionId = "11111111-1111-1111-1111-111111111111",
                    TerraformGitBranch = "main",
                    TerraformResolvedGitSha = "approved-sha",
                    CommonProperties = props
                };

                // 1. Comma/semicolon-separated DOrcInheritedSharedHostNames rejects create_service=true targeting inherited host
                var inheritedCsvGroup = BuildGroup(new Dictionary<string, VariableValue>
                {
                    [TerraformDestroyOperationConstants.IsEphemeralPropertyName] = new() { Value = "true", Type = typeof(string) },
                    [TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName] = new() { Value = "other-host; parent-pg-eph-01, third-host", Type = typeof(string) },
                    ["create_service"] = new() { Value = true, Type = typeof(bool) },
                    ["service_name"] = new() { Value = "parent-pg-eph-01", Type = typeof(string) }
                });
                var csvProcessor = new RecordingProcessor(root, CreateMockLogger(), new StubPipeClient(inheritedCsvGroup), catalog, validator);
                Assert.IsFalse(await csvProcessor.PreparePlanAsync(
                    "pipe", 1, Path.Join(root, "p1.bin"), Path.Join(root, "p1.txt"), Path.Join(root, "l1.hcl"), CancellationToken.None));

                // 2. JSON-array DOrcInheritedSharedHostNames rejects create_service=true targeting inherited host
                var inheritedJsonGroup = BuildGroup(new Dictionary<string, VariableValue>
                {
                    [TerraformDestroyOperationConstants.IsEphemeralPropertyName] = new() { Value = "true", Type = typeof(string) },
                    [TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName] = new() { Value = "[\"parent-ch-eph-02\"]", Type = typeof(string) },
                    ["create_service"] = new() { Value = true, Type = typeof(bool) },
                    ["service_name"] = new() { Value = "PARENT-CH-EPH-02", Type = typeof(string) }
                });
                var jsonProcessor = new RecordingProcessor(root, CreateMockLogger(), new StubPipeClient(inheritedJsonGroup), catalog, validator);
                Assert.IsFalse(await jsonProcessor.PreparePlanAsync(
                    "pipe", 2, Path.Join(root, "p2.bin"), Path.Join(root, "p2.txt"), Path.Join(root, "l2.hcl"), CancellationToken.None));

                // 3. Non-ephemeral dv with create_service=true and dedicated service_name succeeds
                var dvGroup = BuildGroup(new Dictionary<string, VariableValue>
                {
                    ["create_service"] = new() { Value = true, Type = typeof(bool) },
                    ["environment_tier"] = new() { Value = "dv", Type = typeof(string) },
                    ["service_name"] = new() { Value = "ffs-dv-04-pg", Type = typeof(string) }
                });
                var dvProcessor = new RecordingProcessor(root, CreateMockLogger(), new StubPipeClient(dvGroup), catalog, validator);
                Assert.IsTrue(await dvProcessor.PreparePlanAsync(
                    "pipe", 3, Path.Join(root, "p3.bin"), Path.Join(root, "p3.txt"), Path.Join(root, "l3.hcl"), CancellationToken.None));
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
