using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Claims;
using System.Security.Principal;
using System.ServiceProcess;
using Environment = System.Environment;

using Dorc.Core.Security;

namespace Dorc.Core
{
    [SupportedOSPlatform("windows")]
    public class DaemonStatusProbe : IDaemonStatusProbe
    {
        private readonly ILogger _logger;
        private readonly IConfigValuesPersistentSource _configValuesPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IServersPersistentSource _serversPersistentSource;
        private readonly IDaemonsPersistentSource _daemonsPersistentSource;
        private readonly IDaemonObservationPersistentSource _daemonObservationPersistentSource;
        private readonly string _domainName;


        private readonly IDaemonAuditPersistentSource _daemonAuditPersistentSource;
        private readonly IServersAuditPersistentSource _serversAuditPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IDeploymentCredentialSource _credentialSource;

        public DaemonStatusProbe(IConfigValuesPersistentSource configValuesPersistentSource,
            ILogger<DaemonStatusProbe> logger,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IServersPersistentSource serversPersistentSource,
            IDaemonsPersistentSource daemonsPersistentSource,
            IDaemonObservationPersistentSource daemonObservationPersistentSource,
            IConfigurationSettings configurationSettingsEngine,
            IDaemonAuditPersistentSource daemonAuditPersistentSource,
            IServersAuditPersistentSource serversAuditPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IDeploymentCredentialSource credentialSource)
        {
            _daemonsPersistentSource = daemonsPersistentSource;
            _daemonObservationPersistentSource = daemonObservationPersistentSource;
            _serversPersistentSource = serversPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _configValuesPersistentSource = configValuesPersistentSource;
            _logger = logger;
            _daemonAuditPersistentSource = daemonAuditPersistentSource;
            _serversAuditPersistentSource = serversAuditPersistentSource;
            _claimsPrincipalReader = claimsPrincipalReader;
            _credentialSource = credentialSource;

            _domainName = configurationSettingsEngine.GetConfigurationDomainNameIntra();
        }

        public List<DaemonStatus> GetDaemonStatuses(int envId)
        {
            var environment = _environmentsPersistentSource.GetEnvironment(envId, null);
            return GetDaemonStatusesForEnvironment(environment);
        }

        public List<DaemonStatus> GetDaemonStatuses(string envName, ClaimsPrincipal principal)
        {
            var environment = _environmentsPersistentSource.GetEnvironment(envName, principal);
            return GetDaemonStatusesForEnvironment(environment);
        }

        private List<DaemonStatus> GetDaemonStatusesForEnvironment(EnvironmentApiModel? environment)
        {
            if (environment == null)
            {
                return [];
            }

            using var credential = GetCredential(environment);

            var domainName = _domainName;

            var servers = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId).ToList();
            var daemons = BuildDaemonList(environment, servers);

            if (credential != null)
            {
                using var safeAccessTokenHandle = WindowsLogon.LogOn(
                    credential, domainName, LogonType.Interactive, LogonProvider.Default);

                using (safeAccessTokenHandle)
                {
                    List<DaemonStatus> probeResults = [];
                    WindowsIdentity.RunImpersonated(
                        safeAccessTokenHandle,
                        () =>
                        {
                            probeResults = ProbeDaemonStatuses(daemons);
                        }
                    );

                    return probeResults;
                }
            }

            string errorMessage = $"No deployment credential is available for daemon status check on environment '{environment.EnvironmentName}'. Credentials are read from {_credentialSource.Description}.";
            _logger.LogError(
                "No deployment credential is available for daemon status check on environment '{EnvironmentName}'. Credentials are read from {Source}.",
                LogText.SingleLine(environment.EnvironmentName), _credentialSource.Description);
            foreach (var daemon in daemons)
            {
                daemon.Status = null;
                daemon.ErrorMessage = errorMessage;
            }

            return daemons;
        }

        public List<DaemonStatus> DiscoverAllDaemonsForEnvironment(string envName, ClaimsPrincipal principal)
        {
            var environment = _environmentsPersistentSource.GetEnvironment(envName, principal);
            if (environment == null)
            {
                return [];
            }

            using var credential = GetCredential(environment);
            if (credential == null)
            {
                _logger.LogError(
                    "No deployment credential is available for daemon discovery on environment '{EnvironmentName}'. Credentials are read from {Source}.",
                    LogText.SingleLine(environment.EnvironmentName), _credentialSource.Description);
                return [];
            }

            return DiscoverAllDaemonsForEnvironmentInternal(environment, credential);
        }

        private List<DaemonStatus> DiscoverAllDaemonsForEnvironmentInternal(
            EnvironmentApiModel environment,
            DeploymentCredential credential)
        {
            var domainName = _domainName;

            var servers = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId).ToList();
            var daemons = BuildDaemonListForDiscovery(environment, servers);

            using var safeAccessTokenHandle = WindowsLogon.LogOn(
                credential, domainName, LogonType.Interactive, LogonProvider.Default);

            List<DaemonStatus> probeResults = [];
            WindowsIdentity.RunImpersonated(
                safeAccessTokenHandle,
                () =>
                {
                    probeResults = ProbeDaemonStatuses(daemons);
                }
            );

            return probeResults;
        }

        /// <summary>
        /// Resolves the credential this probe logs on with, through the same source the
        /// dispatchers use. This site had its own copy of the four key names and the same
        /// production boolean; it is also the site that could be reached without authorization
        /// while the dispatchers could not, which is what four copies of a security decision
        /// buys.
        /// </summary>
        private DeploymentCredential? GetCredential(EnvironmentApiModel? environment)
        {
            if (environment == null)
            {
                return null;
            }

            return _credentialSource.Resolve(
                environment.EnvironmentIsProd
                    ? DeploymentTier.Production
                    : DeploymentTier.NonProduction,
                environment.ExecutionIdentityReference);
        }

        private List<DaemonStatus> BuildDaemonList(EnvironmentApiModel? environment,
            List<ServerApiModel> servers)
        {
            var iResults = new List<DaemonStatus>();

            try
            {
                foreach (var serverApiModel in servers)
                {
                    try
                    {
                        var daemons = _daemonsPersistentSource.GetDaemonsForServer(serverApiModel.ServerId);

                        foreach (var daemonApiModel in daemons)
                        {
                            try
                            {
                                iResults.Add(new DaemonStatus
                                {
                                    ServerName = serverApiModel.Name,
                                    DaemonName = daemonApiModel.Name,
                                    EnvName = environment.EnvironmentName,
                                    ServerId = serverApiModel.ServerId,
                                    DaemonId = daemonApiModel.Id
                                });
                            }
                            catch (Exception ex)
                            {
                                _logger.LogInformation("Error retrieving daemon info for " +
                                             daemonApiModel.Name + Environment.NewLine +
                                             "        " + ex.Message + Environment.NewLine +
                                             "        " + ex.InnerException);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogInformation("Error, couldn't ping: " + serverApiModel.Name +
                                     Environment.NewLine + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Error building list of servers/daemons" + Environment.NewLine + ex.Message);
            }

            return iResults;
        }

        private List<DaemonStatus> BuildDaemonListForDiscovery(EnvironmentApiModel? environment,
            List<ServerApiModel> servers)
        {
            var iResults = new List<DaemonStatus>();

            try
            {
                var daemons = _daemonsPersistentSource.GetDaemons();

                foreach (var serverApiModel in servers)
                {
                    try
                    {
                        foreach (var daemonApiModel in daemons)
                        {
                            try
                            {
                                iResults.Add(new DaemonStatus
                                {
                                    ServerName = serverApiModel.Name,
                                    DaemonName = daemonApiModel.Name,
                                    EnvName = environment.EnvironmentName,
                                    ServerId = serverApiModel.ServerId,
                                    DaemonId = daemonApiModel.Id
                                });
                            }
                            catch (Exception ex)
                            {
                                _logger.LogInformation("Error retrieving daemon info for {DaemonName}{NewLine}        {Message}{NewLine}        {InnerException}",
                                             LogText.SingleLine(daemonApiModel.Name),
                                             Environment.NewLine,
                                             ex.Message,
                                             ex.InnerException);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogInformation("Error, couldn't ping: {ServerName}{NewLine}{Message}",
                                     LogText.SingleLine(serverApiModel.Name),
                                     Environment.NewLine,
                                     LogText.SingleLine(ex.Message));
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Error building list of servers/daemons for discovery" + Environment.NewLine + ex.Message);
            }

            return iResults;
        }

        private List<DaemonStatus> ProbeDaemonStatuses(List<DaemonStatus> daemons)
        {
            var resultsDict = new ConcurrentDictionary<int, DaemonStatus>();

            try
            {
                Parallel.ForEach(daemons, (daemon, _, index) =>
                {
                    try
                    {
                        var ping = new Ping();
                        var oPingReply = ping.Send(daemon.ServerName ?? string.Empty, 5000);
                        if (oPingReply == null || oPingReply.Status != IPStatus.Success)
                            return;

                        try
                        {
                            _logger.LogDebug("Server is alive: " + daemon.ServerName);

                            using (var serviceController = new ServiceController(daemon.DaemonName, daemon.ServerName))
                            {
                                var resultItem = new DaemonStatus
                                {
                                    EnvName = daemon.EnvName,
                                    ServerName = daemon.ServerName,
                                    DaemonName = daemon.DaemonName,
                                    ServerId = daemon.ServerId,
                                    DaemonId = daemon.DaemonId,
                                    Status = serviceController.Status.ToString()
                                };
                                resultsDict.TryAdd((int)index, resultItem);
                                RecordObservation(resultItem);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug("Error retrieving daemon info for " +
                                         daemon.DaemonName + Environment.NewLine +
                                         "        " + ex.Message + Environment.NewLine +
                                         "        " + ex.InnerException);
                            return;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug("Error, couldn't ping: " + daemon.ServerName +
                                     Environment.NewLine + ex.Message);
                        return;
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Error probing daemon statuses" + Environment.NewLine + ex.Message);
            }

            return resultsDict.OrderBy(kvp => kvp.Key)
                      .Select(kvp => kvp.Value)
                      .ToList();
        }

        /// <summary>
        /// Record a daemon-probe observation. Best-effort — failures are logged and swallowed so
        /// that observation-write errors do not alter the probe's returned status (HLPS C-03).
        /// </summary>
        private void RecordObservation(DaemonStatus status)
        {
            if (!status.ServerId.HasValue || !status.DaemonId.HasValue)
                return;

            try
            {
                _daemonObservationPersistentSource.InsertObservation(
                    status.ServerId.Value,
                    status.DaemonId.Value,
                    DateTime.Now,
                    status.Status,
                    status.ErrorMessage);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to record daemon observation for {Server}/{Daemon}",
                    status.ServerName, status.DaemonName);
            }
        }

        /// <summary>
        ///     Act on a daemon. Actions may be: start, stop, restart. Returns the new daemon status.
        /// </summary>
        public DaemonStatus? ChangeDaemonState(DaemonStatus daemonStatus, ClaimsPrincipal principal)
        {
            if (daemonStatus == null || string.IsNullOrWhiteSpace(daemonStatus.EnvName))
            {
                throw new ArgumentException("Environment name is required.", nameof(daemonStatus));
            }

            var environment =
                _environmentsPersistentSource.GetEnvironment(daemonStatus.EnvName, principal);
            if (environment == null)
            {
                _logger.LogError("Environment '{EnvironmentName}' was not found for daemon action.",
                    LogText.SingleLine(daemonStatus.EnvName));
                return null;
            }

            if (!TryResolveMappedTarget(environment, daemonStatus, out var matchedServer, out var matchedDaemon))
            {
                var serverName = LogText.SingleLine(daemonStatus.ServerName);
                var daemonName = LogText.SingleLine(daemonStatus.DaemonName);
                var environmentName = LogText.SingleLine(environment.EnvironmentName);
                _logger.LogError(
                    "Refusing daemon action for unmapped target server '{ServerName}' / daemon '{DaemonName}' on environment '{EnvironmentName}'.",
                    serverName,
                    daemonName,
                    environmentName);
                throw new UnmappedDaemonTargetException(
                    $"Service '{daemonName}' on server '{serverName}' must be mapped to environment '{environmentName}' before it can be controlled.");
            }

            using var credential = GetCredential(environment);

            if (credential == null)
            {
                if (!string.IsNullOrWhiteSpace(environment.ExecutionIdentityReference))
                {
                    var safeEnv = LogText.SingleLine(environment.EnvironmentName);
                    var safeIdentity = LogText.SingleLine(environment.ExecutionIdentityReference);
                    var safeSource = LogText.SingleLine(_credentialSource.Description);
                    var refusal = $"Daemon action refused: execution identity '{safeIdentity}' for environment '{safeEnv}' could not be resolved from {safeSource}. Bound environments do not fall back to the shared tier account.";
                    _logger.LogError("{Refusal}", refusal);
                    throw new InvalidOperationException(refusal);
                }

                _logger.LogError("No deployment credential is available for daemon action.");
                return null;
            }

            var domainName = _domainName;

            using var safeAccessTokenHandle = WindowsLogon.LogOn(
                credential, domainName, LogonType.Interactive, LogonProvider.Default);

            return WindowsIdentity.RunImpersonated(
                safeAccessTokenHandle,
                () =>
                {
                    using var sc = new ServiceController(matchedDaemon.Name, matchedServer.Name);
                    switch (daemonStatus.Status)
                    {
                        case "Starting":
                            {
                                sc.Start();
                                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                                return GetDaemonStatus(environment.EnvironmentName, matchedServer.Name, matchedDaemon.Name);
                            }
                        case "Stopping":
                            {
                                sc.Stop();
                                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                                return GetDaemonStatus(environment.EnvironmentName, matchedServer.Name, matchedDaemon.Name);
                            }
                        case "Restarting":
                            {
                                if (sc.CanStop)
                                {
                                    sc.Stop();
                                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                                    sc.Start();
                                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                                    return GetDaemonStatus(environment.EnvironmentName, matchedServer.Name, matchedDaemon.Name);
                                }

                                return new DaemonStatus();
                            }
                        default:
                            {
                                return new DaemonStatus();
                            }
                    }
                }
            );
        }

        private bool TryResolveMappedTarget(
            EnvironmentApiModel environment,
            DaemonStatus daemonStatus,
            out ServerApiModel matchedServer,
            out DaemonApiModel matchedDaemon)
        {
            matchedServer = null!;
            matchedDaemon = null!;

            var servers = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId);
            var server = servers.FirstOrDefault(s =>
                (!daemonStatus.ServerId.HasValue || s.ServerId == daemonStatus.ServerId.Value) &&
                (string.IsNullOrWhiteSpace(daemonStatus.ServerName)
                    ? daemonStatus.ServerId.HasValue
                    : string.Equals(s.Name, daemonStatus.ServerName, StringComparison.OrdinalIgnoreCase)));

            if (server == null || string.IsNullOrWhiteSpace(server.Name))
            {
                return false;
            }

            var daemons = _daemonsPersistentSource.GetDaemonsForServer(server.ServerId);
            var daemon = daemons.FirstOrDefault(d =>
                (!daemonStatus.DaemonId.HasValue || d.Id == daemonStatus.DaemonId.Value) &&
                (string.IsNullOrWhiteSpace(daemonStatus.DaemonName)
                    ? daemonStatus.DaemonId.HasValue
                    : string.Equals(d.Name, daemonStatus.DaemonName, StringComparison.OrdinalIgnoreCase)));

            if (daemon == null || string.IsNullOrWhiteSpace(daemon.Name))
            {
                return false;
            }

            matchedServer = server;
            matchedDaemon = daemon;
            return true;
        }

        private DaemonStatus? GetDaemonStatus(string envName, string server, string daemonName)
        {
            try
            {
                using var sc = new ServiceController(daemonName, server);
                string status;
                switch (sc.Status)
                {
                    case ServiceControllerStatus.Running:
                        status = "Running";
                        break;
                    case ServiceControllerStatus.Stopped:
                        status = "Stopped";
                        break;
                    case ServiceControllerStatus.Paused:
                        status = "Paused";
                        break;
                    case ServiceControllerStatus.StopPending:
                        status = "Stopping";
                        break;
                    case ServiceControllerStatus.StartPending:
                        status = "Starting";
                        break;
                    default:
                        status = "Status Changing";
                        break;
                }

                return new DaemonStatus
                {
                    EnvName = envName,
                    ServerName = server,
                    DaemonName = daemonName,
                    Status = status
                };
            }
            catch (Exception ex)
            {
                return new DaemonStatus
                {
                    EnvName = envName,
                    ServerName = server,
                    DaemonName = daemonName,
                    Status = null,
                    ErrorMessage = "Daemon query failed: " + ex.Message
                };
            }
        }

        public DiscoverDaemonsResult DiscoverAndMapDaemons(string envName, ClaimsPrincipal principal)
        {
            var result = new DiscoverDaemonsResult { Success = true };

            try
            {
                var environment = _environmentsPersistentSource.GetEnvironment(envName, principal);
                if (environment == null)
                {
                    result.Success = false;
                    result.Errors.Add($"Environment '{envName}' not found");
                    return result;
                }

                using var credential = GetCredential(environment);
                if (credential == null)
                {
                    string message = $"No deployment credential is available for daemon discovery on environment '{environment.EnvironmentName}'. Credentials are read from {_credentialSource.Description}.";
                    _logger.LogError(
                        "No deployment credential is available for daemon discovery on environment '{EnvironmentName}'. Credentials are read from {Source}.",
                        environment.EnvironmentName, _credentialSource.Description);
                    result.Success = false;
                    result.Errors.Add(message);
                    return result;
                }

                // Get all servers in the environment
                var servers = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId).ToList();
                result.ServersProcessed = servers.Count;

                // Discover ALL daemons on all servers (ignoring existing mappings)
                var daemonStatuses = DiscoverAllDaemonsForEnvironmentInternal(environment, credential);
                // Filter to only successfully discovered daemons
                var discoveredDaemons = daemonStatuses
                    .Where(ds => ds.ServerId.HasValue &&
                                 ds.DaemonId.HasValue &&
                                 !string.IsNullOrEmpty(ds.Status))
                    .ToList();

                result.DaemonsDiscovered = discoveredDaemons.Count;

                var username = _claimsPrincipalReader.GetUserFullDomainName(principal);

                // Group by unique server-daemon combinations
                var uniqueMappings = discoveredDaemons
                    .GroupBy(ds => new { ds.ServerId, ds.DaemonId })
                    .Select(g => g.First())
                    .ToList();

                // Cache per-server existing mappings to avoid N+1 queries.
                var serverDaemonIdsCache = new Dictionary<int, HashSet<int>>();

                foreach (var daemon in uniqueMappings)
                {
                    try
                    {
                        if (!daemon.ServerId.HasValue || !daemon.DaemonId.HasValue)
                            continue;

                        var serverId = daemon.ServerId.Value;
                        var daemonId = daemon.DaemonId.Value;

                        if (!serverDaemonIdsCache.TryGetValue(serverId, out var mappedDaemonIds))
                        {
                            mappedDaemonIds = _daemonsPersistentSource.GetDaemonsForServer(serverId)
                                .Select(d => d.Id)
                                .ToHashSet();
                            serverDaemonIdsCache[serverId] = mappedDaemonIds;
                        }

                        if (mappedDaemonIds.Contains(daemonId))
                            continue; // Mapping already exists, skip

                        // Create the mapping
                        if (_daemonsPersistentSource.AttachDaemonToServer(serverId, daemonId))
                        {
                            result.MappingsCreated++;

                            // Audit the auto-mapping
                            var payload = System.Text.Json.JsonSerializer.Serialize(new
                            {
                                ServerId = serverId,
                                DaemonId = daemonId,
                                ServerName = daemon.ServerName,
                                DaemonName = daemon.DaemonName,
                                Status = daemon.Status,
                                Source = "Auto-Discovery",
                                Environment = envName
                            });

                            _daemonAuditPersistentSource.InsertDaemonAudit(
                                username,
                                Dorc.PersistentData.Model.ActionType.Attach,
                                daemonId,
                                fromValue: null,
                                toValue: payload);

                            _serversAuditPersistentSource.InsertServerAudit(
                                username,
                                Dorc.PersistentData.Model.ActionType.Attach,
                                serverId,
                                fromValue: null,
                                toValue: payload);
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Error mapping daemon '{daemon.DaemonName}' to server '{daemon.ServerName}': {ex.Message}");
                        _logger.LogError(ex, "Error mapping daemon {DaemonName} to server {ServerName}",
                            daemon.DaemonName, daemon.ServerName);
                    }
                }

                // Convert all discovered daemons to API models for UI display
                result.DiscoveredDaemons = discoveredDaemons
                    .Select(ds => new DaemonStatusApiModel
                    {
                        ServerName = ds.ServerName,
                        DaemonName = ds.DaemonName,
                        Status = ds.Status,
                        EnvName = ds.EnvName,
                        ErrorMessage = ds.ErrorMessage
                    })
                    .ToList();
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Errors.Add($"Fatal error during daemon discovery: {ex.Message}");
                _logger.LogError(ex, "Fatal error during daemon discovery for environment {EnvName}", LogText.SingleLine(envName));
            }

            return result;
        }
    }
}
