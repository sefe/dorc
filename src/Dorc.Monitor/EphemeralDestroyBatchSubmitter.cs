using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Terraform;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;

namespace Dorc.Monitor
{
    public interface IEphemeralDestroyBatchSubmitter
    {
        bool CancelInFlightNonDestroyRequests(
            IReadOnlyList<InFlightNonDestroyRequestDecision> decisions,
            string actor);

        void SubmitDestroyBatches(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool retainMetadataAfterTeardown,
            string actor);
    }

    public sealed class EphemeralDestroyBatchSubmitter : IEphemeralDestroyBatchSubmitter
    {
        private readonly ILogger<EphemeralDestroyBatchSubmitter> _logger;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly DeploymentRequestDetailSerializer _serializer;

        public EphemeralDestroyBatchSubmitter(
            ILogger<EphemeralDestroyBatchSubmitter> logger,
            IRequestsPersistentSource requestsPersistentSource,
            DeploymentRequestDetailSerializer requestDetailSerializer)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentNullException.ThrowIfNull(requestsPersistentSource);
            ArgumentNullException.ThrowIfNull(requestDetailSerializer);

            _logger = logger;
            _requestsPersistentSource = requestsPersistentSource;
            _serializer = requestDetailSerializer;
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

        public void SubmitDestroyBatches(
            EnvironmentApiModel environment,
            IReadOnlyList<EphemeralTeardownBatch> projectBatches,
            bool retainMetadataAfterTeardown,
            string actor)
        {
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(projectBatches);

            var batchCorrelationId = projectBatches.Count > 1
                ? Guid.NewGuid().ToString("N")
                : null;
            var submittedRequestIds = new List<int>(projectBatches.Count);

            foreach (var batch in projectBatches)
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

            EphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(
                _requestsPersistentSource,
                submittedRequestIds,
                batchCorrelationId);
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

            var destroyRequestProperties = EphemeralTeardownPlanner.BuildDestroyBatchProperties(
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
                c => c.TerraformSourceType != TerraformSourceType.Catalog);
            var priorRequest = nonCatalogComponent is not null
                ? _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                    environment.EnvironmentName,
                    batch.Project.ProjectName,
                    nonCatalogComponent.ComponentId)
                : null;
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
    }
}
