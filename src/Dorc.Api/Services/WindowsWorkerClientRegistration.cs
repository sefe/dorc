using Dorc.Api.Interfaces;

namespace Dorc.Api.Services
{
    public static class WindowsWorkerClientRegistration
    {
        public static IServiceCollection AddWindowsWorkerClient(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            var workerEnabled = configuration.GetValue<bool>("WindowsWorker:Enabled");
            if (workerEnabled)
            {
                var sharedKey = configuration["WindowsWorker:SharedKey"];
                if (string.IsNullOrWhiteSpace(sharedKey))
                {
                    throw new InvalidOperationException(
                        "WindowsWorker:Enabled=true but WindowsWorker:SharedKey is missing or blank.");
                }

                var url = configuration["WindowsWorker:Url"];
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new InvalidOperationException("WindowsWorker:Enabled=true but WindowsWorker:Url is missing");
                }

                if (!Uri.TryCreate(url, UriKind.Absolute, out var workerUri)
                    || (workerUri.Scheme != Uri.UriSchemeHttp && workerUri.Scheme != Uri.UriSchemeHttps)
                    || !workerUri.IsLoopback
                    || workerUri.HostNameType == UriHostNameType.IPv6)
                {
                    throw new InvalidOperationException(
                        $"WindowsWorker:Url must be an IPv4 loopback http(s) address (got '{url}').");
                }

                var workerBaseAddress = new Uri(workerUri.GetLeftPart(UriPartial.Authority) + "/");

                services.AddTransient<WorkerKeyDelegatingHandler>();
                services
                    .AddHttpClient<IWindowsWorkerClient, HttpWindowsWorkerClient>(client =>
                    {
                        client.BaseAddress = workerBaseAddress;
                        // Daemon restart waits up to 30s for Stop plus 30s for Start before re-probing,
                        // so the worker client timeout must exceed 60s to avoid returning 503 mid-restart.
                        client.Timeout = TimeSpan.FromSeconds(90);
                    })
                    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                    {
                        AllowAutoRedirect = false,
                        UseProxy = false
                    })
                    .RedactLoggedHeaders(new[] { WorkerKeyDelegatingHandler.HeaderName })
                    .AddHttpMessageHandler<WorkerKeyDelegatingHandler>();
            }
            else
            {
                services.AddSingleton<IWindowsWorkerClient, WorkerUnavailableClient>();
            }

            return services;
        }
    }
}
