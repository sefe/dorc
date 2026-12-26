using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Monitor
{
    internal static class EphemeralInheritedHostResolver
    {
        public static string? ResolveMergedHostList(
            EnvironmentApiModel? environment,
            IServersPersistentSource? serversPersistentSource,
            IDatabasesPersistentSource? databasesPersistentSource,
            params string?[] existingHostLists)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var hostList in existingHostLists)
            {
                AddHostTokens(hosts, hostList);
            }

            if (environment?.ParentId is int parentId && parentId > 0)
            {
                CollectBaseEnvironmentHosts(parentId, serversPersistentSource, databasesPersistentSource, hosts);
            }

            return hosts.Count == 0
                ? null
                : string.Join(",", hosts.OrderBy(h => h, StringComparer.OrdinalIgnoreCase));
        }

        private static void CollectBaseEnvironmentHosts(
            int parentEnvironmentId,
            IServersPersistentSource? serversPersistentSource,
            IDatabasesPersistentSource? databasesPersistentSource,
            HashSet<string> hosts)
        {
            var servers = serversPersistentSource?.GetServersForEnvId(parentEnvironmentId);
            if (servers is not null)
            {
                foreach (var server in servers)
                {
                    AddHostTokens(hosts, server?.Name);
                }
            }

            var databases = databasesPersistentSource?.GetDatabasesForEnvId(parentEnvironmentId);
            if (databases is not null)
            {
                foreach (var database in databases)
                {
                    AddHostTokens(hosts, database?.ServerName);
                }
            }
        }

        private static void AddHostTokens(HashSet<string> hosts, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            foreach (var token in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = token.Trim();
                if (trimmed.Length > 0)
                {
                    hosts.Add(trimmed);
                }
            }
        }
    }
}
