using Dorc.Core.Configuration;
using Microsoft.Extensions.Configuration;

namespace Dorc.Monitor
{
    internal class MonitorConfiguration : IMonitorConfiguration
    {
        private IConfigurationRoot configurationRoot;
        private readonly string appSettings = "AppSettings";

        public MonitorConfiguration(IConfigurationRoot configurationRoot)
        {
            this.configurationRoot = configurationRoot;
        }

        public bool IsProduction
        {
            get
            {
                return bool.Parse(configurationRoot
                .GetSection(appSettings)["IsProduction"] ?? "false");
            }
        }

        public bool EnvironmentIsProduction
        {
            get
            {
                return bool.Parse(configurationRoot
                .GetSection(appSettings)["EnvironmentIsProduction"] ?? "false");
            }
        }

        public int RequestProcessingIterationDelayMs
        {
            get
            {
                var delayStr = configurationRoot.GetSection(appSettings)["RequestProcessingIterationDelayMs"];
                if (int.TryParse(delayStr, out int delay))
                {
                    return delay; // explicit values win, including 0 (busy-poll opt-in)
                }
                return 1000; // absent or unparseable: default 1s poll cadence
            }
        }

        public string ServiceName
        {
            get
            {
                var serviceName = configurationRoot.GetSection(appSettings)["ServiceName"];
                if (string.IsNullOrEmpty(serviceName))
                {
                    throw new InvalidOperationException("Service name is not specified in configuration file 'appsettings.json'.");
                }

                return serviceName;
            }
        }

        public string DOrcConnectionString
        {
            get
            {
                var connectionString = configurationRoot.GetConnectionString("DOrcConnectionString");
                if (string.IsNullOrEmpty(connectionString))
                {
                    throw new InvalidOperationException("DB connection string is not specified in configuration file 'appsettings.json'.");
                }

                return connectionString;
            }
        }

        public string RefDataApiUrl
        {
            get
            {
                var url = configurationRoot.GetSection("AppSettings")["RefDataApiUrl"];
                if (string.IsNullOrEmpty(url))
                {
                    throw new InvalidOperationException("RefData API URL is not specified in configuration file 'appsettings.json'.");
                }
                return url;
            }
        }

        public string DorcApiClientId
        {
            get
            {
                var id = configurationRoot.GetSection(appSettings)["DorcApi:ClientId"];
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new InvalidOperationException("OAuth ClientId is not configured (AppSettings:DorcApi:ClientId).");
                }
                return id;
            }
        }

        public string DorcApiClientSecret
        {
            get
            {
                var secret = configurationRoot.GetSection(appSettings)["DorcApi:ClientSecret"];
                if (string.IsNullOrWhiteSpace(secret))
                {
                    throw new InvalidOperationException("OAuth ClientSecret is not configured (AppSettings:DorcApi:ClientSecret).");
                }
                return secret;
            }
        }

        public string DorcApiScope
        {
            get
            {
                var scope = configurationRoot.GetSection(appSettings)["DorcApi:Scope"];
                if (string.IsNullOrWhiteSpace(scope))
                {
                    throw new InvalidOperationException("OAuth Scope is not configured (AppSettings:DorcApi:Scope).");
                }
                return scope;
            }
        }

        public bool DisableSignalR
        {
            get
            {
                return bool.Parse(configurationRoot.GetSection(appSettings)["DisableSignalR"] ?? "false");
            }
        }

        public bool EnableConnectivityCheck
        {
            get
            {
                var value = configurationRoot.GetSection(appSettings)["EnableConnectivityCheck"];
                return !string.IsNullOrWhiteSpace(value) &&
                       bool.TryParse(value, out bool result) &&
                       result;
            }
        }

        public const int MaxConnectivityCheckIntervalMinutes = 10080;

        public int ConnectivityCheckIntervalMinutes
        {
            get
            {
                var raw = configurationRoot.GetSection(appSettings)["ConnectivityCheckIntervalMinutes"];
                if (int.TryParse(raw, out var parsed) && parsed > 0)
                {
                    return Math.Min(parsed, MaxConnectivityCheckIntervalMinutes);
                }
                return 60;
            }
        }
        public string Environment
        {
            get
            {
                return configurationRoot.GetSection(appSettings)["Environment"] ?? "unknown";
            }
        }

        public int MaxConcurrentDeployments
        {
            get
            {
                var maxStr = configurationRoot.GetSection(appSettings)["MaxConcurrentDeployments"];
                if (int.TryParse(maxStr, out int max) && max > 0)
                {
                    return max;
                }
                return 0;
            }
        }

    }

    internal class OAuthClientConfiguration : IOAuthClientConfiguration
    {
        public string BaseUrl { get; set; }

        public string ClientId { get; set; }

        public string ClientSecret { get; set; }

        public string Scope { get; set; }

        public static IOAuthClientConfiguration FromMonitorConfiguration(IMonitorConfiguration config)
        {
            return new OAuthClientConfiguration
            {
                BaseUrl = config.RefDataApiUrl,
                ClientId = config.DorcApiClientId,
                ClientSecret = config.DorcApiClientSecret,
                Scope = config.DorcApiScope
            };
        }
    }
}
