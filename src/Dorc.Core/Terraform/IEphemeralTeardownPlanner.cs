using Dorc.ApiModel;

namespace Dorc.Core.Terraform
{
    public sealed record EphemeralTeardownBatch(
        ProjectApiModel Project,
        IReadOnlyList<ComponentApiModel> Components);

    public sealed record EphemeralTeardownPlan(
        IReadOnlyList<EphemeralTeardownBatch> ProjectBatches,
        bool HasUnresolvedDurableComponents);

    public sealed record InFlightNonDestroyRequestDecision(
        DeploymentRequestApiModel Request,
        DeploymentRequestStatus? NextStatus,
        bool RequiresWaitForCancellation);

    public interface IEphemeralTeardownPlanner
    {
        EphemeralTeardownPlan ResolveTeardownPlan(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel? template,
            bool includeInventoryAndStatusFallback = false);

        List<RequestProperty> BuildDestroyBatchProperties(
            int environmentId,
            EphemeralTeardownBatch batch,
            IReadOnlyList<RequestProperty>? provisionedRequestProperties,
            int totalBatchCount,
            bool deleteEnvironmentOnSuccess,
            string? batchCorrelationId,
            IReadOnlyList<int>? priorSiblingDestroyRequestIds = null);

        void BackfillSiblingDestroyRequestIds(
            IReadOnlyList<int> submittedRequestIds,
            string? batchCorrelationId = null);
    }
}
