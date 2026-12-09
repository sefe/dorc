using System.Runtime.Versioning;
using System.Security.Principal;

namespace Dorc.Core
{
    /// <summary>System-wide root for DOrc local data — %ProgramData%\dorc.</summary>
    public static class DorcProgramData
    {
        public const string TrustedMonitorSidsEnvVar = "DORC_TRUSTED_MONITOR_SIDS";

        public static string Root => Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "dorc");

        /// <summary>
        /// Returns any explicitly configured co-hosted Monitor service SIDs from
        /// <see cref="TrustedMonitorSidsEnvVar"/> (comma- or semicolon-separated).
        /// Shared by directory provisioning and artifact ancestor validation so
        /// co-hosted Monitors agree on the same trusted principal set.
        /// </summary>
        [SupportedOSPlatform("windows")]
        public static IReadOnlyList<SecurityIdentifier> GetTrustedMonitorSids()
        {
            var raw = Environment.GetEnvironmentVariable(TrustedMonitorSidsEnvVar);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            var result = new List<SecurityIdentifier>();
            foreach (var token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var sid = new SecurityIdentifier(token);
                    if (!result.Contains(sid))
                    {
                        result.Add(sid);
                    }
                }
                catch (ArgumentException)
                {
                    // Ignore malformed SID entries rather than widening trust.
                }
            }

            return result;
        }
    }
}
