using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Core.Terraform
{
    public sealed class EphemeralRequestActivityReader : IEphemeralRequestActivityReader
    {
        public static readonly IReadOnlyList<DeploymentRequestStatus> NonTerminalRequestStatuses = new[]
        {
            DeploymentRequestStatus.Pending,
            DeploymentRequestStatus.Running,
            DeploymentRequestStatus.Requesting,
            DeploymentRequestStatus.WaitingConfirmation,
            DeploymentRequestStatus.Confirmed,
            DeploymentRequestStatus.Paused,
            DeploymentRequestStatus.Restarting,
            DeploymentRequestStatus.Cancelling
        };

        private readonly IRequestsPersistentSource _requestsPersistentSource;

        public EphemeralRequestActivityReader(IRequestsPersistentSource requestsPersistentSource)
        {
            _requestsPersistentSource = requestsPersistentSource ?? throw new ArgumentNullException(nameof(requestsPersistentSource));
        }

        public IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalNonProdRequests(string environmentName)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
            {
                return Array.Empty<DeploymentRequestApiModel>();
            }

            return (_requestsPersistentSource.GetRequestsForEnvironmentWithStatuses(
                    environmentName,
                    NonTerminalRequestStatuses,
                    nonProdOnly: true)
                ?? Array.Empty<DeploymentRequestApiModel>())
                .ToList();
        }

        public IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalRequestsForEnvironment(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null)
        {
            var source = nonTerminalRequests ?? GetNonTerminalNonProdRequests(environmentName);
            return source
                .Where(request => string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public bool HasActiveDestroyRequest(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null)
        {
            var source = nonTerminalRequests ?? GetNonTerminalNonProdRequests(environmentName);
            return source.Any(request =>
                string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                && TerraformRequestXmlInspector.IsDestroyRequestXml(request.RequestDetails));
        }

        public IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null)
        {
            var source = nonTerminalRequests ?? GetNonTerminalNonProdRequests(environmentName);
            var decisions = new List<InFlightNonDestroyRequestDecision>();
            foreach (var request in source)
            {
                if (!string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                    || TerraformRequestXmlInspector.IsDestroyRequestXml(request.RequestDetails))
                {
                    continue;
                }

                decisions.Add(ClassifyInFlightRequest(request));
            }

            return decisions;
        }

        public bool HasInFlightCancellingNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null)
        {
            var source = nonTerminalRequests ?? GetNonTerminalNonProdRequests(environmentName);
            return source.Any(request =>
                string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                && !TerraformRequestXmlInspector.IsDestroyRequestXml(request.RequestDetails)
                && string.Equals(request.Status, DeploymentRequestStatus.Cancelling.ToString(), StringComparison.OrdinalIgnoreCase));
        }

        private static InFlightNonDestroyRequestDecision ClassifyInFlightRequest(DeploymentRequestApiModel request)
        {
            if (string.Equals(request.Status, DeploymentRequestStatus.Cancelling.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return new InFlightNonDestroyRequestDecision(request, null, true);
            }

            var isRunning =
                string.Equals(request.Status, DeploymentRequestStatus.Running.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Status, DeploymentRequestStatus.Requesting.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Status, DeploymentRequestStatus.Restarting.ToString(), StringComparison.OrdinalIgnoreCase);

            var nextStatus = isRunning
                ? DeploymentRequestStatus.Cancelling
                : DeploymentRequestStatus.Cancelled;

            return new InFlightNonDestroyRequestDecision(request, nextStatus, isRunning);
        }
    }
}
