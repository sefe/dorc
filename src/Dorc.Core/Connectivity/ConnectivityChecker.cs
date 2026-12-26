using Microsoft.Data.SqlClient;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Dorc.Core.Connectivity
{
    /// <remarks>
    /// Registered as a singleton (see <c>Dorc.Monitor.Program</c>); implementations and any
    /// future field added to this class MUST remain stateless and thread-safe. Avoid mutable
    /// caches, retry-policy state, or non-thread-safe SDK clients held as fields.
    /// </remarks>
    public class ConnectivityChecker : IConnectivityChecker
    {
        private const int PingTimeoutMs = 5000;
        private const int TcpProbeTimeoutMs = 5000;
        private const int SmbPort = 445;
        private const int DatabaseConnectionTimeoutSeconds = 5;

        public async Task<bool> CheckServerConnectivityAsync(string serverName, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(serverName))
            {
                return false;
            }

            if (await TryProbeOrFalse(ct => TryPingAsync(serverName, PingTimeoutMs, ct), cancellationToken))
            {
                return true;
            }

            return await TryProbeOrFalse(ct => TryTcpConnectAsync(serverName, SmbPort, TcpProbeTimeoutMs, ct), cancellationToken);
        }

        public async Task<bool> CheckDatabaseConnectivityAsync(string serverName, string databaseName, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(serverName) || string.IsNullOrWhiteSpace(databaseName))
            {
                return false;
            }

            return await TryProbeOrFalse(ct => TryOpenSqlConnectionAsync(serverName, databaseName, DatabaseConnectionTimeoutSeconds, ct), cancellationToken);
        }

        protected virtual async Task<bool> TryPingAsync(string serverName, int timeoutMs, CancellationToken cancellationToken)
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(serverName, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: cancellationToken);
            return reply.Status == IPStatus.Success;
        }

        protected virtual async Task<bool> TryTcpConnectAsync(string serverName, int port, int timeoutMs, CancellationToken cancellationToken)
        {
            // Linked CTS: timeout cancels the ConnectAsync task itself instead of leaving it
            // orphaned (as WaitAsync(timeout, ct) would, which faults later against the
            // already-disposed TcpClient and produces an unobserved-task exception).
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(serverName, port, timeoutCts.Token);
                return client.Connected;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout fired and the outer token was not (yet) cancelled. If the outer
                // token races and cancels before this filter is evaluated the OCE will
                // propagate instead — that is intentional: a shutdown in flight should win
                // over the per-host "return false" path.
                return false;
            }
        }

        protected virtual async Task<bool> TryOpenSqlConnectionAsync(string serverName, string databaseName, int timeoutSeconds, CancellationToken cancellationToken)
        {
            // Encrypt=false preserves the reachability-probe semantics from the previous
            // System.Data.SqlClient implementation; Microsoft.Data.SqlClient flipped the
            // default to true, which would fail probes against servers without TLS certs.
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = serverName,
                InitialCatalog = databaseName,
                ConnectTimeout = timeoutSeconds,
                IntegratedSecurity = true,
                Encrypt = false,
                Pooling = false
            };
            using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            return true;
        }

        private static async Task<bool> TryProbeOrFalse(Func<CancellationToken, Task<bool>> probe, CancellationToken cancellationToken)
        {
            try
            {
                return await probe(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PingException)
            {
                return false;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (SqlException)
            {
                return false;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }
}
