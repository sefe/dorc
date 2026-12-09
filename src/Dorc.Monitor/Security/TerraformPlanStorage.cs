using Dorc.Monitor.Pipes;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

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
        internal const string DirectoryName = "terraform-plans-v2";
        private const string InstanceLockFileName = ".monitor-instance.lock";

        private static readonly ConcurrentDictionary<string, byte> ActiveDispatchDirectories =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<string, FileStream> HeldRootLocks =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static readonly object RootOwnershipLock = new();

        [SupportedOSPlatform("windows")]
        private static bool EnsureExclusiveRootOwnership(string planStorageRoot, bool createIfMissing)
        {
            lock (RootOwnershipLock)
            {
                var normalizedRoot = NormalizeDirectoryPath(planStorageRoot);
                if (HeldRootLocks.ContainsKey(normalizedRoot))
                {
                    if (!Directory.Exists(normalizedRoot))
                    {
                        return false;
                    }

                    RestrictedDirectory.VerifyTrustedOwner(normalizedRoot);
                    return true;
                }

                if (!Directory.Exists(normalizedRoot))
                {
                    if (!createIfMissing)
                    {
                        return false;
                    }

                    RestrictedDirectory.EnsureSharedRootWithTraverse(normalizedRoot, additionalTraverseIdentity: null);
                }
                else
                {
                    RestrictedDirectory.VerifyTrustedOwner(normalizedRoot);
                }

                var lockPath = Path.GetFullPath(Path.Join(normalizedRoot, InstanceLockFileName));
                var expectedPrefix = normalizedRoot + Path.DirectorySeparatorChar;
                var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!lockPath.StartsWith(expectedPrefix, pathComparison))
                {
                    return false;
                }

                if (Dorc.Core.Security.PathConfinement.HasExistingReparsePoint(lockPath))
                {
                    return false;
                }

                try
                {
                    var stream = new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None);

                    if (!HeldRootLocks.TryAdd(normalizedRoot, stream))
                    {
                        stream.Dispose();
                    }

                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Computes an instance-scoped staging root under a fresh Monitor-controlled parent
        /// directory so co-hosted Monitor services (for example Production and Non-Production)
        /// never share a plan root DACL, never collide on punctuation-distinct service names,
        /// and never reuse or delete leftover plans in the legacy <c>terraform-plans</c> parent.
        /// </summary>
        public static string ResolveInstanceRoot(
            string dorcProgramDataRoot,
            string? serviceName,
            bool isProduction)
        {
            var rawSegment = string.IsNullOrWhiteSpace(serviceName)
                ? (isProduction ? "prod" : "nonprod")
                : serviceName.Trim();

            var sanitizedChars = rawSegment
                .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_')
                .ToArray();
            var sanitized = new string(sanitizedChars).Trim('_').ToLowerInvariant();
            if (string.IsNullOrEmpty(sanitized))
            {
                sanitized = isProduction ? "prod" : "nonprod";
            }

            var normalized = rawSegment.ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();
            return Path.Join(dorcProgramDataRoot, DirectoryName, $"{sanitized}-{hash}");
        }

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
            ILogger logger,
            string? instanceScope = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(deploymentResultId);

            var planStorageRoot = ResolvePlanStorageRoot(dorcProgramDataRoot, instanceScope);
            var dispatchDirectoryName =
                $"{deploymentResultId.ToString(CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)}";
            var resultDir = Path.Join(planStorageRoot, dispatchDirectoryName);

            if (!OperatingSystem.IsWindows())
            {
                // DOrc deploys on Windows; this branch exists so the surrounding logic is
                // exercisable off it. No restriction is applied here, so it must never be the
                // production path.
                Directory.CreateDirectory(resultDir);
                ActiveDispatchDirectories.TryAdd(NormalizeDirectoryPath(resultDir), 0);
                return resultDir;
            }

            if (!EnsureExclusiveRootOwnership(planStorageRoot, createIfMissing: true))
            {
                throw new InvalidOperationException(
                    $"Cannot stage Terraform plan under '{planStorageRoot}' because another Monitor process currently owns this staging root or the lock path cannot be verified.");
            }

            Restrict(planStorageRoot, resultDir, readerIdentity, logger);
            ActiveDispatchDirectories.TryAdd(NormalizeDirectoryPath(resultDir), 0);
            return resultDir;
        }

        public static void ReconcileOnStartup(
            string dorcProgramDataRoot,
            ILogger logger,
            string? instanceScope = null)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(dorcProgramDataRoot))
            {
                return;
            }

            var planStorageRoot = ResolvePlanStorageRoot(dorcProgramDataRoot, instanceScope);
            try
            {
                if (!Directory.Exists(NormalizeDirectoryPath(planStorageRoot)))
                {
                    return;
                }

                if (!EnsureExclusiveRootOwnership(planStorageRoot, createIfMissing: false))
                {
                    logger.LogWarning(
                        "Skipping startup reconciliation for Terraform plan storage root '{PlanStorageRoot}' because another Monitor process currently owns it or the lock path could not be verified.",
                        planStorageRoot);
                    return;
                }

                RestrictedDirectory.ReconcileSharedRootTraverseAccess(
                    planStorageRoot,
                    isActiveDirectory: childPath => ActiveDispatchDirectories.ContainsKey(NormalizeDirectoryPath(childPath)),
                    onAbandonedDirectoryFailure: (abandonedPath, quarantined, ex) =>
                    {
                        if (quarantined)
                        {
                            logger.LogWarning(
                                ex,
                                "Quarantined abandoned Terraform plan staging directory '{PlanStorageDir}' on startup but could not delete it.",
                                abandonedPath);
                        }
                        else
                        {
                            logger.LogWarning(
                                ex,
                                "Cleanup of abandoned Terraform plan staging directory '{PlanStorageDir}' is incomplete: failed to restrict permissions; the previous Runner account may still have access.",
                                abandonedPath);
                        }
                    });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning(
                    ex,
                    "Could not reconcile Terraform plan storage root '{PlanStorageRoot}' on startup.",
                    planStorageRoot);
            }
        }

        public static void ReconcileSharedRootTraverseAccess(
            string dorcProgramDataRoot,
            ILogger logger,
            string? instanceScope = null)
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(dorcProgramDataRoot))
            {
                return;
            }

            var planStorageRoot = ResolvePlanStorageRoot(dorcProgramDataRoot, instanceScope);
            try
            {
                RestrictedDirectory.ReconcileSharedRootTraverseAccess(planStorageRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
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
            ILogger logger,
            string? instanceScope = null)
        {
            if (string.IsNullOrWhiteSpace(resultDir) || string.IsNullOrWhiteSpace(dorcProgramDataRoot))
            {
                return;
            }

            try
            {
                string expectedRoot = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(ResolvePlanStorageRoot(dorcProgramDataRoot, instanceScope)));
                string candidatePath = NormalizeDirectoryPath(resultDir);
                ActiveDispatchDirectories.TryRemove(candidatePath, out _);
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
                else if (OperatingSystem.IsWindows())
                {
                    RestrictedDirectory.RemoveOrQuarantineAbandonedDirectory(
                        dirInfo,
                        onFailure: (abandonedPath, quarantined, ex) =>
                        {
                            if (quarantined)
                            {
                                logger.LogWarning(
                                    ex,
                                    "Quarantined leftover Terraform plan staging directory '{PlanStorageDir}' after dispatch but could not delete it.",
                                    abandonedPath);
                            }
                            else
                            {
                                logger.LogWarning(
                                    ex,
                                    "Cleanup of leftover Terraform plan staging directory '{PlanStorageDir}' after dispatch is incomplete: could not revoke Runner access to all remaining artifacts.",
                                    abandonedPath);
                            }
                        });
                    RestrictedDirectory.ReconcileSharedRootTraverseAccess(expectedRoot);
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

        internal static void ReleaseRootLocks(string pathPrefix)
        {
            var normalizedPrefix = NormalizeDirectoryPath(pathPrefix);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var prefixWithSeparator = normalizedPrefix + Path.DirectorySeparatorChar;

            foreach (var key in HeldRootLocks.Keys)
            {
                if ((key.Equals(normalizedPrefix, comparison) || key.StartsWith(prefixWithSeparator, comparison))
                    && HeldRootLocks.TryRemove(key, out var stream))
                {
                    stream.Dispose();
                }
            }
        }

        private static string NormalizeDirectoryPath(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static string ResolvePlanStorageRoot(string dorcProgramDataRoot, string? instanceScope)
        {
            if (string.IsNullOrWhiteSpace(instanceScope))
            {
                return Path.Join(dorcProgramDataRoot, DirectoryName);
            }

            return ResolveInstanceRoot(dorcProgramDataRoot, instanceScope, isProduction: false);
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
