using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.Monitor.RunnerProcess;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text;

namespace Dorc.Monitor
{
    internal class ComponentProcessor : IComponentProcessor
    {
        public const string TerraformOperationPropertyName = "TerraformOperation";
        public const string DestroyOperationValue = "Destroy";
        public const string IsDestroyPropertyName = "IsDestroy";
        public const string EphemeralPropertyName = "DOrcIsEphemeral";
        public const string TerminationProtectionPropertyName = "termination_protection";
        public const string ServiceTerminationProtectionPropertyName = "service_termination_protection";

        private readonly IScriptDispatcher scriptDispatcher;
        private readonly ITerraformDispatcher terraformDispatcher;

        private readonly IRequestsPersistentSource requestsPersistentSource;
        private readonly IComponentsPersistentSource componentsPersistentSource;
        private readonly IDeploymentEventsPublisher eventsPublisher;
        private readonly IConfigValuesPersistentSource configValuesPersistentSource;
        private readonly IEnvironmentsPersistentSource? environmentsPersistentSource;
        private ILogger _logger;

        public ComponentProcessor(
            IScriptDispatcher scriptDispatcher,
            ITerraformDispatcher terraformDispatcher,
            IRequestsPersistentSource requestsPersistentSource,
            IComponentsPersistentSource componentsPersistentSource,
            IDeploymentEventsPublisher eventsPublisher,
            IConfigValuesPersistentSource configValuesPersistentSource,
            ILogger<ComponentProcessor> Logger,
            IEnvironmentsPersistentSource? environmentsPersistentSource = null)
        {
            _logger = Logger;
            this.scriptDispatcher = scriptDispatcher;
            this.terraformDispatcher = terraformDispatcher;
            this.requestsPersistentSource = requestsPersistentSource;
            this.componentsPersistentSource = componentsPersistentSource;
            this.eventsPublisher = eventsPublisher;
            this.configValuesPersistentSource = configValuesPersistentSource;
            this.environmentsPersistentSource = environmentsPersistentSource;
        }

        internal static bool IsDestroyOperation(
            IDictionary<string, VariableValue>? commonProperties,
            EnvironmentApiModel? targetEnvironment = null)
        {
            if (commonProperties != null)
            {
                if (commonProperties.TryGetValue(TerraformOperationPropertyName, out var opValue) &&
                    string.Equals(Convert.ToString(opValue.Value), DestroyOperationValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (commonProperties.TryGetValue(IsDestroyPropertyName, out var isDestroyValue) &&
                    string.Equals(Convert.ToString(isDestroyValue.Value), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (commonProperties.TryGetValue(TerraformDestroyOperationConstants.EphemeralOperationPropertyName, out var ephemeralOperationValue) &&
                    string.Equals(
                        Convert.ToString(ephemeralOperationValue.Value),
                        TerraformDestroyOperationConstants.EphemeralOperationDestroyValue,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static void ApplyEphemeralLifecycleContext(
            IDictionary<string, VariableValue>? properties,
            EnvironmentApiModel? targetEnvironment,
            string environmentName,
            bool isDestroy,
            IEnvironmentsPersistentSource? environmentsPersistentSource)
        {
            if (properties is null || targetEnvironment is null)
            {
                return;
            }

            var effectiveEnvironmentName = ResolveEffectiveEnvironmentName(targetEnvironment, environmentName);
            SetStringProperty(
                properties,
                TerraformDestroyOperationConstants.EphemeralOperationPropertyName,
                isDestroy
                    ? TerraformDestroyOperationConstants.EphemeralOperationDestroyValue
                    : TerraformDestroyOperationConstants.EphemeralOperationProvisionValue);
            SetStringProperty(
                properties,
                TerraformDestroyOperationConstants.EphemeralEnvironmentNamePropertyName,
                effectiveEnvironmentName);
            SetStringProperty(
                properties,
                TerraformDestroyOperationConstants.EphemeralEnvironmentSlugPropertyName,
                EphemeralEnvironmentPolicy.FormatSlug(effectiveEnvironmentName));
            SetStringProperty(
                properties,
                TerraformDestroyOperationConstants.EphemeralEnvironmentTierPropertyName,
                ResolveEffectiveEnvironmentTier(targetEnvironment));
            ApplyExpirationProperty(properties, targetEnvironment);
            ApplyBaseEnvironmentNameProperty(properties, targetEnvironment, environmentsPersistentSource);
        }

        internal static void StripEphemeralLifecycleProperties(IDictionary<string, VariableValue>? properties)
        {
            if (properties is null || properties.Count == 0)
            {
                return;
            }

            var keysToRemove = properties.Keys
                .Where(IsEphemeralLifecyclePropertyKey)
                .ToList();
            foreach (var key in keysToRemove)
            {
                properties.Remove(key);
            }
        }

        private static bool IsEphemeralLifecyclePropertyKey(string key) =>
            string.Equals(key, EphemeralPropertyName, StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("DOrcEphemeral", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, TerraformDestroyOperationConstants.InheritedSharedHostNamesPropertyName, StringComparison.OrdinalIgnoreCase);

        private static void SetStringProperty(
            IDictionary<string, VariableValue> properties,
            string name,
            string value)
        {
            properties[name] = new VariableValue
            {
                Value = value,
                Type = typeof(string)
            };
        }

        private static string ResolveEffectiveEnvironmentName(
            EnvironmentApiModel targetEnvironment,
            string environmentName) =>
            !string.IsNullOrWhiteSpace(environmentName)
                ? environmentName
                : targetEnvironment.EnvironmentName ?? string.Empty;

        private static string ResolveEffectiveEnvironmentTier(EnvironmentApiModel targetEnvironment) =>
            string.IsNullOrWhiteSpace(targetEnvironment.EnvironmentTier)
                ? "ephemeral"
                : targetEnvironment.EnvironmentTier;

        private static void ApplyExpirationProperty(
            IDictionary<string, VariableValue> properties,
            EnvironmentApiModel targetEnvironment)
        {
            if (targetEnvironment.ExpiresAtUtc.HasValue)
            {
                SetStringProperty(
                    properties,
                    TerraformDestroyOperationConstants.EphemeralExpiresAtUtcPropertyName,
                    targetEnvironment.ExpiresAtUtc.Value.ToString("O", CultureInfo.InvariantCulture));
            }
        }

        private static void ApplyBaseEnvironmentNameProperty(
            IDictionary<string, VariableValue> properties,
            EnvironmentApiModel targetEnvironment,
            IEnvironmentsPersistentSource? environmentsPersistentSource)
        {
            var baseEnvironmentName = targetEnvironment.ParentEnvironment?.EnvironmentName;
            if (string.IsNullOrWhiteSpace(baseEnvironmentName) &&
                targetEnvironment.ParentId.HasValue &&
                environmentsPersistentSource != null)
            {
                var baseEnvironment = environmentsPersistentSource.GetEnvironment(targetEnvironment.ParentId.Value);
                baseEnvironmentName = baseEnvironment?.EnvironmentName;
            }

            if (!string.IsNullOrWhiteSpace(baseEnvironmentName))
            {
                SetStringProperty(
                    properties,
                    TerraformDestroyOperationConstants.EphemeralBaseEnvironmentNamePropertyName,
                    baseEnvironmentName);
            }
        }

        internal static void ApplyEphemeralPropertyInvariants(IDictionary<string, VariableValue>? properties)
        {
            if (properties is null)
            {
                return;
            }

            properties[EphemeralPropertyName] = new VariableValue
            {
                Value = "true",
                Type = typeof(string)
            };

            if (properties.ContainsKey(TerminationProtectionPropertyName))
            {
                properties[TerminationProtectionPropertyName] = new VariableValue
                {
                    Value = "false",
                    Type = typeof(string)
                };
            }

            if (properties.ContainsKey(ServiceTerminationProtectionPropertyName))
            {
                properties[ServiceTerminationProtectionPropertyName] = new VariableValue
                {
                    Value = "false",
                    Type = typeof(string)
                };
            }
        }

        internal static bool ShouldAutoApproveEphemeralPlan(
            EnvironmentApiModel? targetEnvironment,
            bool isProductionRequest,
            bool isProductionEnvironment)
        {
            return targetEnvironment is { IsEphemeral: true, EnvironmentIsProd: false } &&
                   !EphemeralEnvironmentPolicy.IsBlockedProductionTier(targetEnvironment.EnvironmentTier) &&
                   !isProductionRequest &&
                   !isProductionEnvironment;
        }

        public async Task<bool> DeployComponentAsync(ComponentApiModel component,
            DeploymentResultApiModel deploymentResult,
            int requestId,
            bool isProductionRequest,
            int environmentId,
            bool isProductionEnvironment,
            string environmentName,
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

            EnvironmentApiModel? targetEnvironment = null;
            var isEphemeralAwareComponent = component.ComponentType == ComponentType.Terraform ||
                                            component.ComponentType == ComponentType.PowerShell;
            if (isEphemeralAwareComponent && environmentsPersistentSource != null)
            {
                targetEnvironment = environmentId > 0
                    ? environmentsPersistentSource.GetEnvironment(environmentId)
                    : null;
                targetEnvironment ??= environmentsPersistentSource.GetEnvironment(environmentName);
            }

            var isDestroy = IsDestroyOperation(commonProperties, targetEnvironment);
            if (isEphemeralAwareComponent && isDestroy &&
                (targetEnvironment is null ||
                 !targetEnvironment.IsEphemeral ||
                 targetEnvironment.EnvironmentIsProd ||
                 EphemeralEnvironmentPolicy.IsBlockedProductionTier(targetEnvironment.EnvironmentTier)))
            {
                _logger.LogError(
                    "{ComponentType} Destroy is only permitted on non-production ephemeral environments.",
                    component.ComponentType);
                requestsPersistentSource.UpdateResultStatus(deploymentResult, DeploymentResultStatus.Failed);
                return false;
            }

            if (targetEnvironment is { IsEphemeral: true })
            {
                if (isProductionRequest ||
                    isProductionEnvironment ||
                    targetEnvironment.EnvironmentIsProd ||
                    EphemeralEnvironmentPolicy.IsBlockedProductionTier(targetEnvironment.EnvironmentTier))
                {
                    requestsPersistentSource.UpdateResultStatus(deploymentResult, DeploymentResultStatus.Failed);
                    throw new InvalidOperationException(
                        $"Ephemeral environment '{environmentName}' cannot be marked as production or auto-approved in production.");
                }

                ApplyEphemeralPropertyInvariants(commonProperties);
                ApplyEphemeralLifecycleContext(
                    commonProperties,
                    targetEnvironment,
                    environmentName,
                    isDestroy,
                    environmentsPersistentSource);
            }
            else
            {
                StripEphemeralLifecycleProperties(commonProperties);
            }

            var isConfirmedStatus = deploymentResult.Status == DeploymentResultStatus.Confirmed.ToString();
            var terraformOperation = isConfirmedStatus
                ? (isDestroy ? TerraformRunnerOperations.ApplyDestroyPlan : TerraformRunnerOperations.ApplyPlan)
                : (isDestroy ? TerraformRunnerOperations.CreateDestroyPlan : TerraformRunnerOperations.CreatePlan);
            if (component.ComponentType == ComponentType.Terraform &&
                !requestsPersistentSource.UpdateResultStatus(
                    deploymentResult,
                    DeploymentResultStatus.Running,
                    isConfirmedStatus
                        ? DeploymentResultStatus.Confirmed : DeploymentResultStatus.Pending))
                throw new InvalidOperationException(
                    $"Terraform component '{component.ComponentName}' changed status before dispatch.");

            _logger.LogInformation(
                "Deploying component with the name '{ComponentName}' and id '{ComponentId}' of type '{ComponentType}' (Enum Value: {ComponentTypeValue}).",
                component.ComponentName,
                component.ComponentId,
                component.ComponentType,
                (int)component.ComponentType);

            var deploymentResultStatus = DeploymentResultStatus.StatusNotSet;
            var autoApproveCasFailed = false;
            var preserveRunningStatusOnInterruption = false;
            StringBuilder componentResultLogBuilder = new StringBuilder();

            try
            {

                bool isSuccessful;

                // Route to appropriate dispatcher based on component type
                switch (component.ComponentType)
                {
                    case ComponentType.Terraform:
                        _logger.LogInformation(
                            "Processing Terraform component '{ComponentName}' - routing to TerraformDispatcher.",
                            component.ComponentName);

                        var terreformOperation = terraformOperation;

                        _ = eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                        {
                            Status = DeploymentResultStatus.Running.ToString()
                        }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                            "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);

                        isSuccessful = await terraformDispatcher.DispatchAsync(
                            component,
                            deploymentResult,
                            commonProperties,
                            requestId,
                            isProductionRequest,
                            environmentName,
                            componentResultLogBuilder,
                            terreformOperation,
                            cancellationToken);

                        if (isSuccessful)
                        {
                            var isPlanPhase = terreformOperation == TerraformRunnerOperations.CreatePlan ||
                                              terreformOperation == TerraformRunnerOperations.CreateDestroyPlan;

                            if (isPlanPhase && ShouldAutoApproveEphemeralPlan(targetEnvironment, isProductionRequest, isProductionEnvironment))
                            {
                                (isSuccessful, deploymentResultStatus, autoApproveCasFailed) =
                                    await TryAutoApproveAndApplyEphemeralPlanAsync(
                                        component,
                                        deploymentResult,
                                        commonProperties,
                                        requestId,
                                        isProductionRequest,
                                        environmentName,
                                        componentResultLogBuilder,
                                        terreformOperation,
                                        cancellationToken);
                            }
                            else
                            {
                                deploymentResultStatus = isPlanPhase
                                    ? DeploymentResultStatus.WaitingConfirmation
                                    : DeploymentResultStatus.Complete;
                                _logger.LogInformation(
                                    "Terraform component '{ComponentName}' operation '{TerraformOperation}' completed with status '{DeploymentResultStatus}'.",
                                    component.ComponentName,
                                    terreformOperation,
                                    deploymentResultStatus);
                            }
                        }
                        else
                        {
                            deploymentResultStatus = DeploymentResultStatus.Failed;
                            _logger.LogError(
                                "Terraform component '{ComponentName}' operation '{TerraformOperation}' failed.",
                                component.ComponentName,
                                terreformOperation);
                        }
                        break;
                    case ComponentType.PowerShell:
                        requestsPersistentSource.UpdateResultStatus(
                            deploymentResult!,
                            DeploymentResultStatus.Running);

                        _ = eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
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

                            requestsPersistentSource.UpdateResultLog(
                                deploymentResult,
                                componentResultLogBuilder.ToString());
                            requestsPersistentSource.UpdateResultStatus(
                                deploymentResult,
                                deploymentResultStatus);

                            _ = eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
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
                    _logger.LogInformation("Processing of the component '{ComponentName}' is cancelled.", component.ComponentName);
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
                if (preserveRunningStatusOnInterruption)
                {
                    if (componentResultLogBuilder.Length > 0)
                    {
                        deploymentResult.Log = componentResultLogBuilder.ToString();
                        requestsPersistentSource.UpdateResultLog(deploymentResult, deploymentResult.Log);
                    }
                }
                else
                {
                    deploymentResult.Log = componentResultLogBuilder.ToString();
                    if (componentResultLogBuilder.Length > 0)
                    {
                        requestsPersistentSource.UpdateResultLog(deploymentResult, deploymentResult.Log);
                    }
                    if (!autoApproveCasFailed)
                    {
                        requestsPersistentSource.UpdateResultStatus(
                            deploymentResult,
                            deploymentResultStatus);
                    }

                    componentsPersistentSource.SaveEnvComponentStatus(
                        environmentId,
                        component,
                        deploymentResult.Status ?? deploymentResultStatus.ToString(),
                        requestId);

                    _ = eventsPublisher.PublishResultStatusChangedAsync(new DeploymentResultEventData(deploymentResult)
                    {
                        Status = deploymentResult.Status ?? deploymentResultStatus.ToString()
                    }).ContinueWith(t => _logger.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for result"), TaskContinuationOptions.OnlyOnFaulted);
                }
            }

            return deploymentResultStatus != DeploymentResultStatus.Failed && deploymentResultStatus != DeploymentResultStatus.Cancelled;
        }

        private async Task<(bool IsSuccessful, DeploymentResultStatus Status, bool AutoApproveCasFailed)>
            TryAutoApproveAndApplyEphemeralPlanAsync(
                ComponentApiModel component,
                DeploymentResultApiModel deploymentResult,
                IDictionary<string, VariableValue> commonProperties,
                int requestId,
                bool isProductionRequest,
                string environmentName,
                StringBuilder componentResultLogBuilder,
                TerraformRunnerOperations planOperation,
                CancellationToken cancellationToken)
        {
            var receipt = requestsPersistentSource.GetTerraformDeploymentReceipt(deploymentResult.Id);
            if (receipt is null ||
                string.IsNullOrWhiteSpace(receipt.PlanSha256) ||
                string.IsNullOrWhiteSpace(receipt.SourceSha256) ||
                string.IsNullOrWhiteSpace(receipt.PlanContentSha256))
            {
                _logger.LogWarning(
                    "Refusing to auto-approve ephemeral Terraform plan for component '{ComponentName}' (result {DeploymentResultId}) because plan receipt or required SHA-256 digests are missing.",
                    component.ComponentName,
                    deploymentResult.Id);
                return (false, DeploymentResultStatus.Failed, false);
            }

            var approval = new TerraformPlanApproval
            {
                DeploymentResultId = deploymentResult.Id,
                DeploymentRequestId = requestId,
                ApprovedBy = TerraformPlanApproval.EphemeralAutoApproveActor,
                ConfirmedBy = TerraformPlanApproval.EphemeralAutoApproveActor,
                ApprovedAt = DateTimeOffset.UtcNow,
                PlanSha256 = receipt.PlanSha256,
                SourceSha256 = receipt.SourceSha256,
                PlanContentSha256 = receipt.PlanContentSha256
            };

            var canAutoApprove = !cancellationToken.IsCancellationRequested &&
                                 requestsPersistentSource.TryConfirmTerraformPlan(deploymentResult, approval) &&
                                 requestsPersistentSource.UpdateResultStatus(
                                     deploymentResult,
                                     DeploymentResultStatus.Running,
                                     DeploymentResultStatus.Confirmed);

            if (!canAutoApprove)
            {
                var status = HandleAutoApproveCasFailure(component.ComponentName, deploymentResult, cancellationToken);
                return (false, status, true);
            }

            deploymentResult.Status = DeploymentResultStatus.Running.ToString();
            var applyOperation = planOperation == TerraformRunnerOperations.CreateDestroyPlan
                ? TerraformRunnerOperations.ApplyDestroyPlan
                : TerraformRunnerOperations.ApplyPlan;

            _logger.LogInformation(
                "Auto-approved ephemeral non-prod Terraform plan for component '{ComponentName}'; transitioning immediately to '{ApplyOperation}'.",
                component.ComponentName,
                applyOperation);

            var applySucceeded = await terraformDispatcher.DispatchAsync(
                component,
                deploymentResult,
                commonProperties,
                requestId,
                isProductionRequest,
                environmentName,
                componentResultLogBuilder,
                applyOperation,
                cancellationToken);

            var finalStatus = applySucceeded
                ? DeploymentResultStatus.Complete
                : DeploymentResultStatus.Failed;
            return (applySucceeded, finalStatus, false);
        }

        private DeploymentResultStatus HandleAutoApproveCasFailure(
            string componentName,
            DeploymentResultApiModel deploymentResult,
            CancellationToken cancellationToken)
        {
            _logger.LogWarning(
                "Auto-approval CAS or cancellation check failed for ephemeral Terraform plan on component '{ComponentName}'; skipping apply.",
                componentName);
            var currentResult = requestsPersistentSource.GetDeploymentResults(deploymentResult.Id);
            var isCancelled = cancellationToken.IsCancellationRequested ||
                              string.Equals(
                                  currentResult?.Status,
                                  DeploymentResultStatus.Cancelled.ToString(),
                                  StringComparison.OrdinalIgnoreCase);
            var status = isCancelled
                ? DeploymentResultStatus.Cancelled
                : DeploymentResultStatus.Failed;
            if (isCancelled)
            {
                deploymentResult.Status = DeploymentResultStatus.Cancelled.ToString();
                if (!string.Equals(
                        currentResult?.Status,
                        DeploymentResultStatus.Cancelled.ToString(),
                        StringComparison.OrdinalIgnoreCase))
                {
                    requestsPersistentSource.UpdateResultStatus(
                        deploymentResult,
                        DeploymentResultStatus.Cancelled);
                }
            }
            else
            {
                deploymentResult.Status = !string.IsNullOrWhiteSpace(currentResult?.Status)
                    ? currentResult.Status
                    : status.ToString();
            }

            return status;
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
