using System.Globalization;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor.RequestProcessors
{
    public sealed class EphemeralLifecycleFinalizer : IEphemeralLifecycleFinalizer
    {
        private readonly ILogger<EphemeralLifecycleFinalizer> _logger;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IManageProjectsPersistentSource _manageProjectsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IDeploymentRequestDetailSerializer _requestDetailSerializer;
        private readonly IEphemeralRequestActivityReader _requestActivityReader;

        public EphemeralLifecycleFinalizer(
            ILogger<EphemeralLifecycleFinalizer> logger,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IManageProjectsPersistentSource manageProjectsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IDeploymentRequestDetailSerializer requestDetailSerializer,
            IEphemeralRequestActivityReader requestActivityReader)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(environmentsPersistentSource);
            ArgumentNullException.ThrowIfNull(manageProjectsPersistentSource);
            ArgumentNullException.ThrowIfNull(requestsPersistentSource);
            ArgumentNullException.ThrowIfNull(requestDetailSerializer);
            ArgumentNullException.ThrowIfNull(requestActivityReader);

            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _manageProjectsPersistentSource = manageProjectsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _requestDetailSerializer = requestDetailSerializer;
            _requestActivityReader = requestActivityReader;
        }

        public void MarkFailureOnUnhandledException(
            EnvironmentApiModel? environment,
            bool isDestroyRequest,
            string? fallbackEnvironmentName,
            DeploymentRequestDetail? requestDetail = null)
        {
            try
            {
                var targetEnv = environment;
                if (targetEnv == null && !string.IsNullOrWhiteSpace(fallbackEnvironmentName))
                {
                    targetEnv = _environmentsPersistentSource.GetEnvironment(fallbackEnvironmentName);
                }

                if (targetEnv is not { IsEphemeral: true })
                {
                    return;
                }

                var expectedEnvironmentId = GetExpectedEphemeralEnvironmentId(requestDetail);
                if (expectedEnvironmentId.HasValue &&
                    targetEnv.EnvironmentId > 0 &&
                    expectedEnvironmentId.Value != targetEnv.EnvironmentId)
                {
                    return;
                }

                if (isDestroyRequest ||
                    string.Equals(targetEnv.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateEphemeralStateByIdOrName(targetEnv, EphemeralEnvironmentStates.TeardownFailed);
                    targetEnv.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
                }
                else if (IsEphemeralLifecycleRequest(requestDetail) &&
                         string.Equals(targetEnv.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase))
                {
                    _environmentsPersistentSource.TryTransitionEphemeralState(
                        targetEnv.EnvironmentName,
                        new[] { EphemeralEnvironmentStates.Provisioning },
                        EphemeralEnvironmentStates.ProvisionFailed,
                        expectedEnvironmentId);
                    targetEnv.EphemeralState = EphemeralEnvironmentStates.ProvisionFailed;
                }
                else if (IsEphemeralLifecycleRequest(requestDetail) &&
                         string.Equals(targetEnv.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase))
                {
                    _environmentsPersistentSource.TryTransitionEphemeralState(
                        targetEnv.EnvironmentName,
                        new[] { EphemeralEnvironmentStates.Testing },
                        EphemeralEnvironmentStates.ValidationFailed,
                        expectedEnvironmentId);
                    targetEnv.EphemeralState = EphemeralEnvironmentStates.ValidationFailed;
                }
            }
            catch (Exception stateEx)
            {
                _logger.LogWarning(stateEx, "Failed to transition ephemeral environment to failure state after unhandled request exception.");
            }
        }

        public DeploymentRequestStatus FinalizeRequestOutcome(
            EnvironmentApiModel? environment,
            DeploymentRequestDetail? requestDetail,
            bool isDestroyRequest,
            DeploymentRequestStatus finalStatus,
            DeploymentRequestApiModel? sourceRequest = null)
        {
            if (environment is not { IsEphemeral: true })
            {
                return finalStatus;
            }

            var expectedEnvironmentId = GetExpectedEphemeralEnvironmentId(requestDetail);
            if (expectedEnvironmentId.HasValue &&
                environment.EnvironmentId > 0 &&
                expectedEnvironmentId.Value != environment.EnvironmentId)
            {
                return finalStatus;
            }

            if (isDestroyRequest)
            {
                return FinalizeDestroyOutcome(environment, requestDetail, finalStatus, sourceRequest);
            }

            if (requestDetail is null || !IsEphemeralLifecycleRequest(requestDetail))
            {
                return finalStatus;
            }

            if (finalStatus == DeploymentRequestStatus.Completed)
            {
                return FinalizeCompletedLifecycleOutcome(environment, requestDetail, finalStatus, sourceRequest, expectedEnvironmentId);
            }

            if (IsTerminalFailureStatus(finalStatus))
            {
                FinalizeFailedLifecycleOutcome(environment, expectedEnvironmentId);
            }

            return finalStatus;
        }

        private DeploymentRequestStatus FinalizeDestroyOutcome(
            EnvironmentApiModel environment,
            DeploymentRequestDetail? requestDetail,
            DeploymentRequestStatus finalStatus,
            DeploymentRequestApiModel? sourceRequest)
        {
            if (finalStatus == DeploymentRequestStatus.Completed)
            {
                return FinalizeCompletedDestroyOutcome(environment, requestDetail, sourceRequest);
            }

            if (IsTerminalFailureStatus(finalStatus))
            {
                MarkDestroyTeardownFailed(environment, finalStatus, sourceRequest);
            }

            return finalStatus;
        }

        private DeploymentRequestStatus FinalizeCompletedDestroyOutcome(
            EnvironmentApiModel environment,
            DeploymentRequestDetail? requestDetail,
            DeploymentRequestApiModel? sourceRequest)
        {
            var sourceRequestId = sourceRequest?.Id ?? 0;
            if (HasRemainingActiveDestroyRequests(environment.EnvironmentName, sourceRequestId, requestDetail))
            {
                return DeploymentRequestStatus.Completed;
            }

            if (sourceRequestId > 0 && IsEnvironmentAlreadyTeardownFailed(environment))
            {
                return DeploymentRequestStatus.Completed;
            }

            if (!ShouldDeleteEnvironmentOnTeardown(requestDetail))
            {
                _environmentsPersistentSource.UpdateEphemeralState(
                    environment.EnvironmentId,
                    EphemeralEnvironmentStates.TornDown);
                environment.EphemeralState = EphemeralEnvironmentStates.TornDown;
                return DeploymentRequestStatus.Completed;
            }

            return DeleteEnvironmentOrMarkTeardownFailed(environment);
        }

        private bool IsEnvironmentAlreadyTeardownFailed(EnvironmentApiModel environment)
        {
            var freshEnvironment = !string.IsNullOrWhiteSpace(environment.EnvironmentName)
                ? _environmentsPersistentSource.GetEnvironment(environment.EnvironmentName)
                : null;
            if (freshEnvironment != null && !string.IsNullOrWhiteSpace(freshEnvironment.EphemeralState))
            {
                environment.EphemeralState = freshEnvironment.EphemeralState;
            }

            return string.Equals(
                environment.EphemeralState,
                EphemeralEnvironmentStates.TeardownFailed,
                StringComparison.OrdinalIgnoreCase);
        }

        private DeploymentRequestStatus DeleteEnvironmentOrMarkTeardownFailed(EnvironmentApiModel environment)
        {
            try
            {
                if (_environmentsPersistentSource.DeleteEnvironmentInternal(environment.EnvironmentId))
                {
                    environment.EphemeralState = EphemeralEnvironmentStates.TornDown;
                    return DeploymentRequestStatus.Completed;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to delete ephemeral environment '{EnvironmentName}' ({EnvironmentId}) after destroy; transitioning to TeardownFailed.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
            }

            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentId,
                EphemeralEnvironmentStates.TeardownFailed);
            environment.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            return DeploymentRequestStatus.Failed;
        }

        private void MarkDestroyTeardownFailed(
            EnvironmentApiModel environment,
            DeploymentRequestStatus finalStatus,
            DeploymentRequestApiModel? sourceRequest)
        {
            _environmentsPersistentSource.UpdateEphemeralState(
                environment.EnvironmentId,
                EphemeralEnvironmentStates.TeardownFailed);
            environment.EphemeralState = EphemeralEnvironmentStates.TeardownFailed;
            _logger.LogWarning(
                "Destroy request {RequestId} for ephemeral environment '{EnvironmentName}' ended with status '{FinalStatus}'; marked TeardownFailed without cancelling remaining sibling destroy requests.",
                sourceRequest?.Id ?? 0,
                environment.EnvironmentName,
                finalStatus);
        }

        private DeploymentRequestStatus FinalizeCompletedLifecycleOutcome(
            EnvironmentApiModel environment,
            DeploymentRequestDetail requestDetail,
            DeploymentRequestStatus finalStatus,
            DeploymentRequestApiModel? sourceRequest,
            int? expectedEnvironmentId)
        {
            var deferredValidationTokens = GetDeferredValidationComponentTokens(requestDetail);
            if (deferredValidationTokens.Count > 0)
            {
                TrySubmitDeferredValidationRequest(
                    environment,
                    requestDetail,
                    sourceRequest,
                    deferredValidationTokens,
                    expectedEnvironmentId);
                return finalStatus;
            }

            if (ShouldTransitionToTestingState(requestDetail))
            {
                if (_environmentsPersistentSource.TryTransitionEphemeralState(
                        environment.EnvironmentName,
                        new[]
                        {
                            EphemeralEnvironmentStates.Provisioning,
                            EphemeralEnvironmentStates.ProvisionFailed,
                            EphemeralEnvironmentStates.ValidationFailed,
                            EphemeralEnvironmentStates.Ready
                        },
                        EphemeralEnvironmentStates.Testing,
                        expectedEnvironmentId))
                {
                    environment.EphemeralState = EphemeralEnvironmentStates.Testing;
                }

                return finalStatus;
            }

            if (_environmentsPersistentSource.TryTransitionEphemeralState(
                    environment.EnvironmentName,
                    new[]
                    {
                        EphemeralEnvironmentStates.Provisioning,
                        EphemeralEnvironmentStates.ProvisionFailed,
                        EphemeralEnvironmentStates.Testing,
                        EphemeralEnvironmentStates.ValidationFailed
                    },
                    EphemeralEnvironmentStates.Ready,
                    expectedEnvironmentId))
            {
                environment.EphemeralState = EphemeralEnvironmentStates.Ready;
            }

            return finalStatus;
        }

        private void FinalizeFailedLifecycleOutcome(
            EnvironmentApiModel environment,
            int? expectedEnvironmentId)
        {
            if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase))
            {
                if (_environmentsPersistentSource.TryTransitionEphemeralState(
                        environment.EnvironmentName,
                        new[] { EphemeralEnvironmentStates.Provisioning },
                        EphemeralEnvironmentStates.ProvisionFailed,
                        expectedEnvironmentId))
                {
                    environment.EphemeralState = EphemeralEnvironmentStates.ProvisionFailed;
                }
            }
            else if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase))
            {
                if (_environmentsPersistentSource.TryTransitionEphemeralState(
                        environment.EnvironmentName,
                        new[] { EphemeralEnvironmentStates.Testing },
                        EphemeralEnvironmentStates.ValidationFailed,
                        expectedEnvironmentId))
                {
                    environment.EphemeralState = EphemeralEnvironmentStates.ValidationFailed;
                }
            }
        }

        private void TrySubmitDeferredValidationRequest(
            EnvironmentApiModel environment,
            DeploymentRequestDetail requestDetail,
            DeploymentRequestApiModel? sourceRequest,
            IReadOnlyList<string> deferredValidationTokens,
            int? expectedEnvironmentId)
        {
            if (sourceRequest is null)
            {
                _logger.LogError(
                    "Cannot submit deferred validation request for ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) because source request is null; marking ProvisionFailed.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                TryMarkProvisionFailed(environment, expectedEnvironmentId);
                return;
            }

            if (IsTeardownState(environment.EphemeralState))
            {
                _logger.LogInformation(
                    "Skipping deferred validation submission for ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) because state is '{EphemeralState}'.",
                    environment.EnvironmentName,
                    environment.EnvironmentId,
                    environment.EphemeralState);
                return;
            }

            var attemptKey = BuildValidationAttemptKey(sourceRequest);
            if (!EnsureDeferredValidationChildSubmitted(
                    environment,
                    requestDetail,
                    sourceRequest,
                    deferredValidationTokens,
                    attemptKey,
                    expectedEnvironmentId))
            {
                return;
            }

            TransitionEnvironmentToTesting(environment, expectedEnvironmentId);
        }

        private void TransitionEnvironmentToTesting(EnvironmentApiModel environment, int? expectedEnvironmentId)
        {
            if (_environmentsPersistentSource.TryTransitionEphemeralState(
                    environment.EnvironmentName,
                    new[] { EphemeralEnvironmentStates.Provisioning, EphemeralEnvironmentStates.ProvisionFailed },
                    EphemeralEnvironmentStates.Testing,
                    expectedEnvironmentId))
            {
                environment.EphemeralState = EphemeralEnvironmentStates.Testing;
            }
            else
            {
                _logger.LogInformation(
                    "Deferred validation request submitted for ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}), but state transition to Testing was skipped (already transitioned or superseded).",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
            }
        }

        private bool EnsureDeferredValidationChildSubmitted(
            EnvironmentApiModel environment,
            DeploymentRequestDetail requestDetail,
            DeploymentRequestApiModel sourceRequest,
            IReadOnlyList<string> deferredValidationTokens,
            string attemptKey,
            int? expectedEnvironmentId)
        {
            if (HasExistingValidationChildRequest(environment.EnvironmentName, sourceRequest.Id, attemptKey))
            {
                _logger.LogInformation(
                    "Deferred validation child request already exists for ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}, AttemptKey: {AttemptKey}); skipping duplicate submission.",
                    environment.EnvironmentName,
                    environment.EnvironmentId,
                    attemptKey);
                return true;
            }

            try
            {
                SubmitDeferredValidationRequest(environment, requestDetail, sourceRequest, deferredValidationTokens, attemptKey);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to submit deferred validation request for ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}); marking ProvisionFailed without transitioning to Testing.",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
                TryMarkProvisionFailed(environment, expectedEnvironmentId);
                return false;
            }
        }

        private void TryMarkProvisionFailed(EnvironmentApiModel environment, int? expectedEnvironmentId)
        {
            if (_environmentsPersistentSource.TryTransitionEphemeralState(
                    environment.EnvironmentName,
                    new[] { EphemeralEnvironmentStates.Provisioning, EphemeralEnvironmentStates.ProvisionFailed },
                    EphemeralEnvironmentStates.ProvisionFailed,
                    expectedEnvironmentId))
            {
                environment.EphemeralState = EphemeralEnvironmentStates.ProvisionFailed;
            }
            else
            {
                _logger.LogWarning(
                    "Skipped transitioning ephemeral environment '{EnvironmentName}' (Id: {EnvironmentId}) to ProvisionFailed; environment state was left unchanged (e.g., concurrent TearingDown).",
                    environment.EnvironmentName,
                    environment.EnvironmentId);
            }
        }

        private static bool IsTeardownState(string? ephemeralState) =>
            string.Equals(ephemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ephemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ephemeralState, EphemeralEnvironmentStates.TeardownFailed, StringComparison.OrdinalIgnoreCase);

        private static string BuildValidationAttemptKey(DeploymentRequestApiModel sourceRequest)
        {
            var attemptTimestamp = sourceRequest.StartedTime ?? sourceRequest.RequestedTime ?? DateTimeOffset.MinValue;
            return FormattableString.Invariant($"{sourceRequest.Id}:{attemptTimestamp.UtcDateTime.Ticks}");
        }

        private bool HasExistingValidationChildRequest(string environmentName, int sourceRequestId, string attemptKey)
        {
            if (string.IsNullOrWhiteSpace(environmentName) || sourceRequestId <= 0)
            {
                return false;
            }

            return _requestsPersistentSource.HasRequestWithProperty(
                environmentName,
                TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                attemptKey,
                excludeFailedAndCancelled: true);
        }

        private void SubmitDeferredValidationRequest(
            EnvironmentApiModel environment,
            DeploymentRequestDetail requestDetail,
            DeploymentRequestApiModel sourceRequest,
            IReadOnlyList<string> deferredValidationTokens,
            string attemptKey)
        {
            var resolvedComponentNames = ResolveDeferredValidationComponentNames(
                environment.EnvironmentName,
                deferredValidationTokens);
            var buildDetail = BuildDeferredValidationBuildDetail(requestDetail, sourceRequest);
            var validationProperties = BuildDeferredValidationProperties(
                requestDetail,
                environment.EnvironmentId,
                sourceRequest.Id,
                attemptKey);
            var userName = !string.IsNullOrWhiteSpace(sourceRequest.UserName)
                ? sourceRequest.UserName
                : "system:ephemeral-validation";

            var validationDetail = new DeploymentRequestDetail
            {
                EnvironmentName = environment.EnvironmentName,
                BuildDetail = buildDetail,
                Components = resolvedComponentNames,
                Properties = validationProperties
            };

            var validationRequestId = _requestsPersistentSource.SubmitRequest(new DeploymentRequest
            {
                RequestDetails = _requestDetailSerializer.Serialize(validationDetail),
                UserName = userName,
                RequestedTime = DateTimeOffset.UtcNow,
                Project = buildDetail.Project,
                Environment = environment.EnvironmentName,
                BuildNumber = buildDetail.BuildNumber,
                Components = string.Join("|", resolvedComponentNames),
                IsProd = false
            });

            if (validationRequestId <= 0)
            {
                throw new InvalidOperationException(
                    $"SubmitRequest returned invalid ID {validationRequestId} for deferred validation request on ephemeral environment '{environment.EnvironmentName}'.");
            }
        }

        private List<string> ResolveDeferredValidationComponentNames(
            string environmentName,
            IReadOnlyList<string> deferredValidationTokens)
        {
            var byId = new Dictionary<int, string>();
            var mappedProjects = _environmentsPersistentSource.GetMappedProjects(environmentName);
            if (mappedProjects != null)
            {
                foreach (var project in mappedProjects)
                {
                    var components = _manageProjectsPersistentSource.GetOrderedComponents(project.ProjectId);
                    if (components != null)
                    {
                        IndexComponentsById(components, byId);
                    }
                }
            }

            return deferredValidationTokens
                .Select(token => int.TryParse(token, out var componentId) && byId.TryGetValue(componentId, out var componentName)
                    ? componentName
                    : token)
                .ToList();
        }

        private static BuildDetail BuildDeferredValidationBuildDetail(
            DeploymentRequestDetail requestDetail,
            DeploymentRequestApiModel sourceRequest)
        {
            var deferredBuildNum = requestDetail.Properties
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.DeferredValidationBuildNumPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;
            var deferredBuildUrl = requestDetail.Properties
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;

            var projectName = sourceRequest.Project ?? string.Empty;
            var buildNumber = !string.IsNullOrWhiteSpace(deferredBuildNum)
                ? deferredBuildNum
                : (sourceRequest.BuildNumber ?? "ephemeral-validation");
            var dropLocation = ResolveValidationDropLocation(
                requestDetail.BuildDetail?.DropLocation,
                sourceRequest.DropLocation,
                deferredBuildUrl);
            var buildUri = ResolveValidationBuildUri(sourceRequest.BuildUri, deferredBuildUrl);

            return new BuildDetail
            {
                Project = projectName,
                BuildNumber = buildNumber,
                DropLocation = dropLocation,
                Uri = buildUri
            };
        }

        private static string ResolveValidationDropLocation(
            string? requestDropLocation,
            string? sourceDropLocation,
            string? deferredBuildUrl)
        {
            if (IsUsableDropLocation(requestDropLocation))
            {
                return requestDropLocation!;
            }

            if (IsUsableDropLocation(sourceDropLocation))
            {
                return sourceDropLocation!;
            }

            return IsUsableDropLocation(deferredBuildUrl)
                ? deferredBuildUrl!.Trim()
                : CatalogSentinels.BundledCatalogPrefix;
        }

        private static string ResolveValidationBuildUri(string? sourceBuildUri, string? deferredBuildUrl)
        {
            if (!IsCatalogSentinelValue(sourceBuildUri) &&
                sourceBuildUri!.StartsWith("vstfs://", StringComparison.OrdinalIgnoreCase))
            {
                return sourceBuildUri;
            }

            return !string.IsNullOrWhiteSpace(deferredBuildUrl)
                ? NormalizeBuildUriValue(deferredBuildUrl)
                : NormalizeBuildUriValue(sourceBuildUri);
        }

        private static List<PropertyPair> BuildDeferredValidationProperties(
            DeploymentRequestDetail requestDetail,
            int environmentId,
            int sourceRequestId,
            string attemptKey)
        {
            var validationProperties = requestDetail.Properties
                .Where(p => !string.Equals(p.Name, TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.DeferredValidationBuildNumPropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.DeferredValidationBuildUrlPropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(p.Name, TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            validationProperties.Add(new PropertyPair(
                TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName,
                EphemeralEnvironmentStates.Ready));
            validationProperties.Add(new PropertyPair(
                TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                environmentId.ToString(CultureInfo.InvariantCulture)));
            validationProperties.Add(new PropertyPair(
                TerraformDestroyOperationConstants.ValidationParentRequestIdPropertyName,
                sourceRequestId.ToString(CultureInfo.InvariantCulture)));
            validationProperties.Add(new PropertyPair(
                TerraformDestroyOperationConstants.ValidationParentAttemptKeyPropertyName,
                attemptKey));

            return validationProperties;
        }

        private void UpdateEphemeralStateByIdOrName(EnvironmentApiModel environment, string state)
        {
            if (environment.EnvironmentId > 0)
            {
                _environmentsPersistentSource.UpdateEphemeralState(environment.EnvironmentId, state);
            }
            else
            {
                _environmentsPersistentSource.UpdateEphemeralState(environment.EnvironmentName, state);
            }
        }

        private List<DeploymentRequestApiModel> GetActiveSiblingDestroyRequests(string? environmentName, int excludedRequestId)
        {
            if (string.IsNullOrWhiteSpace(environmentName) || excludedRequestId <= 0)
            {
                return new List<DeploymentRequestApiModel>();
            }

            return _requestActivityReader
                .GetNonTerminalRequestsForEnvironment(environmentName)
                .Where(r =>
                    r.Id != excludedRequestId &&
                    TerraformRequestXmlInspector.IsDestroyRequestXml(r.RequestDetails))
                .ToList();
        }

        private bool HasRemainingActiveDestroyRequests(
            string? environmentName,
            int completedRequestId,
            DeploymentRequestDetail? requestDetail = null)
        {
            if (GetActiveSiblingDestroyRequests(environmentName, completedRequestId).Count > 0)
            {
                return true;
            }

            if (completedRequestId <= 0 || requestDetail?.Properties == null)
            {
                return false;
            }

            var batchCountRaw = requestDetail.Properties
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.DestroyBatchCountPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (!int.TryParse(batchCountRaw, out var expectedBatchCount) || expectedBatchCount <= 1)
            {
                return false;
            }

            var expectedSiblingCount = expectedBatchCount - 1;
            var completedSiblingIds = CollectCompletedSiblingIds(environmentName, completedRequestId, requestDetail, expectedSiblingCount);
            return completedSiblingIds.Count < expectedSiblingCount;
        }

        private HashSet<int> CollectCompletedSiblingIds(
            string? environmentName,
            int completedRequestId,
            DeploymentRequestDetail requestDetail,
            int expectedSiblingCount)
        {
            var completedSiblingIds = new HashSet<int>();
            var explicitSiblingIds = ParseExplicitSiblingDestroyIds(requestDetail, completedRequestId);
            foreach (var siblingId in explicitSiblingIds)
            {
                var siblingStatus = _requestsPersistentSource.GetRequestStatus(siblingId)?.Status;
                if (string.Equals(siblingStatus, DeploymentRequestStatus.Completed.ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    completedSiblingIds.Add(siblingId);
                }
            }

            if (completedSiblingIds.Count >= expectedSiblingCount)
            {
                return completedSiblingIds;
            }

            var batchCorrelationId = GetDestroyBatchCorrelationId(requestDetail);
            if (!string.IsNullOrWhiteSpace(batchCorrelationId) && !string.IsNullOrWhiteSpace(environmentName))
            {
                var correlatedCompletedIds = _requestsPersistentSource.GetCompletedDestroyRequestIdsByCorrelation(
                    environmentName,
                    batchCorrelationId) ?? Array.Empty<int>();

                foreach (var candidateId in correlatedCompletedIds)
                {
                    if (candidateId != completedRequestId)
                    {
                        completedSiblingIds.Add(candidateId);
                    }
                }
            }

            return completedSiblingIds;
        }

        private static bool IsTerminalFailureStatus(DeploymentRequestStatus status) =>
            status == DeploymentRequestStatus.Failed ||
            status == DeploymentRequestStatus.Errored ||
            status == DeploymentRequestStatus.Cancelled ||
            status == DeploymentRequestStatus.Abandoned;

        private static List<string> GetDeferredValidationComponentTokens(DeploymentRequestDetail requestDetail)
        {
            var raw = requestDetail.Properties
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (string.IsNullOrWhiteSpace(raw))
            {
                return new List<string>();
            }

            return raw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }

        private static void IndexComponentsById(IEnumerable<ComponentApiModel> components, IDictionary<int, string> byId)
        {
            foreach (var component in components)
            {
                if (component.ComponentId.HasValue && !string.IsNullOrWhiteSpace(component.ComponentName))
                {
                    byId[component.ComponentId.Value] = component.ComponentName;
                }

                if (component.Children is { Count: > 0 })
                {
                    IndexComponentsById(component.Children, byId);
                }
            }
        }

        private static bool IsCatalogSentinelValue(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ||
                   string.Equals(value, CatalogSentinels.BundledCatalogPrefix, StringComparison.OrdinalIgnoreCase) ||
                   value.StartsWith(CatalogSentinels.CatalogSchemePrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeBuildUriValue(string? rawBuildUrl)
        {
            if (string.IsNullOrWhiteSpace(rawBuildUrl))
            {
                return string.Empty;
            }

            var trimmed = rawBuildUrl.Trim();
            return TryExtractBuildId(trimmed, out var buildId)
                ? FormattableString.Invariant($"vstfs:///Build/Build/{buildId}")
                : trimmed;
        }

        private static bool IsUsableDropLocation(string? candidate)
        {
            if (IsCatalogSentinelValue(candidate))
            {
                return false;
            }

            var trimmed = candidate!.Trim();
            if (trimmed.StartsWith("vstfs://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !((trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                     TryExtractBuildId(trimmed, out _) &&
                     !trimmed.Contains("/artifacts", StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryExtractBuildId(string rawBuildUrl, out int buildId)
        {
            if (CatalogSentinels.TryParseBuildIdFromUri(rawBuildUrl, out buildId))
            {
                return true;
            }

            if (Uri.TryCreate(rawBuildUrl, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Query))
            {
                foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (segment.StartsWith("buildId=", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(segment["buildId=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out buildId))
                    {
                        return true;
                    }
                }
            }

            buildId = 0;
            return false;
        }

        internal static int? GetExpectedEphemeralEnvironmentId(DeploymentRequestDetail? requestDetail)
        {
            var raw = requestDetail?.Properties?
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;

            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
                ? parsed
                : null;
        }

        private static bool IsEphemeralLifecycleRequest(DeploymentRequestDetail? requestDetail) =>
            requestDetail?.Properties is { Count: > 0 } &&
            requestDetail.Properties.Any(p =>
                string.Equals(p.Name, TerraformDestroyOperationConstants.RunValidationRequestPropertyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Name, TerraformDestroyOperationConstants.DeferredValidationComponentsPropertyName, StringComparison.OrdinalIgnoreCase));

        private static bool ShouldTransitionToTestingState(DeploymentRequestDetail requestDetail) =>
            requestDetail.Properties.Any(p =>
                (string.Equals(p.Name, TerraformDestroyOperationConstants.RunValidationRequestPropertyName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Value, "true", StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(p.Name, TerraformDestroyOperationConstants.EphemeralTargetStatePropertyName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Value, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase)));

        private static HashSet<int> ParseExplicitSiblingDestroyIds(
            DeploymentRequestDetail requestDetail,
            int completedRequestId)
        {
            var siblingIds = new HashSet<int>();
            var siblingIdsRaw = requestDetail.Properties
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;

            if (string.IsNullOrWhiteSpace(siblingIdsRaw))
            {
                return siblingIds;
            }

            foreach (var token in siblingIdsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (int.TryParse(token, out var parsedId) && parsedId > 0 && parsedId != completedRequestId)
                {
                    siblingIds.Add(parsedId);
                }
            }

            return siblingIds;
        }

        private static string? GetDestroyBatchCorrelationId(DeploymentRequestDetail? requestDetail)
        {
            return requestDetail?.Properties?
                .FirstOrDefault(p => string.Equals(
                    p.Name,
                    TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName,
                    StringComparison.OrdinalIgnoreCase))
                ?.Value;
        }

        internal static bool ShouldDeleteEnvironmentOnTeardown(DeploymentRequestDetail? requestDetail)
        {
            if (requestDetail?.Properties == null)
            {
                return true;
            }

            if (requestDetail.Properties.Any(p =>
                (string.Equals(p.Name, TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Value, "false", StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(p.Name, TerraformDestroyOperationConstants.TeardownPolicyPropertyName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(p.Value, TerraformDestroyOperationConstants.TeardownPolicyKeepRecordValue, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }

            return true;
        }
    }
}
