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

        IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalNonProdRequests();

        IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalRequestsForEnvironment(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null);

        bool HasActiveDestroyRequest(string environmentName);

        bool HasActiveDestroyRequest(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests);

        IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(string environmentName);

        IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests);

        bool HasInFlightCancellingNonDestroyRequests(string environmentName);

        bool HasInFlightCancellingNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests);
    }
}
