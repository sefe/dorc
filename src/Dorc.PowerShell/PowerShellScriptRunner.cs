using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Runner.Logger;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System.Management.Automation.Runspaces;
using System.Management.Automation;

namespace Dorc.PowerShell
{
    public class PowerShellScriptRunner : IPowerShellScriptRunner
    {
        private readonly IRunnerLogger logger;
        private readonly ScriptGroup? evidenceContract;
        private int ordinal;
        private IReadOnlyList<string> sensitiveValues = Array.Empty<string>();

        public PowerShellScriptRunner(IRunnerLogger logger, ScriptGroup? evidenceContract = null)
        {
            this.logger = logger;
            this.evidenceContract = evidenceContract;
            ordinal = evidenceContract?.EvidenceOrdinalOffset ?? 0;
        }

        public int Run(string scriptsLocation,
            string scriptName,
            IDictionary<string, VariableValue> scriptProperties,
            IDictionary<string, VariableValue> commonProperties,
            ScriptContentVerificationMode contentVerification = ScriptContentVerificationMode.Enforce,
            string? expectedContentHash = null)
        {
            logger.FileLogger.LogInformation("Starting execution of script '{0}'", scriptName);

            IDictionary<string, VariableValue> combinedProperties = CombineProperties(scriptProperties, commonProperties);
            sensitiveValues = CollectSensitiveValues(combinedProperties);

            try
            {
                var host = new CustomHost();
                using (var runspace = RunspaceFactory.CreateRunspace(host, InitialSessionState.CreateDefault()))
                {
                    runspace.InitialSessionState.AuthorizationManager = new AuthorizationManager("Microsoft.PowerShell");
                    runspace.Open();

                    // Read once via PowerShellInput (ScriptContentHash.ReadAndHash). The exact
                    // decoded script text that is hashed into the execution receipt and checked
                    // by ScriptContentGate is passed directly to AddScript without re-reading
                    // the network-share file.
                    var input = new PowerShellInput(
                        scriptName,
                        evidenceContract?.PowerShellEvidenceDirectory,
                        evidenceContract?.DefinitionRequestId ?? 0,
                        evidenceContract?.DeployResultId ?? 0,
                        evidenceContract?.DefinitionRevision,
                        ordinal++,
                        evidenceContract?.PowerShellVersionNumber,
                        runspace.Version.ToString());

                    var decision = ScriptContentGate.Evaluate(
                        contentVerification,
                        expectedContentHash!,
                        input.ContentHash);

                    if (!decision.MayExecute)
                    {
                        var refusalMessage = $"Refusing to execute '{scriptName}'. {decision.Explanation}";
                        logger.Error(refusalMessage);
                        throw new ScriptContentVerificationException(refusalMessage);
                    }

                    if (decision.Verdict != ScriptContentVerdict.Matched)
                    {
                        logger.Warning($"{decision.Explanation} Script: '{scriptName}'.");
                    }

                    AddProperties(runspace, combinedProperties);

                    using (var powerShell = System.Management.Automation.PowerShell.Create())
                    {
                        powerShell.Runspace = runspace;

                        if (!string.IsNullOrEmpty(scriptsLocation))
                        {
                            powerShell.AddCommand("Set-Location").AddParameter("Path", scriptsLocation);
                        }

                        powerShell.AddScript(input.Text);
                        powerShell.InvocationStateChanged += (_, state) =>
                        {
                            if (state.InvocationStateInfo.State == PSInvocationState.Running) input.InvocationObserved();
                        };

                        var outputCollection = new PSDataCollection<string>();
                        outputCollection.DataAdded += (sender, e) =>
                        {
                            var data = sender as PSDataCollection<string>;
                            var msg = data[e.Index]?.ToString();
                            logMessage(msg, MessageType.None);
                        };

                        powerShell.Streams.Information.DataAdded += Powershell_Information_DataAdded;
                        powerShell.Streams.Debug.DataAdded += Powershell_Debug_DataAdded;
                        powerShell.Streams.Warning.DataAdded += Powershell_Warning_DataAdded;
                        powerShell.Streams.Verbose.DataAdded += Powershell_Verbose_DataAdded;
                        powerShell.Streams.Error.DataAdded += Powershell_Error_DataAdded;
                        powerShell.Streams.Progress.DataAdded += Powershell_Information_DataAdded;

                        try
                        {
                            logger.FileLogger.LogInformation("Execution of the powershell Script {0} is beginning", scriptName);
                            powerShell.Invoke(null, outputCollection);
                            input.Completed();
                            logger.FileLogger.LogInformation("Execution of the powershell Script {0} has completed", scriptName);
                        }
                        catch (Exception exception)
                        {
                            string exceptionMessage = GetExceptionMessage(powerShell);

                            if (string.IsNullOrEmpty(exceptionMessage))
                            {
                                throw new InvalidOperationException(RedactSensitiveValues(exception.Message));
                            }
                            var redactedExceptionMessage = RedactSensitiveValues(exceptionMessage);
                            var redactedReason = RedactSensitiveValues(exception.Message);
                            logger.FileLogger.LogInformation("Execution of the powershell Script {0} has Errored : {1}", scriptName, redactedReason);
                            throw new RemoteException(redactedExceptionMessage, new InvalidOperationException(redactedReason));
                        }

                        logger.FileLogger.LogDebug("Checking runspace State");

                        if (runspace.RunspaceStateInfo is { State: RunspaceState.Broken })
                        {
                            throw new Exception(
                                $"The runspace has been disconnected abnormally. Reason: {runspace.RunspaceStateInfo.Reason}");
                        }
                        logger.FileLogger.LogDebug("Checking runspace State...Done");
                        logger.FileLogger.LogDebug("Checking InvocationStateInfo");
                        if (powerShell.InvocationStateInfo != null
                            && powerShell.InvocationStateInfo.State == PSInvocationState.Failed)
                        {
                            throw new Exception("PowerShell completed abnormally due to an error. Reason: " + powerShell.InvocationStateInfo.Reason);
                        }
                        if (host.ShouldExit && host.ExitCode != 0)
                        {
                            throw new Exception($"PowerShell script exited with non-zero exit code: {host.ExitCode}");
                        }
                        if (TryGetNonZeroLastExitCode(runspace, out int lastExitCode))
                        {
                            throw new Exception($"PowerShell script completed with non-zero exit code: {lastExitCode}");
                        }
                        logger.FileLogger.LogDebug("Checking InvocationStateInfo...Done");
                    }
                }
            }
            catch (ScriptContentVerificationException)
            {
                throw;
            }
            catch (Exception e)
            {
                var sanitizedError = new InvalidOperationException(RedactSensitiveValues(e.ToString()));
                logger.FileLogger.LogError(sanitizedError, "Exception occured in the powershell execution of script {0}", scriptName);
                logger.Error(sanitizedError.Message);
                return -1;
            }
            finally
            {
                logger.FlushLogMessages();
            }
            logger.Information("Execution of the powershell Script {0} was successful", scriptName);
            return 0;
        }

        private void logMessage(string? message, MessageType type = MessageType.None)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(message)) return;
                var psMessage = $"[PS] {RedactSensitiveValues(message)}";
                switch (type)
                {
                    case MessageType.None:
                    case MessageType.Info:
                        logger.Information(psMessage);
                        break;
                    case MessageType.Verbose:
                        logger.Debug(psMessage);
                        break;
                    case MessageType.Warning:
                        logger.Warning(psMessage);
                        break;
                    case MessageType.Error:
                        logger.Error(psMessage);
                        break;
                    case MessageType.Debug:
                        logger.Debug(psMessage);
                        break;
                    default:
                        break;
                }
            }
            catch (Exception exception)
            {
                logger.FileLogger.LogError(exception, "Exception Occured logging Information Message from powershell execution");
            }
        }

        void Powershell_Information_DataAdded(object sender, DataAddedEventArgs e)
        {
            var data = (PSDataCollection<InformationRecord>)sender;
            var msg = data[e.Index]?.MessageData?.ToString();
            logMessage(msg, MessageType.Info);
        }

        void Powershell_Verbose_DataAdded(object sender, DataAddedEventArgs e)
        {
            var data = (PSDataCollection<VerboseRecord>)sender;
            var msg = data[e.Index]?.Message;
            logMessage(msg, MessageType.Verbose);
        }

        void Powershell_Debug_DataAdded(object sender, DataAddedEventArgs e)
        {
            var data = (PSDataCollection<DebugRecord>)sender;
            var msg = data[e.Index]?.Message;
            logMessage(msg, MessageType.Debug);
        }

        void Powershell_Warning_DataAdded(object sender, DataAddedEventArgs e)
        {
            var data = (PSDataCollection<WarningRecord>)sender;
            var msg = data[e.Index].Message;
            logMessage(msg, MessageType.Warning);
        }

        void Powershell_Error_DataAdded(object sender, DataAddedEventArgs e)
        {
            var data = (PSDataCollection<ErrorRecord>)sender;
            var msg = GetErrorRecordData(data[e.Index]);
            logMessage(msg, MessageType.Error);
        }

        private IDictionary<string, VariableValue> CombineProperties(
            IDictionary<string, VariableValue> scriptProperties,
            IDictionary<string, VariableValue> commonProperties)
        {
            var combinedProperties = new Dictionary<string, VariableValue>();

            foreach (var scriptProperty in scriptProperties)
            {
                combinedProperties.Add(scriptProperty.Key, scriptProperty.Value);
            }

            foreach (var commonProperty in commonProperties)
            {
                if (combinedProperties.ContainsKey(commonProperty.Key))
                {
                    continue;
                }
                combinedProperties.Add(commonProperty.Key, commonProperty.Value);
            }

            return combinedProperties;
        }

        private IReadOnlyList<string> CollectSensitiveValues(IDictionary<string, VariableValue> combinedProperties)
        {
            var explicitNames = new HashSet<string>(
                evidenceContract?.SensitivePropertyNames ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            var values = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kvp in combinedProperties)
            {
                var isExplicitlySensitive = explicitNames.Contains(kvp.Key);
                var matchesKeyNameHeuristic = explicitNames.Count == 0
                    && (kvp.Key.Contains("Secret", StringComparison.OrdinalIgnoreCase)
                        || kvp.Key.Contains("Password", StringComparison.OrdinalIgnoreCase)
                        || kvp.Key.Contains("Token", StringComparison.OrdinalIgnoreCase)
                        || kvp.Key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));

                if (kvp.Value.Value is IEnumerable<string> arrayElements)
                {
                    foreach (var element in arrayElements.Where(element =>
                        !string.IsNullOrEmpty(element)
                        && (isExplicitlySensitive || (matchesKeyNameHeuristic && element.Length >= 4 && !long.TryParse(element, out _)))))
                    {
                        values.Add(element);
                    }
                    continue;
                }

                var raw = kvp.Value?.Value?.ToString();
                if (string.IsNullOrEmpty(raw))
                {
                    continue;
                }

                var isHeuristicSensitive = matchesKeyNameHeuristic
                    && raw.Length >= 4
                    && !long.TryParse(raw, out _);
                if (!isExplicitlySensitive && !isHeuristicSensitive)
                {
                    continue;
                }

                values.Add(raw);
                if (raw.TrimStart().StartsWith("[", StringComparison.Ordinal))
                {
                    try
                    {
                        var elements = JsonConvert.DeserializeObject<string[]>(raw);
                        if (elements != null)
                        {
                            foreach (var element in elements.Where(e => !string.IsNullOrEmpty(e)))
                            {
                                values.Add(element);
                            }
                        }
                    }
                    catch (JsonException)
                    {
                        // Value is not a JSON string array; full string is already collected
                    }
                }
            }

            return values
                .OrderByDescending(v => v.Length)
                .ToList();
        }

        private string RedactSensitiveValues(string text)
        {
            if (string.IsNullOrEmpty(text) || sensitiveValues.Count == 0)
                return text;

            foreach (var secret in sensitiveValues)
            {
                text = text.Replace(secret, RequestPropertyRedaction.Marker, StringComparison.Ordinal);
            }
            return text;
        }

        private void AddProperties(Runspace runspace, IDictionary<string, VariableValue> properties)
        {
            foreach (var property in properties)
            {
                try
                {
                    runspace.SessionStateProxy.SetVariable(property.Key, property.Value.Value);
                }
                catch (Exception ex)
                {
                    // The property NAME only. Serialising the value here wrote secrets to the
                    // runner log and to standard output - and the values most likely to fail
                    // to bind are the unusual ones, which include credentials.
                    logger.FileLogger.LogError(ex,
                        "Unable to set variable '{PropertyName}' in PowerShell Session", property.Key);
                    Console.WriteLine(
                        $"Unable to set variable '{property.Key}' in PowerShell Session: {ex.Message}");
                }
            }
        }

        private string GetExceptionMessage(System.Management.Automation.PowerShell powerShell)
        {
            string exceptionMessage = string.Empty;

            string errorInformation = GetErrorInformation(powerShell);

            if (!string.IsNullOrEmpty(errorInformation))
            {
                exceptionMessage = errorInformation;
            }

            string debugInformation = GetDebugInformation(powerShell);

            if (!string.IsNullOrEmpty(debugInformation))
            {
                if (!string.IsNullOrEmpty(exceptionMessage))
                {
                    exceptionMessage += Environment.NewLine + debugInformation;
                }
                else
                {
                    exceptionMessage = debugInformation;
                }
            }

            return exceptionMessage;
        }

        private string GetErrorInformation(System.Management.Automation.PowerShell powerShell)
        {
            string errorInformation = string.Empty;

            if (powerShell == null
                || powerShell.Streams == null
                || powerShell.Streams.Error == null
                || powerShell.Streams.Error.Count == 0)
            {
                return errorInformation;
            }

            foreach (ErrorRecord errorRecord in powerShell.Streams.Error)
            {
                string errorRecordData = GetErrorRecordData(errorRecord);

                if (string.IsNullOrEmpty(errorInformation))
                {
                    errorInformation = errorRecordData;
                    continue;
                }
                errorInformation += Environment.NewLine + errorRecordData;
            }

            return errorInformation;
        }

        private string GetErrorRecordData(ErrorRecord errorRecord)
        {
            return "ErrorId: " + errorRecord?.FullyQualifiedErrorId + Environment.NewLine
                + "Exception: " + errorRecord?.Exception + Environment.NewLine
                + "ScriptStackTrace: " + errorRecord?.ScriptStackTrace + Environment.NewLine
                + "InvocationInfo.PositionMessage: " + errorRecord?.InvocationInfo?.PositionMessage + Environment.NewLine
                + "ErrorDetails: " + errorRecord?.ErrorDetails + Environment.NewLine
                + "TargetObject: " + errorRecord?.TargetObject + Environment.NewLine;
        }

        private string GetDebugInformation(System.Management.Automation.PowerShell powerShell)
        {
            string debugInformation = string.Empty;

            if (powerShell == null
                || powerShell.Streams == null
                || powerShell.Streams.Information == null
                || powerShell.Streams.Information.Count == 0)
            {
                return debugInformation;
            }

            foreach (InformationRecord informationRecord in powerShell.Streams.Information)
            {
                var messageData = informationRecord.MessageData;
                if (messageData == null)
                {
                    continue;
                }
                string message = messageData.ToString();

                if (string.IsNullOrEmpty(message))
                {
                    continue;
                }

                bool isUnexpectedErrorMessage = message.Contains("Unexpected Error:");
                if (isUnexpectedErrorMessage)
                {
                    break;
                }

                if (string.IsNullOrEmpty(debugInformation))
                {
                    debugInformation = message;
                    continue;
                }

                debugInformation += Environment.NewLine + message;
            }

            return debugInformation;
        }

        private static bool TryGetNonZeroLastExitCode(Runspace runspace, out int exitCode)
        {
            exitCode = 0;
            try
            {
                var raw = runspace.SessionStateProxy.GetVariable("LASTEXITCODE");
                if (raw is PSObject psObj)
                {
                    raw = psObj.BaseObject;
                }
                if (raw is int code && code != 0)
                {
                    exitCode = code;
                    return true;
                }
            }
            catch (RuntimeException)
            {
                // Ignore if runspace variable lookup is unavailable
            }
            catch (ObjectDisposedException)
            {
                // Ignore if runspace variable lookup is unavailable
            }
            catch (InvalidOperationException)
            {
                // Ignore if runspace variable lookup is unavailable
            }
            return false;
        }
    }
}