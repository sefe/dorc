using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.Terraform;
using Dorc.Monitor.RequestProcessors;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor
{
    public sealed record EphemeralDestroyBatchSubmissionResult(
        IReadOnlyList<int> SubmittedRequestIds,
        Exception? Failure);

    public interface IEphemeralDestroyBatchSubmitter
    {
        EphemeralTeardownPlan ResolveTeardownPlan(EnvironmentApiModel environment);

        bool CancelInFlightNonDestroyRequests(
            IReadOnlyList<InFlightNonDestroyRequestDecision> decisions,
            string actor);

        Task<EphemeralDestroyBatchSubmissionResult> SubmitDestroyBatchesAsync(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool retainMetadataAfterTeardown,
            string actor,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralDestroyBatchSubmitter : IEphemeralDestroyBatchSubmitter
    {
        private readonly ILogger<EphemeralDestroyBatchSubmitter> _logger;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IDeploymentRequestDetailSerializer _serializer;
        private readonly IEphemeralTeardownPlanner _teardownPlanner;

        public EphemeralDestroyBatchSubmitter(
            ILogger<EphemeralDestroyBatchSubmitter> logger,
            IRequestsPersistentSource requestsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IDeploymentRequestDetailSerializer requestDetailSerializer,
            IEphemeralTeardownPlanner teardownPlanner)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(requestsPersistentSource);
            ArgumentNullException.ThrowIfNull(environmentTemplatesPersistentSource);
            ArgumentNullException.ThrowIfNull(requestDetailSerializer);
            ArgumentNullException.ThrowIfNull(teardownPlanner);

            _logger = logger;
            _requestsPersistentSource = requestsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _serializer = requestDetailSerializer;
            _teardownPlanner = teardownPlanner;
        }

        public EphemeralTeardownPlan ResolveTeardownPlan(EnvironmentApiModel environment)
        {
            ArgumentNullException.ThrowIfNull(environment);

            var template = environment.TemplateId.HasValue
                ? _environmentTemplatesPersistentSource.GetTemplateById(environment.TemplateId.Value)
                : null;

            return _teardownPlanner.ResolveTeardownPlan(
                environment,
                template,
                includeInventoryAndStatusFallback: true);
        }

        public bool CancelInFlightNonDestroyRequests(
            IReadOnlyList<InFlightNonDestroyRequestDecision> decisions,
            string actor)
        {
            ArgumentNullException.ThrowIfNull(decisions);

            var hasInFlightCancellingRequests = false;
            foreach (var decision in decisions)
            {
                if (decision.RequiresWaitForCancellation)
                {
                    hasInFlightCancellingRequests = true;
                }

                if (decision.NextStatus.HasValue)
                {
                    _requestsPersistentSource.UpdateRequestStatus(
                        decision.Request.Id,
                        decision.NextStatus.Value,
                        actor,
                        DateTimeOffset.UtcNow);
                }
            }

            return hasInFlightCancellingRequests;
        }

        public Task<EphemeralDestroyBatchSubmissionResult> SubmitDestroyBatchesAsync(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool retainMetadataAfterTeardown,
            string actor,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(projectBatches);

            var batchCorrelationId = projectBatches.Count > 1
                ? Guid.NewGuid().ToString("N")
                : null;
            var submittedRequestIds = new List<int>(projectBatches.Count);

            foreach (var batch in projectBatches)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var requestDetail = BuildDestroyRequestDetail(
                        environment,
                        batch,
                        projectBatches.Count,
                        batchCorrelationId,
                        submittedRequestIds,
                        retainMetadataAfterTeardown);

                    var requestId = _requestsPersistentSource.SubmitRequest(new DeploymentRequest
                    {
                        RequestDetails = _serializer.Serialize(requestDetail),
                        UserName = actor,
                        RequestedTime = DateTimeOffset.UtcNow,
                        Project = batch.Project.ProjectName,
                        Environment = environment.EnvironmentName,
                        BuildNumber = requestDetail.BuildDetail.BuildNumber,
                        Components = string.Join("|", requestDetail.Components),
                        IsProd = false
                    });

                    if (requestId <= 0)
                    {
                        throw new InvalidOperationException($"SubmitRequest returned invalid ID {requestId}.");
                    }

                    submittedRequestIds.Add(requestId);
                    _logger.LogInformation(
                        "Submitted TTL teardown destroy request {RequestId} for expired ephemeral environment '{EnvironmentName}' (project '{ProjectName}').",
                        requestId,
                        environment.EnvironmentName,
                        batch.Project.ProjectName);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (submittedRequestIds.Count > 0)
                {
                    TryBackfillSubmittedSiblingIds(submittedRequestIds, batchCorrelationId, environment.EnvironmentName);
                    return Task.FromResult(new EphemeralDestroyBatchSubmissionResult(submittedRequestIds, ex));
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                _teardownPlanner.BackfillSiblingDestroyRequestIds(
                    submittedRequestIds,
                    batchCorrelationId);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (submittedRequestIds.Count > 0)
            {
                return Task.FromResult(new EphemeralDestroyBatchSubmissionResult(submittedRequestIds, ex));
            }

            return Task.FromResult(new EphemeralDestroyBatchSubmissionResult(submittedRequestIds, null));
        }

        private void TryBackfillSubmittedSiblingIds(
            IReadOnlyList<int> submittedRequestIds,
            string? batchCorrelationId,
            string environmentName)
        {
            if (submittedRequestIds.Count <= 1)
            {
                return;
            }

            try
            {
                _teardownPlanner.BackfillSiblingDestroyRequestIds(
                    submittedRequestIds,
                    batchCorrelationId);
            }
            catch (Exception backfillEx)
            {
                _logger.LogWarning(
                    backfillEx,
                    "Failed to backfill sibling destroy request IDs after partial submission for ephemeral environment '{EnvironmentName}'.",
                    environmentName);
            }
        }

        private DeploymentRequestDetail BuildDestroyRequestDetail(
            EnvironmentApiModel environment,
            EphemeralTeardownBatch batch,
            int totalBatchCount,
            string? batchCorrelationId,
            IReadOnlyList<int> priorSiblingIds,
            bool retainMetadataAfterTeardown)
        {
            var provisionedRequestProps = _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(
                environment.EnvironmentId,
                batch.Project.ProjectName);

            var destroyRequestProperties = _teardownPlanner.BuildDestroyBatchProperties(
                environment.EnvironmentId,
                batch,
                provisionedRequestProps,
                totalBatchCount,
                deleteEnvironmentOnSuccess: !retainMetadataAfterTeardown,
                batchCorrelationId,
                priorSiblingIds);

            var destroyProperties = destroyRequestProperties
                .Select(p => new PropertyPair(p.PropertyName, p.PropertyValue) { IsSensitive = p.IsSensitive })
                .ToList();

            var nonCatalogComponent = batch.Components.FirstOrDefault(
                c => c.ComponentType == ComponentType.PowerShell ||
                     c.TerraformSourceType != TerraformSourceType.Catalog);
            var priorRequest = nonCatalogComponent is not null
                ? _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                    environment.EnvironmentName,
                    batch.Project.ProjectName,
                    nonCatalogComponent.ComponentId)
                : null;
            if (priorRequest is null &&
                batch.Components.Any(c => c.ComponentType == ComponentType.PowerShell))
            {
                priorRequest = FindLatestNonDestroyPowerShellProvisionRequest(
                    environment.EnvironmentName,
                    batch.Project.ProjectName);
            }

            var destroyBuildNumber = !string.IsNullOrWhiteSpace(priorRequest?.BuildNumber)
                ? priorRequest.BuildNumber
                : "ephemeral-ttl-destroy";

            return new DeploymentRequestDetail
            {
                EnvironmentName = environment.EnvironmentName,
                BuildDetail = new BuildDetail
                {
                    Project = batch.Project.ProjectName,
                    Uri = priorRequest?.BuildUri ?? string.Empty,
                    DropLocation = priorRequest?.DropLocation ?? string.Empty,
                    BuildNumber = destroyBuildNumber
                },
                Components = batch.Components.Select(c => c.ComponentName).ToList(),
                Properties = destroyProperties
            };
        }

        private DeploymentRequestApiModel? FindLatestNonDestroyPowerShellProvisionRequest(
            string environmentName,
            string projectName)
        {
            var priorRequests = _requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                environmentName,
                new[]
                {
                    DeploymentRequestStatus.Completed,
                    DeploymentRequestStatus.Failed,
                    DeploymentRequestStatus.Running,
                    DeploymentRequestStatus.WaitingConfirmation
                },
                nonProdOnly: true);

            if (priorRequests is null)
            {
                return null;
            }

            return priorRequests
                .Where(r =>
                    (string.IsNullOrWhiteSpace(projectName) ||
                     string.Equals(r.Project, projectName, StringComparison.OrdinalIgnoreCase)) &&
                    (!string.IsNullOrWhiteSpace(r.DropLocation) || !string.IsNullOrWhiteSpace(r.BuildUri)) &&
                    !IsDestroyRequest(r))
                .OrderByDescending(r => r.Id)
                .FirstOrDefault();
        }

        private bool IsDestroyRequest(DeploymentRequestApiModel request)
        {
            if (string.IsNullOrWhiteSpace(request.RequestDetails))
            {
                return false;
            }

            try
            {
                var detail = _serializer.Deserialize(request.RequestDetails);
                return PendingRequestProcessor.IsDestroyRequest(detail);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
