using Dorc.ApiModel;

namespace Dorc.Core.Terraform
{
    public interface IEphemeralRequestActivityReader
    {
        IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalNonProdRequests(string environmentName);

        IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalRequestsForEnvironment(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null);

        bool HasActiveDestroyRequest(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null);

        IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null);

        bool HasInFlightCancellingNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null);
    }
}
