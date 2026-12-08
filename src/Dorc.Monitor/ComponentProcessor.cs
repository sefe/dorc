using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Monitor.RunnerProcess;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text;

namespace Dorc.Monitor
{
    internal class ComponentProcessor : IComponentProcessor
    {
        private readonly IScriptDispatcher scriptDispatcher;
        private readonly ITerraformDispatcher terraformDispatcher;

        private readonly IRequestsPersistentSource requestsPersistentSource;
        private readonly IComponentsPersistentSource componentsPersistentSource;
        private readonly IDeploymentEventsPublisher eventsPublisher;
        private readonly IConfigValuesPersistentSource configValuesPersistentSource;
        private ILogger _logger;

        public ComponentProcessor(
            IScriptDispatcher scriptDispatcher,
            ITerraformDispatcher terraformDispatcher,
            IRequestsPersistentSource requestsPersistentSource,
            IComponentsPersistentSource componentsPersistentSource,
            IDeploymentEventsPublisher eventsPublisher,
            IConfigValuesPersistentSource configValuesPersistentSource,
            ILogger<ComponentProcessor> Logger)
        {
            _logger = Logger;
            this.scriptDispatcher = scriptDispatcher;
            this.terraformDispatcher = terraformDispatcher;
            this.requestsPersistentSource = requestsPersistentSource;
            this.componentsPersistentSource = componentsPersistentSource;
            this.eventsPublisher = eventsPublisher;
            this.configValuesPersistentSource = configValuesPersistentSource;
        }

        public bool DeployComponent(ComponentApiModel component,
            DeploymentResultApiModel deploymentResult,
            int requestId,
            bool isProductionRequest,
            int environmentId,
            bool isProductionEnvironment,
            string environmentName,
            string? executionIdentityReference,
            RequestExecutionIdentityAdoption identityAdoption,
            string scriptRoot,
            IDictionary<string, VariableValue> commonProperties,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (deploymentResult.Status != DeploymentResultStatus.Pending.ToString() &&
                !(component.ComponentType == ComponentType.Terraform &&
                  deploymentResult.Status == DeploymentResultStatus.Confirmed.ToString()))
                throw new InvalidOperationException(
                    $"Component '{component.ComponentName}' cannot be dispatched in status '{deploymentResult.Status}'.");

            var terraformOperation = deploymentResult.Status == DeploymentResultStatus.Confirmed.ToString()
                ? TerraformRunnerOperations.ApplyPlan : TerraformRunnerOperations.CreatePlan;
            if (component.ComponentType == ComponentType.Terraform &&
                !requestsPersistentSource.UpdateResultStatus(
                    deploymentResult,
                    DeploymentResultStatus.Running,
                    terraformOperation == TerraformRunnerOperations.ApplyPlan
                        ? DeploymentResultStatus.Confirmed : DeploymentResultStatus.Pending))
                throw new InvalidOperationException(
                    $"Terraform component '{component.ComponentName}' changed status before dispatch.");

            _logger.LogInformation($"Deploying component with the name '{component.ComponentName}' and id '{component.ComponentId}' of type '{component.ComponentType}' (Enum Value: {(int)component.ComponentType}).");

            var deploymentResultStatus = DeploymentResultStatus.StatusNotSet;
            var preserveRunningStatusOnInterruption = false;
            StringBuilder componentResultLogBuilder = new StringBuilder();
            bool resultLogAlreadyPersisted = false;

            try
            {

                bool isSuccessful;

                // Route to appropriate dispatcher based on component type
                switch (component.ComponentType)
                {
                    case ComponentType.Terraform:
                        _logger.LogInformation($"Processing Terraform component '{component.ComponentName}' - routing to TerraformDispatcher.");

                        var terreformOperation = terraformOperation;

                        eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                        {
                            Status = DeploymentResultStatus.Running.ToString()
                        }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                            "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);

                        isSuccessful = terraformDispatcher.Dispatch(
                            component,
                            deploymentResult,
                            commonProperties,
                            requestId,
                            isProductionRequest,
                            environmentName,
                            executionIdentityReference,
                            identityAdoption,
                            componentResultLogBuilder,
                            terreformOperation,
                            cancellationToken);

                        // For Terraform components, if successful, the status should be WaitingConfirmation
                        if (isSuccessful)
                        {
                            deploymentResultStatus = terreformOperation switch
                            {
                                TerraformRunnerOperations.CreatePlan => DeploymentResultStatus.WaitingConfirmation,
                                TerraformRunnerOperations.ApplyPlan => DeploymentResultStatus.Complete,
                                TerraformRunnerOperations.None => throw new NotImplementedException()
                            };
                            _logger.LogInformation($"Terraform component '{component.ComponentName}' plan created, waiting for confirmation.");
                        }
                        else
                        {
                            deploymentResultStatus = DeploymentResultStatus.Failed;
                            _logger.LogError($"Terraform component '{component.ComponentName}' plan creation failed.");
                        }
                        break;
                    case ComponentType.PowerShell:
                        requestsPersistentSource.UpdateResultStatus(
                            deploymentResult!,
                            DeploymentResultStatus.Running);

                        eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                        {
                            Status = DeploymentResultStatus.Running.ToString()
                        }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                            "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);

                        // Handle PowerShell components
                        var script = requestsPersistentSource.GetSubmittedScript(requestId,
                            component.ComponentId ?? throw new InvalidOperationException("Component ID is missing."));

                        if (isProductionEnvironment && script.NonProdOnly)
                        {
                            deploymentResultStatus = DeploymentResultStatus.Warning;

                            var warningMessage = $"SCRIPT '{script.Path}' IS SET TO RUN FOR NON PROD ENVIRONMENTS ONLY! SKIPPED THIS SCRIPT EXECUTION!";
                            _logger.LogWarning(warningMessage);
                            componentResultLogBuilder.AppendLine(warningMessage);

                            var warningLog = componentResultLogBuilder.ToString();
                            requestsPersistentSource.UpdateResultLog(
                                deploymentResult,
                                warningLog);
                            deploymentResult.Log = warningLog;
                            resultLogAlreadyPersisted = true;
                            requestsPersistentSource.UpdateResultStatus(
                                deploymentResult,
                                deploymentResultStatus);

                            eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                            {
                                Status = deploymentResultStatus.ToString()
                            }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                                "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);

                            componentsPersistentSource.SaveEnvComponentStatus(
                                environmentId,
                                component,
                                deploymentResultStatus.ToString(),
                                requestId);

                            return true;
                        }

                        isSuccessful = scriptDispatcher.Dispatch(
                                     scriptRoot,
                                     script,
                                     commonProperties,
                                     requestId,
                                     deploymentResult.Id,
                                     isProductionRequest,
                                     environmentName,
                                     executionIdentityReference,
                                     identityAdoption,
                                     componentResultLogBuilder,
                                     cancellationToken);

                        if (isSuccessful && deploymentResultStatus != DeploymentResultStatus.Warning)
                        {
                            _logger.LogInformation($"Processing of the PowerShell component '{component.ComponentName}' completed.");
                            deploymentResultStatus = DeploymentResultStatus.Complete;
                        }
                        else
                        {
                            _logger.LogInformation($"Processing of the PowerShell component '{component.ComponentName}' failed.");
                            deploymentResultStatus = DeploymentResultStatus.Failed;
                        }
                        break;
                    default:
                        break;
                }
            }

            catch (OperationCanceledException)
            {
                if (IsUserRequestedCancellation(requestId))
                {
                    deploymentResultStatus = DeploymentResultStatus.Cancelled;
                    _logger.LogInformation($"Processing of the component '{component.ComponentName}' is cancelled.");
                }
                else
                {
                    preserveRunningStatusOnInterruption = true;
                    _logger.LogWarning(
                        "Processing of the component '{ComponentName}' was interrupted while request {RequestId} is still Running (monitor shutdown or lock loss); keeping component status Running for recovery.",
                        component.ComponentName,
                        requestId);
                }
                throw;
            }
            catch (Exception)
            {
                deploymentResultStatus = DeploymentResultStatus.Failed;
                _logger.LogError($"Processing of the component '{component.ComponentName}' failed.");
                throw;
            }
            finally
            {
                if (!resultLogAlreadyPersisted && componentResultLogBuilder.Length > 0)
                {
                    var appendedLog = componentResultLogBuilder.ToString();
                    try
                    {
                        if (!requestsPersistentSource.AppendResultLog(deploymentResult, appendedLog))
                        {
                            deploymentResult.Log = string.IsNullOrEmpty(deploymentResult.Log)
                                ? appendedLog
                                : deploymentResult.Log + Environment.NewLine + appendedLog;
                            requestsPersistentSource.UpdateResultLog(deploymentResult, deploymentResult.Log);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "Failed to persist diagnostic log for deployment result {DeploymentResultId}; continuing with status finalization.",
                            deploymentResult.Id);
                    }
                }

                if (!preserveRunningStatusOnInterruption)
                {
                    requestsPersistentSource.UpdateResultStatus(
                        deploymentResult,
                        deploymentResultStatus);

                    componentsPersistentSource.SaveEnvComponentStatus(
                        environmentId,
                        component,
                        deploymentResultStatus.ToString(),
                        requestId);

                    eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                    {
                        Status = deploymentResultStatus.ToString()
                    }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);
                }
            }

            return deploymentResultStatus != DeploymentResultStatus.Failed;
        }

        private bool IsUserRequestedCancellation(int requestId)
        {
            try
            {
                var currentStatus = requestsPersistentSource.GetRequest(requestId)?.Status
                    ?? requestsPersistentSource.GetRequestStatus(requestId)?.Status;

                // Default to true only when no request status is wired (e.g. unit tests) or when explicitly Cancelling/Cancelled/Abandoned
                if (string.IsNullOrEmpty(currentStatus))
                {
                    return true;
                }

                return !string.Equals(currentStatus, DeploymentRequestStatus.Running.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Failed to check request {RequestId} status during component cancellation.", requestId);
                return false;
            }
        }
    }
}
