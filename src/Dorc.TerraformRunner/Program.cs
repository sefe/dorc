using System;
using System.Diagnostics;
using System.Management;
using System.Threading;
using CommandLine;
using Dorc.ApiModel.Constants;
using Dorc.Runner.Logger;
using Dorc.Terraform.Catalog;
using Dorc.TerraformRunner.CodeSources;
using Dorc.TerraformRunner.Logging;
using Dorc.TerraformRunner.Pipes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dorc.TerraformRunner
{
    internal sealed record RunnerBootstrap(
        Func<IConfigurationRoot> LoadConfiguration,
        Func<string, IConfigurationRoot, (IRunnerLogger Logger, string LogFileName)> InitializeLogger,
        Func<Options, ILogger, IScriptGroupPipeClient> CreateScriptGroupReader,
        Func<IRunnerLogger, IScriptGroupPipeClient, string, string?, ITerraformProcessor> CreateProcessor,
        Func<int, string> GetProcessOwner,
        Func<bool> IsUserInteractive,
        Action ReadKey,
        Action<string> WriteLine)
    {
        public static RunnerBootstrap Default { get; } = new(
            LoadConfiguration: () => new ConfigurationBuilder()
                .AddJsonFile("appsettings.json")
                .AddJsonFile("loggerSettings.json", optional: false)
                .Build(),
            InitializeLogger: (logPath, config) =>
            {
                var loggerRegistry = new LoggerRegistry();
                var logger = loggerRegistry.InitializeLogger(logPath, config);
                return (logger, loggerRegistry.LogFileName);
            },
            CreateScriptGroupReader: (opts, fileLogger) => opts.UseFile
                ? new ScriptGroupFileReader(fileLogger)
                : new ScriptGroupPipeClient(fileLogger, opts.ServerSid),
            CreateProcessor: (runnerLogger, scriptGroupReader, catalogManifestsDir, defaultSubscriptionId) =>
            {
                var templateCatalog = new GitTemplateCatalog(
                    catalogManifestsDir,
                    new TypedLoggerAdapter<GitTemplateCatalog>(runnerLogger.FileLogger));
                return new TerraformProcessor(
                    runnerLogger,
                    scriptGroupReader,
                    templateCatalog,
                    new TerraformCodeSourceProviderFactory(runnerLogger, templateCatalog),
                    defaultSubscriptionId,
                    parameterValidator: new ParameterValidator());
            },
            GetProcessOwner: Program.GetProcessOwner,
            IsUserInteractive: () => Environment.UserInteractive,
            ReadKey: () => Console.ReadKey(),
            WriteLine: Console.WriteLine);
    }

    internal class Program
    {
        internal static RunnerBootstrap ActiveBootstrap { get; set; } = RunnerBootstrap.Default;

        static Program()
        {
            AppDomain.CurrentDomain.UnhandledException +=
                CurrentDomain_UnhandledException;
        }

        internal static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            throw new Exception((e.IsTerminating ? "Terminating" : "Non-terminating") +
                                " UnhandledException in Runner: " + e.ExceptionObject + ". Sender: " + sender);
        }

        internal static Task<int> Main(string[] args) => RunAsync(args, ActiveBootstrap);

        internal static async Task<int> RunAsync(string[] args, RunnerBootstrap? bootstrap = null)
        {
            var env = bootstrap ?? RunnerBootstrap.Default;
            IRunnerLogger? runnerLogger = null;
            var exitCode = 1;
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancelHandler = (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            using var stopWatching = new CancellationTokenSource();
            Task? cancellationWatcher = null;

            try
            {
                var arguments = Parser.Default.ParseArguments<Options>(args);
                if (arguments.Tag != ParserResultType.Parsed)
                {
                    foreach (var error in arguments.Errors)
                    {
                        env.WriteLine(error.ToString()!);
                    }

                    if (env.IsUserInteractive())
                    {
                        env.ReadKey();
                    }

                    exitCode = -1;
                    return exitCode;
                }

                var options = arguments.Value;
                cancellationWatcher = WatchCancellationAsync(
                    options.PlanFilePath + ".cancel",
                    cancellation,
                    stopWatching.Token);

                var config = env.LoadConfiguration();
                var (initializedLogger, logFileName) = env.InitializeLogger(options.LogPath, config);
                runnerLogger = initializedLogger;

                var fileLogger = runnerLogger.FileLogger;
                var requestId = ParseRequestIdFromPipeName(options.PipeName);
                var dorcPath = logFileName.Replace("c:", @"\\" + Environment.GetEnvironmentVariable("COMPUTERNAME"));
                fileLogger.LogInformation(
                    "Logger Started for pipeline {PipeName}: request Id {RequestId} formatted path to logs {LogPath}",
                    options.PipeName,
                    requestId,
                    dorcPath);

                var owner = env.GetProcessOwner(Environment.ProcessId);
                fileLogger.LogInformation("Runner process is started on behalf of the user: {Owner}", owner);

                var idx = 0;
                foreach (var s in args)
                {
                    fileLogger.LogInformation("args[{Index}]: {Arg}", idx++, s);
                }

                if (options.UseFile)
                {
                    fileLogger.LogDebug("Using file instead of pipes");
                }

                var scriptGroupReader = env.CreateScriptGroupReader(options, fileLogger);
                var catalogManifestsDir = ResolveCatalogManifestsDirectory(config);
                var defaultSubscriptionId = config.GetSection("Terraform")["DefaultSubscriptionId"];

                var terraformProcessor = env.CreateProcessor(
                    runnerLogger,
                    scriptGroupReader,
                    catalogManifestsDir,
                    defaultSubscriptionId);
                var result = await DispatchOperationAsync(terraformProcessor, options, requestId, cancellation.Token);
                exitCode = result && !cancellation.IsCancellationRequested ? 0 : 1;
                return exitCode;
            }
            catch (Exception ex)
            {
                runnerLogger?.Error(ex, "Exception occurred during Terraform runner execution.");
                exitCode = -1;
                return exitCode;
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
                stopWatching.Cancel();
                if (cancellationWatcher is not null)
                {
                    await cancellationWatcher;
                }

                FinalizeProgram(runnerLogger, exitCode);
            }
        }

        internal static int ParseRequestIdFromPipeName(string pipeName) =>
            int.Parse(pipeName.Substring(pipeName.LastIndexOf("-", StringComparison.Ordinal) + 1));

        internal static string ResolveCatalogManifestsDirectory(IConfiguration config)
        {
            var configuredManifestsDir = config.GetSection("Terraform:Catalog")["ManifestsDirectory"];
            return string.IsNullOrWhiteSpace(configuredManifestsDir)
                ? Path.Join(AppContext.BaseDirectory, "stock-modules-manifests")
                : configuredManifestsDir;
        }

        internal static Task<bool> DispatchOperationAsync(
            ITerraformProcessor terraformProcessor,
            Options options,
            int requestId,
            CancellationToken cancellationToken)
        {
            return options.TerraformRunnerOperation switch
            {
                TerraformRunnerOperations.CreatePlan => terraformProcessor.PreparePlanAsync(
                    options.PipeName, requestId, options.PlanFilePath, options.PlanContentFilePath, options.LockFilePath, cancellationToken),
                TerraformRunnerOperations.ApplyPlan => terraformProcessor.ExecuteConfirmedPlanAsync(
                    options.PipeName, requestId, options.PlanFilePath, options.LockFilePath, options.AppliedResourcesFilePath, options.SourceArchiveFilePath, cancellationToken),
                TerraformRunnerOperations.CreateDestroyPlan => terraformProcessor.PreparePlanAsync(
                    options.PipeName, requestId, options.PlanFilePath, options.PlanContentFilePath, options.LockFilePath, cancellationToken, isDestroy: true),
                TerraformRunnerOperations.ApplyDestroyPlan => terraformProcessor.ExecuteConfirmedPlanAsync(
                    options.PipeName, requestId, options.PlanFilePath, options.LockFilePath, options.AppliedResourcesFilePath, options.SourceArchiveFilePath, cancellationToken, isDestroy: true),
                _ => Task.FromResult(false)
            };
        }

        internal static async Task WatchCancellationAsync(string markerPath,
            CancellationTokenSource operation, CancellationToken stopWatching)
        {
            try
            {
                while (!stopWatching.IsCancellationRequested)
                {
                    if (File.Exists(markerPath))
                    {
                        operation.Cancel();
                        return;
                    }
                    await Task.Delay(200, stopWatching);
                }
            }
            catch (OperationCanceledException) when (stopWatching.IsCancellationRequested) { }
        }

        internal static void FinalizeProgram(IRunnerLogger? logger, int exitCode)
        {
            logger?.FileLogger.LogInformation(RunnerConstants.StandardStreamEndString);
            logger?.FlushLogMessages();
            logger?.FileLogger.LogInformation("Program Exiting with code {ExitCode}", exitCode);
        }

        public static string GetProcessOwner(int processId)
        {
            string query = "Select * From Win32_Process Where ProcessID = " + processId;
            using ManagementObjectSearcher searcher = new ManagementObjectSearcher(query);
            ManagementObjectCollection processList = searcher.Get();

            foreach (ManagementObject obj in processList)
            {
                string[] argList = new string[] { string.Empty, string.Empty };
                int returnVal = Convert.ToInt32(obj.InvokeMethod("GetOwner", argList));
                if (returnVal == 0)
                {
                    return argList[1] + "\\" + argList[0];
                }
            }

            return "NO OWNER";
        }
    }
}