using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using System.Security.Claims;

namespace Dorc.Core
{
    public class UnsupportedPlatformDaemonStatusProbe : IDaemonStatusProbe
    {
        private const string DORCProdDeployUsername = "DORC_ProdDeployUsername";
        private const string DORCProdDeployPassword = "DORC_ProdDeployPassword";
        private const string DORCNonProdDeployUsername = "DORC_NonProdDeployUsername";
        private const string DORCNonProdDeployPassword = "DORC_NonProdDeployPassword";

        private const string WindowsOnlyMessage =
            "Windows Service Control Manager daemon operations are not supported on this platform.";

        private readonly ILogger<UnsupportedPlatformDaemonStatusProbe> _logger;
        private readonly IConfigValuesPersistentSource _configValuesPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IServersPersistentSource _serversPersistentSource;
        private readonly IDaemonsPersistentSource _daemonsPersistentSource;

        public UnsupportedPlatformDaemonStatusProbe(
            IConfigValuesPersistentSource configValuesPersistentSource,
            ILogger<UnsupportedPlatformDaemonStatusProbe> logger,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IServersPersistentSource serversPersistentSource,
            IDaemonsPersistentSource daemonsPersistentSource)
        {
            _configValuesPersistentSource = configValuesPersistentSource;
            _logger = logger;
            _environmentsPersistentSource = environmentsPersistentSource;
            _serversPersistentSource = serversPersistentSource;
            _daemonsPersistentSource = daemonsPersistentSource;
        }

        public List<DaemonStatus> GetDaemonStatuses(int envId, ClaimsPrincipal principal)
        {
            var environment = _environmentsPersistentSource.GetEnvironment(envId, principal);
            return GetDaemonStatusesForEnvironment(environment);
        }

        public List<DaemonStatus> GetDaemonStatuses(string envName, ClaimsPrincipal principal)
        {
            var environment = _environmentsPersistentSource.GetEnvironment(envName, principal);
            return GetDaemonStatusesForEnvironment(environment);
        }

        public DaemonStatus? ChangeDaemonState(DaemonStatus daemonStatus, ClaimsPrincipal principal)
        {
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        }

        public DiscoverDaemonsResult DiscoverAndMapDaemons(string envName, ClaimsPrincipal principal)
        {
            throw new PlatformNotSupportedException(WindowsOnlyMessage);
        }

        private List<DaemonStatus> GetDaemonStatusesForEnvironment(EnvironmentApiModel? environment)
        {
            if (environment == null)
            {
                return [];
            }

            if (HasWindowsProbeCredentials(environment))
            {
                throw new PlatformNotSupportedException(WindowsOnlyMessage);
            }

            var servers = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId).ToList();
            return BuildDaemonList(environment, servers);
        }

        private bool HasWindowsProbeCredentials(EnvironmentApiModel environment)
        {
            var isProd = environment.EnvironmentIsProd;
            var user = _configValuesPersistentSource.GetConfigValue(
                isProd ? DORCProdDeployUsername : DORCNonProdDeployUsername);
            var pwd = _configValuesPersistentSource.GetConfigValue(
                isProd ? DORCProdDeployPassword : DORCNonProdDeployPassword);

            return !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(pwd);
        }

        private List<DaemonStatus> BuildDaemonList(EnvironmentApiModel environment, List<ServerApiModel> servers)
        {
            var results = new List<DaemonStatus>();
            IReadOnlyList<DaemonApiModel>? globalDaemons = null;

            foreach (var serverApiModel in servers)
            {
                try
                {
                    var daemons = _daemonsPersistentSource.GetDaemonsForServer(serverApiModel.ServerId);
                    if (!daemons.Any())
                    {
                        globalDaemons ??= _daemonsPersistentSource.GetDaemons().ToList();
                        daemons = globalDaemons;
                    }

                    foreach (var daemonApiModel in daemons)
                    {
                        results.Add(new DaemonStatus
                        {
                            ServerName = serverApiModel.Name,
                            DaemonName = daemonApiModel.Name,
                            EnvName = environment.EnvironmentName,
                            ServerId = serverApiModel.ServerId,
                            DaemonId = daemonApiModel.Id,
                            Status = "Unsupported",
                            ErrorMessage = WindowsOnlyMessage
                        });
                    }
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogInformation(ex, "Error building daemon list for server {ServerName}", serverApiModel.Name);
                }
                catch (System.Data.Common.DbException ex)
                {
                    _logger.LogInformation(ex, "Error building daemon list for server {ServerName}", serverApiModel.Name);
                }
                catch (TimeoutException ex)
                {
                    _logger.LogInformation(ex, "Error building daemon list for server {ServerName}", serverApiModel.Name);
                }
            }

            return results;
        }
    }
}
