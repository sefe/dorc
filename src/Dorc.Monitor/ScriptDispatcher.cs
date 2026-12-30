using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.Core.Configuration;
using Dorc.Monitor.Pipes;
using Dorc.PersistentData.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using System.Text;
using System.Text.Json;
using Dorc.Monitor.RunnerProcess;
using Dorc.Monitor.RunnerProcess.Interop.Windows.Kernel32;
using Dorc.Kafka.Events.Publisher;

namespace Dorc.Monitor
{
    public class ScriptDispatcher : IScriptDispatcher
    {
        private string ProdDeployUsernamePropertyName = "DORC_ProdDeployUsername";   
        private string ProdDeployPasswordPropertyName = "DORC_ProdDeployPassword";   
        private string NonProdDeployUsernamePropertyName = "DORC_NonProdDeployUsername";   
        private string NonProdDeployPasswordPropertyName = "DORC_NonProdDeployPassword";   

        private readonly ILogger logger;
        private readonly IDeploymentRequestProcessesPersistentSource processesPersistentSource;
        private readonly IConfigValuesPersistentSource _configValuesPersistentSource;
        private readonly IScriptGroupPipeServer scriptGroupPipeServer;
        private readonly IConfigurationSettings configurationSettingsEngine;
        private readonly IRequestsPersistentSource requestsPersistentSource;
        private readonly IScriptScopeConfigValues _scriptScopeConfigValues;
        private readonly IPropertiesPersistentSource? propertiesPersistentSource;
        private readonly IPowerShellEvidenceCapture evidenceCapture;

        private bool isScriptExecutionSuccessful; // This field is needed to be instance-wide since Runner process errors are processed as instance-wide events.

        private StringBuilder componentResultLogBuilder = new StringBuilder();

        public ScriptDispatcher(
            IDeploymentRequestProcessesPersistentSource processesPersistentSource,
            IConfigValuesPersistentSource configValuesPersistentSource,
            ILogger<ScriptDispatcher> logger,
            IScriptGroupPipeServer scriptGroupPipeServer,
            IConfigurationSettings configurationSettingsEngine,
            IRequestsPersistentSource requestsPersistentSource,
            IScriptScopeConfigValues scriptScopeConfigValues,
            IPowerShellEvidenceCapture evidenceCapture = null,
            IPropertiesPersistentSource? propertiesPersistentSource = null)
        {
            this.processesPersistentSource = processesPersistentSource;
            this._configValuesPersistentSource = configValuesPersistentSource;
            this.logger = logger;
            this.scriptGroupPipeServer = scriptGroupPipeServer;
            this.configurationSettingsEngine = configurationSettingsEngine;
            this.requestsPersistentSource = requestsPersistentSource;
            this._scriptScopeConfigValues = scriptScopeConfigValues;
            this.evidenceCapture = evidenceCapture ?? new PowerShellEvidenceCapture();
            this.propertiesPersistentSource = propertiesPersistentSource;
        }

        public bool Dispatch(string scriptsLocation,
            ScriptApiModel script,
            IDictionary<string, VariableValue> properties,
            int requestId,
            int deploymentRequestId,
            bool isProduction,
            string environmentName,
            StringBuilder componentResultLogBuilder,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            isScriptExecutionSuccessful = true;

            this.componentResultLogBuilder = componentResultLogBuilder;

            var processCredentials = GetProcessCredentials(isProduction, environmentName);
            string processAccountName = processCredentials.Item1;
            string processAccountPassword = processCredentials.Item2;
            if (string.IsNullOrEmpty(processAccountName)
                || string.IsNullOrEmpty(processAccountPassword))
            {
                logger.LogError($"Unable to find a valid DOrc Username or Password for environment '{environmentName}'.");

                isScriptExecutionSuccessful = false;
                return isScriptExecutionSuccessful;
            }

            IList<ScriptGroup> scriptGroups = GetScriptsGroupedByPowerShellVersion(
                script,
                scriptsLocation,
                properties,
                deploymentRequestId);

            var domainName = configurationSettingsEngine.GetConfigurationDomainNameIntra();
            var requestRecord = requestsPersistentSource.GetRequest(requestId);
            var sensitivePropertyNames = RequestPropertyRedaction
                .GetSensitivePropertyNames(requestRecord?.RequestDetails ?? string.Empty)
                .Concat((propertiesPersistentSource?.GetAllProperties() ?? Enumerable.Empty<PropertyApiModel>())
                    .Where(p => p.Secure && !string.IsNullOrWhiteSpace(p.Name))
                    .Select(p => p.Name))
                .Concat((_configValuesPersistentSource.GetAllConfigValues(false) ?? Enumerable.Empty<ConfigValueApiModel>())
                    .Where(c => c.Secure && !string.IsNullOrWhiteSpace(c.Key))
                    .Select(c => c.Key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var ordinalOffset = 0;
            foreach (ScriptGroup scriptGroup in scriptGroups)
            {
                //Create named pipe server for each process that is for each script group
                using (var pipeCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    string startedScriptGroupPipeName = $"DOrcMonitor-{HostInstanceId.Value}-{requestId}";

                    // The script group is made available to the account the Runner will be
                    // started as, taken from the same credential resolution that builds the
                    // process security context below rather than assumed to be the Monitor's
                    // own identity.
                    var readerIdentity = new ScriptGroupReaderIdentity(domainName, processAccountName);
                    scriptGroup.SourceBuildIdentity = requestRecord?.BuildNumber;
                    scriptGroup.SensitivePropertyNames = sensitivePropertyNames;
                    evidenceCapture.Prepare(scriptGroup, script.Revision, requestId,
                        ordinalOffset, readerIdentity.QualifiedAccountName);
                    ordinalOffset += scriptGroup.ScriptProperties.Count;

                    Exception? dispatchFailure = null;
                    try
                    {
                        Task scriptGroupPipeTask = scriptGroupPipeServer.Start(
                                startedScriptGroupPipeName,
                                scriptGroup,
                                readerIdentity,
                                pipeCancellationTokenSource.Token);
                        logger.LogInformation($"Server named pipe with the name '{startedScriptGroupPipeName}' has started.");

                        var contextBuilder = new ProcessSecurityContextBuilder(logger)
                        {
                            UserName = processAccountName,
                            Domain = domainName,
                            Password = processAccountPassword
                        };

                        using (var securityContext = contextBuilder.Build())
                        {
                            var runnerLogPathSetting = configurationSettingsEngine.GetRunnerLogPath()
                                ?? new ConfigurationBuilder().AddJsonFile("appsettings.json").Build().GetSection("AppSettings")["RunnerLogPath"]!;
                            var runnerLogPath = runnerLogPathSetting + $"\\{startedScriptGroupPipeName}.txt";
                            var uncLogPath = runnerLogPath.Replace("c:", @"\\" + System.Environment.GetEnvironmentVariable("COMPUTERNAME"));

                            requestsPersistentSource.UpdateUncLogPath(requestId, uncLogPath);

                            var processStarter = new RunnerProcessStarter(logger)
                            {
                                RunnerExecutableFullName = GetDeploymentRunnerFileFullName(
                                    scriptGroup.PowerShellVersionNumber),
                                ScriptGroupPipeName = startedScriptGroupPipeName,
                                RunnerLogPath = runnerLogPath
                            };

                            try
                            {
                                Interop.Kernel32.STARTUPINFO startupInfo = new ProcessStartupInfoBuilder(logger).Build();
                                logger.LogInformation("Starting Runner process.");

                                cancellationToken.ThrowIfCancellationRequested();

                                var process = processStarter.Start(startupInfo, securityContext);
                                try
                                {
                                    processesPersistentSource.AssociateProcessWithRequest((int)process.Id, requestId);

                                    if (cancellationToken.IsCancellationRequested)
                                    {
                                        logger.LogDebug("Trying to terminate the Runner process.");
                                        process.Kill();
                                        logger.LogInformation("The Runner process is terminated.");
                                        throw new OperationCanceledException("The Runner process is terminated.");
                                    }

                                    logger.LogDebug("Waiting for process to exit.");
                                    using var killOnCancel = cancellationToken.Register(() =>
                                    {
                                        // This callback can fire SYNCHRONOUSLY on the Kafka
                                        // rebalance/poll thread: when a distributed lock is lost,
                                        // KafkaLockCoordinator cancels LockLostToken inline, and this
                                        // token is linked to it (DeploymentRequestStateProcessor).
                                        // process.Kill() can block on a slow/zombie child, and blocking
                                        // the poll thread past max.poll.interval.ms fences the lock
                                        // consumer and stalls distributed locking fleet-wide (audit CR#1).
                                        // Offload the blocking termination so the cancellation callback
                                        // returns immediately — honouring the "callbacks on LockLostToken
                                        // must be fast/non-blocking" contract documented in
                                        // KafkaLockCoordinator. Use a DEDICATED thread, not Task.Run: under
                                        // thread-pool saturation a queued Kill could run arbitrarily late,
                                        // leaving a runaway Runner executing deployment work after the
                                        // distributed lock was lost (audit round-2 #6). A dedicated thread
                                        // runs promptly regardless of pool state.
                                        logger.LogInformation("Cancellation requested — terminating Runner process for request ID '{RequestId}'.", requestId);
                                        var killThread = new Thread(() =>
                                        {
                                            try
                                            {
                                                process.Kill();
                                            }
                                            catch (InvalidOperationException ex)
                                            {
                                                logger.LogDebug(ex, "Failed to terminate Runner process (it has already exited).");
                                            }
                                            catch (System.ComponentModel.Win32Exception ex)
                                            {
                                                logger.LogDebug(ex, "Failed to terminate Runner process (the operating system refused the termination).");
                                            }
                                            catch (NotSupportedException ex)
                                            {
                                                logger.LogDebug(ex, "Failed to terminate Runner process (termination is not supported for it).");
                                            }
                                            catch (SystemException ex)
                                            {
                                                // This runs on a dedicated thread: anything that escapes it
                                                // terminates the Monitor. The three cases above are what
                                                // Process.Kill documents; this is the backstop that keeps an
                                                // undocumented one from taking the service down with it.
                                                logger.LogWarning(ex, "Failed to terminate Runner process.");
                                            }
                                        })
                                        {
                                            IsBackground = true,
                                            Name = $"runner-kill-{requestId}"
                                        };
                                        killThread.Start();
                                    });
                                    var resultCode = process.WaitForExit();
                                    logger.LogInformation($"Runner finished for request ID '{requestId}' with result code [{resultCode}]");

                                    cancellationToken.ThrowIfCancellationRequested();

                                    if (resultCode == RunnerProcess.RunnerProcess.ProcessTerminatedExitCode)
                                    {
                                        logger.LogInformation("The Runner process is terminated.");
                                        throw new OperationCanceledException("The Runner process is terminated.");
                                    }
                                    else if (resultCode != 0)
                                    {
                                        isScriptExecutionSuccessful = false;
                                        logger.LogError($"Runner process for request ID '{requestId}' exited with non-zero exit code {resultCode}.");
                                    }
                                    else
                                    {
                                        logger.LogInformation($"Runner process for request ID '{requestId}' completed successfully.");
                                    }
                                }
                                finally
                                {
                                    pipeCancellationTokenSource.Cancel();
                                    processesPersistentSource.RemoveProcess((int)process.Id);
                                    process.Dispose();
                                }
                            }
                            catch (Exception e)
                            {
                                pipeCancellationTokenSource.Cancel();
                                logger.LogError($"Exception is thrown while operating with the Runner process. Exception: {e}");
                                throw;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        dispatchFailure = e;
                        throw;
                    }
                    finally
                    {
                        // The bundle carries the resolved deployment properties, secrets
                        // included. It is needed for the span of one Runner process, so it
                        // is withdrawn as soon as that process is gone - on the failure and
                        // cancellation paths as much as the successful one.
                        scriptGroupPipeServer.Expire(startedScriptGroupPipeName);
                        // Evidence was allocated before the Runner was launched, so it is
                        // ingested here even when the launch itself failed; otherwise the
                        // restricted directory leaks and the failure leaves no evidence rows.
                        isScriptExecutionSuccessful &= IngestEvidence(scriptGroup, dispatchFailure);
                    }
                }
            }

            return isScriptExecutionSuccessful;
        }

        // An evidence persistence failure must surface when the dispatch itself
        // succeeded, but it must not replace the original failure (notably an
        // OperationCanceledException) when the dispatch had already failed.
        private bool IngestEvidence(ScriptGroup scriptGroup, Exception? dispatchFailure)
        {
            try
            {
                return evidenceCapture.Ingest(scriptGroup, requestsPersistentSource);
            }
            catch (Exception e) when (dispatchFailure != null)
            {
                logger.LogError(e,
                    "PowerShell evidence for result ID '{ResultId}' could not be persisted after the dispatch failed; the restricted evidence directory '{Directory}' is retained.",
                    scriptGroup.DeployResultId, scriptGroup.PowerShellEvidenceDirectory);
                return false;
            }
        }

        private IList<ScriptGroup> GetScriptsGroupedByPowerShellVersion(
            ScriptApiModel script,
            string scriptsLocation,
            IDictionary<string, VariableValue> properties,
            int deploymentResultId)
        {
            IList<ScriptGroup> scriptGroups = new List<ScriptGroup>();

            ScriptGroup? previousScriptGroup = null;
            var scriptApiModel = script;

            var commonProperties = WithheldKeysRemoved(properties);

            {
                if (previousScriptGroup == null
                    || !scriptApiModel.PowerShellVersionNumber.Equals(previousScriptGroup.PowerShellVersionNumber))
                {
                    ScriptGroup scriptGroup = new ScriptGroup()
                    {
                        ID = Guid.NewGuid(),
                        DeployResultId = deploymentResultId,
                        PowerShellVersionNumber = scriptApiModel.PowerShellVersionNumber,
                        ScriptsLocation = scriptsLocation,
                        CommonProperties = commonProperties,
                        ScriptProperties = new List<ScriptProperties>()
                    };

                    scriptGroups.Add(scriptGroup);
                    previousScriptGroup = scriptGroup;
                }

                previousScriptGroup.ScriptProperties.Add(new ScriptProperties()
                {
                    ScriptPath = ExtractPath(scriptsLocation, scriptApiModel),
                    Properties = WithheldKeysRemoved(ExtractProperties(scriptApiModel, commonProperties))
                });
            }

            return scriptGroups;
        }

        /// <summary>
        /// The second place the withheld keys are excluded, and deliberately not the only one.
        ///
        /// They are already excluded where configuration values become properties. This catches
        /// anything that reached the property set by another route - an environment property, a
        /// request-supplied value, or a JSON script's GenericArguments bearing the same name -
        /// before it is serialised into the script group and handed to a Runner. The script group
        /// is the artefact that crosses the process boundary, so it is the right place for the
        /// invariant to hold rather than be assumed.
        /// </summary>
        private IDictionary<string, VariableValue> WithheldKeysRemoved(
            IDictionary<string, VariableValue> properties)
        {
            var withheld = properties.Keys.Where(_scriptScopeConfigValues.IsWithheld).ToList();

            if (withheld.Count == 0)
            {
                return properties;
            }

            logger.LogWarning(
                "Removed {Count} withheld key(s) from the script group before dispatch: {Keys}."
                + " These reached the property set by a route other than configuration values.",
                withheld.Count,
                string.Join(", ", withheld));

            return properties
                .Where(property => !_scriptScopeConfigValues.IsWithheld(property.Key))
                .ToDictionary(property => property.Key, property => property.Value);
        }

        private (string, string) GetProcessCredentials(bool isProduction, string environmentName)
        {
            if (isProduction)
            {
                return (GetConfigValue(ProdDeployUsernamePropertyName),
                    GetConfigValue(ProdDeployPasswordPropertyName));
            }

            return (GetConfigValue(NonProdDeployUsernamePropertyName),
                GetConfigValue(NonProdDeployPasswordPropertyName));
        }

        private string GetDeploymentRunnerFileFullName(
            string powerShellVersionNumber)
        {
            string deploymentRunnerPath;

            if (string.IsNullOrEmpty(powerShellVersionNumber)
                || powerShellVersionNumber.Equals(PowerShellVersion.V5_1.ToVersionString()))     
            {
                deploymentRunnerPath = configurationSettingsEngine.GetDotNetFrameworkDeploymentRunnerPath()
                    ?? new ConfigurationBuilder().AddJsonFile("appsettings.json").Build().GetSection("AppSettings")["DotNetFrameworkDeploymentRunnerPath"]!;
            }
            else
            {
                deploymentRunnerPath = configurationSettingsEngine.GetDotNetCoreDeploymentRunnerPath()
                    ?? new ConfigurationBuilder().AddJsonFile("appsettings.json").Build().GetSection("AppSettings")["DotNetCoreDeploymentRunnerPath"]!;
            }

            if (!File.Exists(deploymentRunnerPath))
            {
                logger.LogError($"Runner with the path '{deploymentRunnerPath}' is NOT found.");
                throw new InvalidOperationException("Specified DeploymentRunnerPath does not exist");
            }
            var fileInfo = new FileInfo(deploymentRunnerPath);

            logger.LogInformation($"Runner with the file full name '{fileInfo.FullName}' is chosen.");

            return fileInfo.FullName;
        }

        private string GetConfigValue(string configValue)
        {
            if (string.IsNullOrEmpty(configValue))
                throw new ApplicationException($"Config value name is empty, should have a value"); 
            return _configValuesPersistentSource.GetConfigValue(configValue);
        }


        private string ExtractPath(string scriptsLocation, ScriptApiModel scriptApiModel)
        {
            if (!scriptApiModel.IsPathJSON)
            {
                return Path.Combine(scriptsLocation, scriptApiModel.Path);
            }

            logger.LogInformation("Found a JSON script path.");

            var deserializeObject = JsonSerializer.Deserialize<JSONPath>(scriptApiModel.Path);

            if (deserializeObject == null)
            {
                return string.Empty;
            }

            return Path.Combine(scriptsLocation, deserializeObject.ScriptPath);
        }

        private IDictionary<string, VariableValue> ExtractProperties(ScriptApiModel scriptApiModel,
            IDictionary<string, VariableValue> commonProperties)
        {
            var properties = new Dictionary<string, VariableValue>();
            if (!scriptApiModel.IsPathJSON)
            {
                return properties;
            }

            var deserializeObject = JsonSerializer.Deserialize<JSONPath>(scriptApiModel.Path);

            if (deserializeObject == null)
            {
                return properties;
            }

            foreach (var deserializeObjectParam in deserializeObject.GenericArguments)
            {
                var first = deserializeObjectParam.Values.First();
                var text = first?.ToString();
                if (text != null && System.Text.RegularExpressions.Regex.IsMatch(text, @"^\$\{[A-Za-z0-9_.-]+\}$"))
                {
                    var propertyName = text.Substring(2, text.Length - 3);
                    if (!commonProperties.TryGetValue(propertyName, out var resolved))
                        throw new InvalidOperationException("A referenced script property is unavailable.");
                    properties.TryAdd(deserializeObjectParam.Keys.First(), resolved);
                    continue;
                }
                properties.TryAdd(deserializeObjectParam.Keys.First(), new VariableValue { Value = first, Type = first.GetType() });
            }

            return properties;
        }
    }
}
