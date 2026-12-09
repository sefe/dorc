using System.Runtime.Versioning;
using System.Security.Principal;

namespace Dorc.Core
{
    /// <summary>System-wide root for DOrc local data — %ProgramData%\dorc.</summary>
    public static class DorcProgramData
    {
        public const string TrustedMonitorSidsEnvVar = "DORC_TRUSTED_MONITOR_SIDS";

        private static string? _configuredTrustedMonitorSids;

        public static string Root => Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "dorc");

        /// <summary>
        /// Provisions additional co-hosted Monitor service SIDs from application configuration
        /// (e.g. <c>AppSettings:TrustedMonitorSids</c>) prior to startup root validation.
        /// Combined with <see cref="TrustedMonitorSidsEnvVar"/> and filtered to exclude broad
        /// group SIDs.
        /// </summary>
        public static void ConfigureTrustedMonitorSids(string? rawSids)
        {
            Volatile.Write(ref _configuredTrustedMonitorSids, rawSids);
        }

        /// <summary>
        /// Returns any explicitly configured co-hosted Monitor service SIDs from
        /// <see cref="TrustedMonitorSidsEnvVar"/> and <see cref="ConfigureTrustedMonitorSids"/>
        /// (comma- or semicolon-separated). Broad group SIDs and malformed entries are ignored.
        /// Shared by directory provisioning and artifact ancestor validation so
        /// co-hosted Monitors agree on the same trusted principal set.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static IReadOnlyList<SecurityIdentifier> GetTrustedMonitorSids()
        {
            var result = new List<SecurityIdentifier>();
            AddValidatedSids(result, Environment.GetEnvironmentVariable(TrustedMonitorSidsEnvVar));
            AddValidatedSids(result, Volatile.Read(ref _configuredTrustedMonitorSids));
            return result;
        }

        [SupportedOSPlatform("windows")]
        private static void AddValidatedSids(List<SecurityIdentifier> destination, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            foreach (var token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var sid = new SecurityIdentifier(token);
                    if (IsBroadGroupSid(sid))
                    {
                        continue;
                    }

                    if (!destination.Contains(sid))
                    {
                        destination.Add(sid);
                    }
                }
                catch (ArgumentException)
                {
                    // Ignore malformed SID entries rather than widening trust.
                }
            }
        }

        [SupportedOSPlatform("windows")]
        private static bool IsBroadGroupSid(SecurityIdentifier sid) =>
            sid.IsWellKnown(WellKnownSidType.WorldSid)
            || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
            || sid.IsWellKnown(WellKnownSidType.AnonymousSid)
            || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid)
            || string.Equals(sid.Value, "S-1-3-4", StringComparison.OrdinalIgnoreCase);
    }
}
