using Microsoft.Extensions.Logging;

namespace Dorc.Monitor.RequestProcessors
{
    public interface IPendingRequestProcessor
    {
        Task ExecuteAsync(RequestToProcessDto requestToExecute, CancellationToken cancellationToken, ILoggerFactory loggerFactory);
    }
}
