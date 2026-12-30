using Dorc.ApiModel;
using Dorc.Core;

namespace Dorc.Monitor.RequestProcessors
{
    public interface IEphemeralLifecycleFinalizer
    {
        DeploymentRequestStatus FinalizeRequestOutcome(
            EnvironmentApiModel? environment,
            DeploymentRequestDetail? requestDetail,
            bool isDestroyRequest,
            DeploymentRequestStatus finalStatus,
            DeploymentRequestApiModel? sourceRequest = null);

        void MarkFailureOnUnhandledException(
            EnvironmentApiModel? environment,
            bool isDestroyRequest,
            string? fallbackEnvironmentName,
            DeploymentRequestDetail? requestDetail = null);
    }
}
