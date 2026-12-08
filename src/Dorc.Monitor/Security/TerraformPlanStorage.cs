using Dorc.Monitor.Pipes;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Dorc.Monitor.Security
{
    /// <summary>
    /// The directory the Monitor stages Terraform plans in, and the Runner writes them into.
    ///
    /// A plan is not an inert artefact. The binary plan file embeds the variable values the
    /// configuration was rendered with - which are resolved deployment properties, secrets
    /// among them - and the human-readable rendering beside it spells out the same values in
    /// clear. Both were created under %ProgramData% with inherited permissions and kept
    /// indefinitely, so any authenticated user on the Monitor host could read every plan the
    /// host had ever staged.
    ///
    /// The shared root is restricted to the Monitor, SYSTEM and Administrators alone, while
    /// each deployment result stages into its own subdirectory that additionally admits only
    /// that deployment's Runner account - so concurrent environments never overwrite one
    /// another's directory DACL or expose plans across execution identities.
    /// </summary>
    internal static class TerraformPlanStorage
    {
        internal const string DirectoryName = "terraform-plans";

        /// <summary>
        /// Returns the per-result plan directory, restricted to the Monitor, SYSTEM,
        /// Administrators and the deployment account the Runner will be started as, beneath a
        /// root directory restricted to the Monitor, SYSTEM and Administrators alone.
        ///
        /// A failure to APPLY the restriction is fatal to the dispatch, deliberately: the
        /// alternative is staging a plan in a directory the whole host can read, which is the
        /// exposure this exists to close. A failure to RESOLVE the deployment account is not -
        /// that grant only ever widens access, so its absence can make a plan unwritable but
        /// never over-readable, and the deployment fails moments later on the logon that uses
        /// the same name.
        /// </summary>
        public static string EnsureRestricted(
            string dorcProgramDataRoot,
            int deploymentResultId,
            ScriptGroupReaderIdentity readerIdentity,
            ILogger logger)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(deploymentResultId);

            var planStorageRoot = Path.Join(dorcProgramDataRoot, DirectoryName);
            var dispatchDirectoryName =
                $"{deploymentResultId.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)}";
            var resultDir = Path.Join(planStorageRoot, dispatchDirectoryName);

            if (!OperatingSystem.IsWindows())
            {
                // DOrc deploys on Windows; this branch exists so the surrounding logic is
                // exercisable off it. No restriction is applied here, so it must never be the
                // production path.
                Directory.CreateDirectory(resultDir);
                return resultDir;
            }

            Restrict(planStorageRoot, resultDir, readerIdentity, logger);
            return resultDir;
        }

        public static void ReconcileSharedRootTraverseAccess(string dorcProgramDataRoot, ILogger logger)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(dorcProgramDataRoot))
            {
                return;
            }

            var planStorageRoot = Path.Join(dorcProgramDataRoot, DirectoryName);
            try
            {
                RestrictedDirectory.ReconcileSharedRootTraverseAccess(planStorageRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(
                    ex,
                    "Could not reconcile traverse ACL entries on Terraform plan storage root '{PlanStorageRoot}'.",
                    planStorageRoot);
            }
        }

        public static void CleanupResultDirectory(
            string? resultDir,
            string dorcProgramDataRoot,
            ILogger logger)
        {
            if (string.IsNullOrWhiteSpace(resultDir) || string.IsNullOrWhiteSpace(dorcProgramDataRoot))
            {
                return;
            }

            try
            {
                string expectedRoot = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(Path.Join(dorcProgramDataRoot, DirectoryName)));
                string candidatePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resultDir));
                string? candidateParent = Path.GetDirectoryName(candidatePath);

                if (string.IsNullOrEmpty(candidateParent)
                    || !string.Equals(
                        Path.TrimEndingDirectorySeparator(candidateParent),
                        expectedRoot,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    return;
                }

                var dirInfo = new DirectoryInfo(candidatePath);
                if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return;
                }

                if (!Directory.EnumerateFileSystemEntries(candidatePath).Any())
                {
                    Directory.Delete(candidatePath, recursive: false);
                    if (OperatingSystem.IsWindows())
                    {
                        RestrictedDirectory.ReconcileSharedRootTraverseAccess(expectedRoot);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(
                    ex,
                    "Could not remove empty Terraform plan staging directory '{PlanStorageDir}' after dispatch.",
                    resultDir);
            }
        }

        [SupportedOSPlatform("windows")]
        private static void Restrict(
            string planStorageRoot,
            string resultDir,
            ScriptGroupReaderIdentity readerIdentity,
            ILogger logger)
        {
            var deploymentAccount = ResolveDeploymentAccount(readerIdentity, logger);

            RestrictedDirectory.EnsureIsolatedChild(planStorageRoot, resultDir, deploymentAccount);
        }

        [SupportedOSPlatform("windows")]
        private static SecurityIdentifier? ResolveDeploymentAccount(
            ScriptGroupReaderIdentity readerIdentity,
            ILogger logger)
        {
            var resolution = readerIdentity.Resolve();

            if (resolution.IsResolved)
            {
                return resolution.SecurityIdentifier;
            }

            logger.LogError(
                resolution.Cause,
                "{Refusal} It has not been admitted to the Terraform plan directory, so the plan will fail to"
                + " be written unless the Runner runs as an account the directory already admits.",
                resolution.Refusal);

            return null;
        }
    }
}
