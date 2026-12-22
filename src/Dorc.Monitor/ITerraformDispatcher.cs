using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Monitor.RunnerProcess;
using System.Text;

namespace Dorc.Monitor
{
    internal interface ITerraformDispatcher
    {
        bool Dispatch(
            ComponentApiModel component,
            DeploymentResultApiModel deploymentResult,
            IDictionary<string, VariableValue> properties,
            int requestId,
            bool isProduction,
            string environmentName,
            StringBuilder resultLogBuilder,
            TerraformRunnerOperations terreformOperation,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Use DispatchAsync.");

        Task<bool> DispatchAsync(
            ComponentApiModel component,
            DeploymentResultApiModel deploymentResult,
            IDictionary<string, VariableValue> properties,
            int requestId,
            bool isProduction,
            string environmentName,
            StringBuilder resultLogBuilder,
            TerraformRunnerOperations terreformOperation,
            CancellationToken cancellationToken)
            => Task.FromResult(Dispatch(
                component,
                deploymentResult,
                properties,
                requestId,
                isProduction,
                environmentName,
                resultLogBuilder,
                terreformOperation,
                cancellationToken));
    }
}