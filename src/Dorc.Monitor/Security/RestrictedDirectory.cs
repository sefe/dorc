using Microsoft.Win32.SafeHandles;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Dorc.Monitor.Security
{
    /// <summary>
    /// Creates - and keeps - the directories the Monitor writes deployment artefacts into.
    ///
    /// Everything written to these directories is derived from resolved deployment properties:
    /// the script group bundle carries them outright, secrets included, and a Terraform plan
    /// carries whatever of them the configuration interpolates. Created by
    /// <see cref="Directory.CreateDirectory(string)"/> under %ProgramData% they inherit an ACL
    /// that admits every authenticated user on the host, and the artefacts inherit it in turn.
    ///
    /// The DACL applied here is protected, so nothing is inherited from the parent, and names
    /// only the account the Monitor runs as, SYSTEM and Administrators - plus whatever
    /// per-deployment principal the caller has to admit for the artefact to be usable at all.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class RestrictedDirectory
    {
        internal const string ArtifactsDirectoryName = "artifacts";
        internal const string PowerShellEvidenceDirectoryName = "PowerShellEvidence";
        internal const string LegacyTerraformPlansV2DirectoryName = "terraform-plans-v2";

        internal const FileSystemRights ProgramDataRootAuthenticatedUsersRights =
            FileSystemRights.Traverse
            | FileSystemRights.ListDirectory
            | FileSystemRights.ReadAttributes
            | FileSystemRights.ReadExtendedAttributes
            | FileSystemRights.CreateDirectories
            | FileSystemRights.Synchronize;

        /// <summary>
        /// Applies the restriction to <paramref name="path"/>, creating it if it is not there.
        ///
        /// The DACL is re-applied on every call rather than only at creation. A directory that
        /// an administrator deleted and re-created by hand, or restored from a backup, is back
        /// to inheriting %ProgramData%'s permissions, and every artefact written into it
        /// afterwards would inherit them too.
        /// </summary>
        public static DirectoryInfo Ensure(string path, params IdentityReference[] additionalModifyIdentities) =>
            EnsureWithOwners(
                path,
                PrivilegedIdentities().ToArray(),
                additionalModifyIdentities);

        internal static string EnsureAndPin(
            string path,
            FileIdentity? expectedParentIdentity,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            params IdentityReference[] additionalModifyIdentities) =>
            EnsureWithOwnersAndPin(
                path,
                expectedParentIdentity,
                PrivilegedIdentities().ToArray(),
                out directoryIdentity,
                out pinnedHandle,
                additionalModifyIdentities);

        internal static DirectoryInfo EnsureWithOwners(
            string path,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            params IdentityReference[] additionalModifyIdentities)
        {
            EnsureWithOwnersAndPin(
                path,
                expectedParentIdentity: null,
                privilegedOwners,
                out _,
                out var pinnedHandle,
                additionalModifyIdentities);
            pinnedHandle.Dispose();
            return new DirectoryInfo(path);
        }

        internal static string EnsureWithOwnersAndPin(
            string path,
            FileIdentity? expectedParentIdentity,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            params IdentityReference[] additionalModifyIdentities) =>
            EnsureWithOwnersAndPrivilegedPeersAndPin(
                path,
                expectedParentIdentity,
                privilegedOwners,
                additionalPrivilegedIdentities: null,
                out directoryIdentity,
                out pinnedHandle,
                additionalModifyIdentities);

        private static readonly object TraverseRootAclLock = new();

        internal static string EnsureWithOwnersAndPrivilegedPeersAndPin(
            string path,
            FileIdentity? expectedParentIdentity,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            IReadOnlyCollection<SecurityIdentifier>? additionalPrivilegedIdentities,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            params IdentityReference[] additionalModifyIdentities) =>
            EnsureWithOwnersAndPrivilegedPeersAndPin(
                path,
                expectedParentIdentity,
                privilegedOwners,
                additionalPrivilegedIdentities,
                preserveNonInheritingTraverse: false,
                out directoryIdentity,
                out pinnedHandle,
                additionalModifyIdentities);

        internal static string EnsureWithOwnersAndPrivilegedPeersAndPin(
            string path,
            FileIdentity? expectedParentIdentity,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            IReadOnlyCollection<SecurityIdentifier>? additionalPrivilegedIdentities,
            bool preserveNonInheritingTraverse,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            params IdentityReference[] additionalModifyIdentities)
        {
            var security = BuildSecurity(
                additionalModifyIdentities,
                inheritToChildren: true,
                additionalPrivilegedIdentities);

            if (File.Exists(path))
            {
                throw new IOException($"Cannot create restricted directory '{path}' because a file already exists at that path.");
            }

            if (IsExistingReparsePoint(path))
            {
                // Setting an ACL or creating through a junction/symlink acts on its target
                // rather than on the link, which would let a local principal redirect the
                // Monitor's privileged DACL rewrite onto an arbitrary directory.
                throw new IOException($"Refusing to create or modify restricted directory at reparse point '{path}'.");
            }

            if (!Directory.Exists(path))
            {
                // FileSystemAclExtensions: creates the directory with the supplied DACL
                // atomically, so it never exists with the ACL it would have inherited.
                security.CreateDirectory(path);
            }

            // Re-open by handle with FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            // verify canonical path, refuse any directory owned by a non-privileged principal
            // (never adopting in-place, because an attacker who pre-created the directory could
            // retain a pre-opened WRITE_DAC handle across an owner/DACL rewrite), and apply the
            // protected DACL directly on the non-FileShare.Delete pinned handle.
            using (var inspectHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                path,
                ReparseFreeHandles.FileReadAttributes | ReparseFreeHandles.ReadControl))
            {
                VerifyCanonicalChildOfParent(inspectHandle, path, expectedParentIdentity);
                directoryIdentity = ReparseFreeHandles.GetFileIdentity(inspectHandle, path);

                var currentOwner = ReparseFreeHandles.GetOwnerSid(inspectHandle, path);
                if (!privilegedOwners.Contains(currentOwner))
                {
                    throw new IOException(
                        $"Refusing to use directory '{path}' because its NTFS owner '{currentOwner}' is not a privileged account.");
                }
            }

            pinnedHandle = ReparseFreeHandles.OpenPinnedDirectoryHandle(
                path,
                ReparseFreeHandles.FileListDirectory
                | ReparseFreeHandles.FileReadAttributes
                | ReparseFreeHandles.ReadControl
                | ReparseFreeHandles.WriteDac);
            try
            {
                VerifyCanonicalChildOfParent(pinnedHandle, path, expectedParentIdentity);
                ReparseFreeHandles.VerifyFileIdentity(pinnedHandle, directoryIdentity, path);

                var pinnedOwner = ReparseFreeHandles.GetOwnerSid(pinnedHandle, path);
                if (!privilegedOwners.Contains(pinnedOwner))
                {
                    throw new IOException(
                        $"Refusing to use directory '{path}' because its NTFS owner '{pinnedOwner}' is not a privileged account.");
                }

                if (preserveNonInheritingTraverse)
                {
                    lock (TraverseRootAclLock)
                    {
                        var currentSecurity = ReparseFreeHandles.GetDirectorySecurity(pinnedHandle, path);
                        var preservedTraverse = ExtractNonInheritingTraverseIdentities(
                            currentSecurity,
                            privilegedOwners);
                        foreach (var traverseSid in preservedTraverse)
                        {
                            Grant(
                                security,
                                traverseSid,
                                FileSystemRights.Traverse | FileSystemRights.Synchronize,
                                InheritanceFlags.None);
                        }

                        ReparseFreeHandles.ApplyProtectedDacl(pinnedHandle, security, path);
                    }
                }
                else
                {
                    ReparseFreeHandles.ApplyProtectedDacl(pinnedHandle, security, path);
                }

                return ReparseFreeHandles.GetCanonicalPath(pinnedHandle, path);
            }
            catch
            {
                pinnedHandle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Grants <paramref name="runnerSid"/> scoped non-inheriting Traverse-only access
        /// (<see cref="FileSystemRights.Traverse"/> | <see cref="FileSystemRights.Synchronize"/>,
        /// <see cref="InheritanceFlags.None"/>) on a shared Monitor-owned root directory such as
        /// <c>terraform-plans</c>, without <see cref="FileSystemRights.ListDirectory"/> or child
        /// inheritance, so deployment accounts lacking <c>SeChangeNotifyPrivilege</c> can traverse
        /// to their own per-dispatch subdirectory.
        /// </summary>
        internal static void EnsureNonInheritingTraverseOnRoot(
            string rootPath,
            FileIdentity expectedRootIdentity,
            SecurityIdentifier runnerSid)
        {
            UpdateNonInheritingTraverseOnRoot(rootPath, expectedRootIdentity, runnerSid, add: true);
        }

        /// <summary>
        /// Removes <paramref name="runnerSid"/>'s scoped non-inheriting Traverse-only ACE from a
        /// shared Monitor-owned root directory once no active dispatches require it.
        /// </summary>
        internal static void RevokeNonInheritingTraverseOnRoot(
            string rootPath,
            FileIdentity expectedRootIdentity,
            SecurityIdentifier runnerSid)
        {
            UpdateNonInheritingTraverseOnRoot(rootPath, expectedRootIdentity, runnerSid, add: false);
        }

        private static void UpdateNonInheritingTraverseOnRoot(
            string rootPath,
            FileIdentity expectedRootIdentity,
            SecurityIdentifier runnerSid,
            bool add)
        {
            var basePrivileged = PrivilegedIdentities().ToHashSet();
            if (basePrivileged.Contains(runnerSid) || BroadGroupSids.Contains(runnerSid))
            {
                return;
            }

            lock (TraverseRootAclLock)
            {
                using var handle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                    rootPath,
                    ReparseFreeHandles.FileReadAttributes
                    | ReparseFreeHandles.ReadControl
                    | ReparseFreeHandles.WriteDac);
                ReparseFreeHandles.VerifyFileIdentity(handle, expectedRootIdentity, rootPath);

                var currentSecurity = ReparseFreeHandles.GetDirectorySecurity(handle, rootPath);
                var preservedPeers = ExtractPreservedPeerPrivilegedIdentities(currentSecurity, basePrivileged);
                var allPrivileged = preservedPeers.Count == 0
                    ? basePrivileged
                    : basePrivileged.Concat(preservedPeers).ToHashSet();
                if (allPrivileged.Contains(runnerSid))
                {
                    return;
                }

                var traverseIdentities = ExtractNonInheritingTraverseIdentities(currentSecurity, allPrivileged)
                    .ToHashSet();
                if (add)
                {
                    if (!traverseIdentities.Add(runnerSid))
                    {
                        return;
                    }
                }
                else
                {
                    if (!traverseIdentities.Remove(runnerSid))
                    {
                        return;
                    }
                }

                var updatedSecurity = BuildSecurity([], inheritToChildren: true, preservedPeers);
                foreach (var sid in traverseIdentities)
                {
                    Grant(
                        updatedSecurity,
                        sid,
                        FileSystemRights.Traverse | FileSystemRights.Synchronize,
                        InheritanceFlags.None);
                }

                ReparseFreeHandles.ApplyProtectedDacl(handle, updatedSecurity, rootPath);
            }
        }

        private static IReadOnlyList<SecurityIdentifier> ExtractNonInheritingTraverseIdentities(
            DirectorySecurity currentSecurity,
            IReadOnlyCollection<SecurityIdentifier> privilegedIdentities)
        {
            if (!currentSecurity.AreAccessRulesProtected)
            {
                return Array.Empty<SecurityIdentifier>();
            }

            var privilegedSet = privilegedIdentities.ToHashSet();
            var traverseIdentities = new List<SecurityIdentifier>();
            foreach (var rule in currentSecurity
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>())
            {
                if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (privilegedSet.Contains(sid) || BroadGroupSids.Contains(sid))
                {
                    continue;
                }

                if ((rule.FileSystemRights & ~FileSystemRights.Synchronize) == FileSystemRights.Traverse
                    && rule.InheritanceFlags == InheritanceFlags.None
                    && rule.PropagationFlags == PropagationFlags.None)
                {
                    traverseIdentities.Add(sid);
                }
            }

            return traverseIdentities.Distinct().ToArray();
        }

        /// <summary>
        /// Ensures <c>%ProgramData%\dorc</c> exists, is owned by a privileged Monitor/SYSTEM/Admin
        /// principal, carries a protected DACL that removes <c>FILE_DELETE_CHILD</c>,
        /// <c>Delete</c>, <c>ChangePermissions</c>, and <c>TakeOwnership</c> from all non-privileged
        /// principals while permitting runner accounts non-inheriting subdirectory creation and traversal,
        /// and pre-creates <c>terraform-plans</c> beneath it as privileged-owned so no non-privileged
        /// principal can squat it.
        /// </summary>
        public static DirectoryInfo EnsureProgramDataRoot(string path)
        {
            var info = EnsureProgramDataRootAndPin(path, out _, out var pinnedHandle);
            pinnedHandle.Dispose();
            return info;
        }

        internal static DirectoryInfo EnsureProgramDataRootAndPin(
            string path,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle) =>
            EnsureProgramDataRootAndPin(path, out directoryIdentity, out pinnedHandle, out _);

        internal static DirectoryInfo EnsureProgramDataRootAndPin(
            string path,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            out IReadOnlyList<SecurityIdentifier> preservedPeerIdentities) =>
            EnsureProgramDataRootWithOwners(
                path,
                PrivilegedIdentities().ToArray(),
                out directoryIdentity,
                out pinnedHandle,
                out preservedPeerIdentities);

        internal static DirectoryInfo EnsureProgramDataRootWithOwners(
            string path,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle) =>
            EnsureProgramDataRootWithOwners(
                path,
                privilegedOwners,
                out directoryIdentity,
                out pinnedHandle,
                out _);

        internal static DirectoryInfo EnsureProgramDataRootWithOwners(
            string path,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedHandle,
            out IReadOnlyList<SecurityIdentifier> preservedPeerIdentities)
        {
            var security = BuildProgramDataRootSecurity();
            var bootstrapPrivilegedSecurity = BuildSecurity([], inheritToChildren: false);

            if (File.Exists(path))
            {
                throw new IOException($"Cannot create ProgramData root directory '{path}' because a file already exists at that path.");
            }

            if (IsExistingReparsePoint(path))
            {
                throw new IOException($"Refusing to create or modify ProgramData root directory at reparse point '{path}'.");
            }

            bool createdBootstrapRoot = false;
            if (!Directory.Exists(path))
            {
                // Bootstrap with privileged-only permissions first so Authenticated Users cannot
                // claim 'terraform-plans' or 'artifacts' before both reserved children exist.
                bootstrapPrivilegedSecurity.CreateDirectory(path);
                createdBootstrapRoot = true;
            }

            preservedPeerIdentities = Array.Empty<SecurityIdentifier>();
            bool needsDaclHardening;
            using (var inspectHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                path,
                ReparseFreeHandles.FileReadAttributes | ReparseFreeHandles.ReadControl))
            {
                VerifyCanonicalChildOfParent(inspectHandle, path, expectedParentIdentity: null);
                directoryIdentity = ReparseFreeHandles.GetFileIdentity(inspectHandle, path);

                var currentOwner = ReparseFreeHandles.GetOwnerSid(inspectHandle, path);
                if (!privilegedOwners.Contains(currentOwner))
                {
                    throw new IOException(
                        $"Refusing to use directory '{path}' because its NTFS owner '{currentOwner}' is not a privileged account.");
                }

                var currentSecurity = ReparseFreeHandles.GetDirectorySecurity(inspectHandle, path);
                preservedPeerIdentities = ExtractPreservedPeerPrivilegedIdentities(currentSecurity, privilegedOwners);
                needsDaclHardening = createdBootstrapRoot
                    || NeedsProgramDataRootDaclHardening(currentSecurity, preservedPeerIdentities);
            }

            var effectiveChildOwners = preservedPeerIdentities.Count == 0
                ? privilegedOwners
                : privilegedOwners.Concat(preservedPeerIdentities).Distinct().ToArray();
            security = BuildProgramDataRootSecurity(effectiveChildOwners);
            bootstrapPrivilegedSecurity = BuildSecurity([], inheritToChildren: false, effectiveChildOwners);

            var pinDesiredAccess = ReparseFreeHandles.FileListDirectory
                | ReparseFreeHandles.FileReadAttributes
                | ReparseFreeHandles.ReadControl
                | (needsDaclHardening ? ReparseFreeHandles.WriteDac : 0u);
            pinnedHandle = ReparseFreeHandles.OpenPinnedDirectoryHandle(path, pinDesiredAccess);
            try
            {
                VerifyCanonicalChildOfParent(pinnedHandle, path, expectedParentIdentity: null);
                ReparseFreeHandles.VerifyFileIdentity(pinnedHandle, directoryIdentity, path);

                var pinnedOwner = ReparseFreeHandles.GetOwnerSid(pinnedHandle, path);
                if (!privilegedOwners.Contains(pinnedOwner))
                {
                    throw new IOException(
                        $"Refusing to use directory '{path}' because its NTFS owner '{pinnedOwner}' is not a privileged account.");
                }

                if (needsDaclHardening && !createdBootstrapRoot)
                {
                    ReparseFreeHandles.ApplyProtectedDacl(pinnedHandle, bootstrapPrivilegedSecurity, path);
                }

                // Provision terraform-plans, artifacts, and PowerShellEvidence under %ProgramData%\dorc
                // while the root still blocks Authenticated Users from creating subdirectories, preventing
                // any local user from squatting any reserved directory name. Preserve peer Monitor
                // identities with FullControl (not downgraded to Modify) so co-hosted Monitors retain
                // WRITE_DAC on shared roots.
                var terraformPlansPath = Path.Join(path, Terraform.TerraformPlanStore.DirectoryName);
                EnsureWithOwnersAndPrivilegedPeersAndPin(
                    terraformPlansPath,
                    directoryIdentity,
                    effectiveChildOwners,
                    effectiveChildOwners,
                    preserveNonInheritingTraverse: true,
                    out _,
                    out var terraformPlansPinHandle);
                terraformPlansPinHandle.Dispose();

                var artifactsPath = Path.Join(path, ArtifactsDirectoryName);
                EnsureWithOwnersAndPrivilegedPeersAndPin(
                    artifactsPath,
                    directoryIdentity,
                    effectiveChildOwners,
                    effectiveChildOwners,
                    out _,
                    out var artifactsPinHandle);
                artifactsPinHandle.Dispose();

                var powerShellEvidencePath = Path.Join(path, PowerShellEvidenceDirectoryName);
                EnsureWithOwnersAndPrivilegedPeersAndPin(
                    powerShellEvidencePath,
                    directoryIdentity,
                    effectiveChildOwners,
                    effectiveChildOwners,
                    out _,
                    out var powerShellEvidencePinHandle);
                powerShellEvidencePinHandle.Dispose();

                ReconcileLegacyTerraformPlansV2Root(path, directoryIdentity, effectiveChildOwners, preservedPeerIdentities);

                if (needsDaclHardening)
                {
                    ReparseFreeHandles.ApplyProtectedDacl(pinnedHandle, security, path);
                }

                return new DirectoryInfo(path);
            }
            catch
            {
                pinnedHandle.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Creates a brand-new restricted directory at <paramref name="path"/>, failing atomically
        /// if any file, directory, junction, or symlink already exists at that path, and returns
        /// its kernel-normalized canonical path.
        /// </summary>
        public static string CreateNew(string path, params IdentityReference[] additionalModifyIdentities) =>
            CreateNew(path, out _, additionalModifyIdentities);

        internal static string CreateNew(
            string path,
            out FileIdentity directoryIdentity,
            params IdentityReference[] additionalModifyIdentities)
        {
            var canonicalPath = CreateNew(
                path,
                expectedParentIdentity: null,
                out directoryIdentity,
                out var pinnedDirectoryHandle,
                additionalModifyIdentities);
            pinnedDirectoryHandle.Dispose();
            return canonicalPath;
        }

        internal static string CreateNew(
            string path,
            FileIdentity? expectedParentIdentity,
            out FileIdentity directoryIdentity,
            out SafeFileHandle pinnedDirectoryHandle,
            params IdentityReference[] additionalModifyIdentities)
        {
            var trimmedFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var parentPath = Path.GetDirectoryName(trimmedFullPath)
                ?? throw new IOException($"Cannot create restricted directory '{path}' without a parent directory.");
            var leafName = Path.GetFileName(trimmedFullPath);
            if (string.IsNullOrEmpty(leafName))
            {
                throw new IOException($"Cannot create restricted directory '{path}' without a directory name.");
            }

            using var parentHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                parentPath,
                ReparseFreeHandles.FileReadAttributes);
            if (expectedParentIdentity.HasValue)
            {
                ReparseFreeHandles.VerifyFileIdentity(
                    parentHandle,
                    expectedParentIdentity.Value,
                    parentPath);
            }

            var expectedCanonical = Path.Join(
                ReparseFreeHandles.GetCanonicalPath(parentHandle, parentPath),
                leafName);

            var security = BuildSecurity(additionalModifyIdentities);
            var actualCanonical = ReparseFreeHandles.CreateNewDirectoryWithSecurity(
                trimmedFullPath,
                security,
                out directoryIdentity,
                out pinnedDirectoryHandle);
            if (!string.Equals(actualCanonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
            {
                pinnedDirectoryHandle.Dispose();
                throw new IOException(
                    $"Newly created restricted directory '{path}' resolved to '{actualCanonical}' instead of '{expectedCanonical}'.");
            }

            return actualCanonical;
        }

        private static void VerifyCanonicalChildOfParent(
            SafeFileHandle handle,
            string path,
            FileIdentity? expectedParentIdentity)
        {
            var trimmedFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            EnsureNoAncestorReparsePoints(trimmedFullPath, path);

            var parentPath = Path.GetDirectoryName(trimmedFullPath);
            var leafName = Path.GetFileName(trimmedFullPath);
            if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(leafName))
            {
                return;
            }

            using var parentHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                parentPath,
                ReparseFreeHandles.FileReadAttributes);
            if (expectedParentIdentity.HasValue)
            {
                ReparseFreeHandles.VerifyFileIdentity(
                    parentHandle,
                    expectedParentIdentity.Value,
                    parentPath);
            }

            var expectedCanonical = Path.Join(
                ReparseFreeHandles.GetCanonicalPath(parentHandle, parentPath),
                leafName);
            var actualCanonical = ReparseFreeHandles.GetCanonicalPath(handle, path);
            if (!string.Equals(actualCanonical, expectedCanonical, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    $"Refusing to apply a restricted ACL to '{path}' because it resolved to '{actualCanonical}' instead of '{expectedCanonical}'.");
            }
        }

        private static void EnsureNoAncestorReparsePoints(string trimmedFullPath, string originalPath)
        {
            var root = Path.GetPathRoot(trimmedFullPath);
            var current = Path.GetDirectoryName(trimmedFullPath);
            while (!string.IsNullOrEmpty(current)
                && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                if (IsExistingReparsePoint(current))
                {
                    throw new IOException(
                        $"Refusing to apply a restricted ACL to '{originalPath}' because ancestor directory '{current}' is a reparse point.");
                }

                var next = Path.GetDirectoryName(current);
                if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = next;
            }
        }

        internal static bool IsExistingReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
        }

        internal const string OwnerRightsSidValue = "S-1-3-4";

        public static DirectorySecurity BuildProgramDataRootSecurity(
            IEnumerable<SecurityIdentifier>? additionalPrivilegedIdentities = null)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            var allPrivileged = additionalPrivilegedIdentities == null
                ? PrivilegedIdentities().Distinct()
                : PrivilegedIdentities().Concat(additionalPrivilegedIdentities).Distinct();
            foreach (var identity in allPrivileged)
            {
                Grant(security, identity, FileSystemRights.FullControl);
            }

            Grant(
                security,
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions);

            // Authenticated Users receive ONLY non-inheriting traversal/listing/subdirectory-creation
            // on %ProgramData%\dorc so per-dispatch Dorc.TerraformRunner scratch directories can be
            // created directly beneath %ProgramData%\dorc while ZERO non-privileged principal holds
            // FILE_DELETE_CHILD, Delete, ChangePermissions, TakeOwnership, or CreateFiles on
            // %ProgramData%\dorc itself.
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                ProgramDataRootAuthenticatedUsersRights,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));

            return security;
        }

        private static readonly HashSet<SecurityIdentifier> BroadGroupSids = new()
        {
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null),
            new SecurityIdentifier(OwnerRightsSidValue)
        };

        private static IReadOnlyList<SecurityIdentifier> ExtractPreservedPeerPrivilegedIdentities(
            DirectorySecurity currentSecurity,
            IReadOnlyCollection<SecurityIdentifier> basePrivilegedIdentities)
        {
            if (!currentSecurity.AreAccessRulesProtected)
            {
                return Array.Empty<SecurityIdentifier>();
            }

            const InheritanceFlags fullInheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var baseSet = basePrivilegedIdentities.ToHashSet();
            var peers = new List<SecurityIdentifier>();
            foreach (var rule in currentSecurity
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>())
            {
                if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (baseSet.Contains(sid) || BroadGroupSids.Contains(sid))
                {
                    continue;
                }

                if (rule.FileSystemRights == FileSystemRights.FullControl
                    && rule.InheritanceFlags == fullInheritance
                    && rule.PropagationFlags == PropagationFlags.None)
                {
                    peers.Add(sid);
                }
            }

            return peers.Distinct().ToArray();
        }

        private static void ReconcileLegacyTerraformPlansV2Root(
            string programDataRoot,
            FileIdentity rootIdentity,
            IReadOnlyCollection<SecurityIdentifier> privilegedOwners,
            IReadOnlyList<SecurityIdentifier> preservedPeerIdentities)
        {
            var legacyPath = Path.Join(programDataRoot, LegacyTerraformPlansV2DirectoryName);
            if (!Directory.Exists(legacyPath) || IsExistingReparsePoint(legacyPath))
            {
                return;
            }

            // Harden the legacy v2 root (and revoke lingering Runner reader grants on children)
            // before sweeping any crash-orphaned directories.
            var hardenedSecurity = BuildSecurity([], inheritToChildren: true, preservedPeerIdentities);
            using (var legacyPin = ReparseFreeHandles.OpenWriteExcludingDirectoryHandle(
                legacyPath,
                ReparseFreeHandles.FileListDirectory
                | ReparseFreeHandles.FileReadAttributes
                | ReparseFreeHandles.ReadControl
                | ReparseFreeHandles.WriteDac))
            {
                VerifyCanonicalChildOfParent(legacyPin, legacyPath, rootIdentity);
                var legacyOwner = ReparseFreeHandles.GetOwnerSid(legacyPin, legacyPath);
                if (!privilegedOwners.Contains(legacyOwner))
                {
                    return;
                }

                var canonicalLegacyRoot = ReparseFreeHandles.GetCanonicalPath(legacyPin, legacyPath);
                ReparseFreeHandles.ApplyProtectedDacl(legacyPin, hardenedSecurity, legacyPath);
                var hardenedFileSecurity = BuildProtectedFileSecurity(preservedPeerIdentities);
                var cutoff = DateTime.UtcNow - Terraform.TerraformPlanStore.OrphanedPlanRetention;

                foreach (var child in new DirectoryInfo(legacyPath).EnumerateDirectories())
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    var initialChildWriteUtc = child.LastWriteTimeUtc;

                    // Rolling upgrade safety: a co-hosted older Monitor holds an exclusive
                    // `.monitor-instance.lock` inside its legacy service root. Acquire that lock
                    // before confining or deleting the subtree, and skip live instances whose lock
                    // is already held so active plans/applies are not broken mid-flight.
                    if (!TryAcquireLegacyInstanceLock(child, out var legacyInstanceLock, out var createdTemporaryLock))
                    {
                        continue;
                    }

                    bool shouldDeleteChild = false;
                    try
                    {
                        ConfineLegacySubtree(child, canonicalLegacyRoot, hardenedSecurity, hardenedFileSecurity);

                        var hasNonLockEntries = child.EnumerateFileSystemInfos().Any(
                            e => !string.Equals(e.Name, LegacyMonitorInstanceLockFileName, StringComparison.OrdinalIgnoreCase));
                        if (!hasNonLockEntries)
                        {
                            shouldDeleteChild = true;
                        }
                        else
                        {
                            // Derive expiry for non-empty subtrees strictly from non-lock artefact
                            // timestamps so probing with a temporary sentinel never prevents expiry.
                            var newestArtefactWriteUtc = GetNewestNonLockArtefactWriteTimeUtc(child);
                            shouldDeleteChild = (newestArtefactWriteUtc ?? initialChildWriteUtc) <= cutoff;
                        }

                        if (shouldDeleteChild)
                        {
                            // Delete all non-lock contents while still holding the exclusive
                            // instance lock so a restarting older Monitor cannot acquire the lock
                            // and write fresh artefacts into a tree being recursively deleted.
                            DeleteLegacySubtreeContentsExceptLock(child);
                        }
                    }
                    finally
                    {
                        legacyInstanceLock.Dispose();
                    }

                    if (shouldDeleteChild)
                    {
                        try
                        {
                            if (!createdTemporaryLock)
                            {
                                foreach (var lockFile in child.EnumerateFiles(LegacyMonitorInstanceLockFileName))
                                {
                                    if ((lockFile.Attributes & FileAttributes.ReparsePoint) == 0)
                                    {
                                        lockFile.Delete();
                                    }
                                }
                            }

                            var childFullPath = Path.GetFullPath(child.FullName);
                            if (!childFullPath.StartsWith(canonicalLegacyRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new IOException($"Refusing to delete legacy directory outside '{canonicalLegacyRoot}': '{childFullPath}'.");
                            }

                            child.Delete(recursive: false);
                        }
                        catch
                        {
                            // Best-effort non-recursive removal; safely fails if an older Monitor
                            // re-acquired the directory after the lock was released.
                        }
                    }
                    else if (createdTemporaryLock)
                    {
                        try
                        {
                            // Creating and deleting the temporary sentinel refreshes LastWriteTimeUtc;
                            // restore the original timestamp so retained directories can still age out.
                            Directory.SetLastWriteTimeUtc(child.FullName, initialChildWriteUtc);
                        }
                        catch
                        {
                            // Best-effort timestamp restoration.
                        }
                    }
                }
            }

            try
            {
                var legacyDir = new DirectoryInfo(legacyPath);
                if (!legacyDir.EnumerateFileSystemInfos().Any())
                {
                    legacyDir.Delete(recursive: false);
                }
            }
            catch
            {
                // Best-effort removal when legacy v2 root is now empty.
            }
        }

        private static void DeleteLegacySubtreeContentsExceptLock(DirectoryInfo legacyInstanceDir)
        {
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = legacyInstanceDir.EnumerateFileSystemInfos();
            }
            catch
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (string.Equals(entry.Name, LegacyMonitorInstanceLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (entry is DirectoryInfo dir)
                        {
                            dir.Delete(recursive: false);
                        }
                        else
                        {
                            entry.Delete();
                        }
                    }
                    else if (entry is DirectoryInfo subDir)
                    {
                        subDir.Delete(recursive: true);
                    }
                    else
                    {
                        entry.Delete();
                    }
                }
                catch
                {
                    // Best-effort deletion of individual legacy entries while holding lock.
                }
            }
        }

        private const string LegacyMonitorInstanceLockFileName = ".monitor-instance.lock";

        private static bool TryAcquireLegacyInstanceLock(
            DirectoryInfo legacyInstanceDir,
            out IDisposable lockHandle,
            out bool createdTemporaryLock)
        {
            lockHandle = null!;
            createdTemporaryLock = false;
            var lockPath = Path.Join(legacyInstanceDir.FullName, LegacyMonitorInstanceLockFileName);
            if (Dorc.Core.Security.PathConfinement.HasExistingReparsePoint(lockPath))
            {
                return false;
            }

            try
            {
                var existingLock = legacyInstanceDir
                    .EnumerateFiles(LegacyMonitorInstanceLockFileName)
                    .FirstOrDefault();
                if (existingLock is not null)
                {
                    lockHandle = existingLock.Open(
                        FileMode.Open,
                        FileAccess.ReadWrite,
                        FileShare.None);
                    return true;
                }

                lockHandle = File.OpenHandle(
                    lockPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    FileOptions.DeleteOnClose);
                createdTemporaryLock = true;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static FileSecurity BuildProtectedFileSecurity(
            IReadOnlyList<SecurityIdentifier> preservedPeerIdentities)
        {
            var fileSecurity = new FileSecurity();
            fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var allPrivileged = preservedPeerIdentities.Count == 0
                ? PrivilegedIdentities().Distinct()
                : PrivilegedIdentities().Concat(preservedPeerIdentities).Distinct();
            foreach (var identity in allPrivileged)
            {
                fileSecurity.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            // Restrict OWNER RIGHTS (S-1-3-4) to ReadPermissions so a legacy Runner that owns
            // an orphaned plan file cannot rewrite its DACL to re-grant itself read access.
            fileSecurity.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));

            return fileSecurity;
        }

        private static void ConfineLegacySubtree(
            DirectoryInfo directory,
            string expectedCanonicalParent,
            DirectorySecurity hardenedDirectorySecurity,
            FileSecurity hardenedFileSecurity)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            SafeFileHandle dirHandle;
            string canonicalDir;
            try
            {
                dirHandle = ReparseFreeHandles.OpenWriteExcludingDirectoryHandle(
                    directory.FullName,
                    ReparseFreeHandles.FileListDirectory
                    | ReparseFreeHandles.FileReadAttributes
                    | ReparseFreeHandles.ReadControl
                    | ReparseFreeHandles.WriteDac);
            }
            catch
            {
                return;
            }

            using (dirHandle)
            {
                try
                {
                    canonicalDir = ReparseFreeHandles.GetCanonicalPath(dirHandle, directory.FullName);
                    var expectedCanonicalDir = Path.Join(expectedCanonicalParent, directory.Name);
                    if (!string.Equals(canonicalDir, expectedCanonicalDir, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    ReparseFreeHandles.ApplyProtectedDacl(dirHandle, hardenedDirectorySecurity, directory.FullName);
                }
                catch
                {
                    return;
                }

                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = directory.EnumerateFileSystemInfos();
                }
                catch
                {
                    return;
                }

                foreach (var entry in entries)
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo subDir)
                    {
                        ConfineLegacySubtree(subDir, canonicalDir, hardenedDirectorySecurity, hardenedFileSecurity);
                    }
                    else if (entry is FileInfo file)
                    {
                        if (string.Equals(file.Name, LegacyMonitorInstanceLockFileName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        try
                        {
                            var expectedCanonicalFile = Path.Join(canonicalDir, file.Name);
                            using var fileHandle = ReparseFreeHandles.OpenVerifiedRegularFileForDacl(
                                file.FullName,
                                expectedCanonicalFile);
                            ReparseFreeHandles.VerifySingleLinkRegularFile(fileHandle, file.FullName);
                            ReparseFreeHandles.ApplyProtectedDacl(fileHandle, hardenedFileSecurity, file.FullName);
                        }
                        catch
                        {
                            // Best-effort confinement on legacy regular files; skip multi-link or vanished files.
                        }
                    }
                }
            }
        }

        private static DateTime? GetNewestNonLockArtefactWriteTimeUtc(DirectoryInfo directory)
        {
            DateTime? newest = null;
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = directory.EnumerateFileSystemInfos();
            }
            catch
            {
                return null;
            }

            foreach (var entry in entries)
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0
                    || string.Equals(entry.Name, LegacyMonitorInstanceLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime? candidate;
                if (entry is DirectoryInfo subDir)
                {
                    var descendantNewest = GetNewestNonLockArtefactWriteTimeUtc(subDir);
                    candidate = descendantNewest.HasValue && descendantNewest.Value > subDir.LastWriteTimeUtc
                        ? descendantNewest.Value
                        : subDir.LastWriteTimeUtc;
                }
                else
                {
                    candidate = entry.LastWriteTimeUtc;
                }

                if (candidate.HasValue && (!newest.HasValue || candidate.Value > newest.Value))
                {
                    newest = candidate.Value;
                }
            }

            return newest;
        }

        private static bool NeedsProgramDataRootDaclHardening(
            DirectorySecurity currentSecurity,
            IReadOnlyList<SecurityIdentifier>? preservedPeerIdentities = null)
        {
            if (!currentSecurity.AreAccessRulesProtected)
            {
                return true;
            }

            var privilegedIdentities = preservedPeerIdentities == null || preservedPeerIdentities.Count == 0
                ? PrivilegedIdentities().ToHashSet()
                : PrivilegedIdentities().Concat(preservedPeerIdentities).ToHashSet();
            var ownerRightsSid = new SecurityIdentifier(OwnerRightsSidValue);
            var authenticatedUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

            var rules = currentSecurity
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();

            var seenPrivileged = new HashSet<SecurityIdentifier>();
            var hasOwnerRights = false;
            var hasAuthenticatedUsers = false;

            const InheritanceFlags fullInheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            foreach (var rule in rules)
            {
                if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow)
                {
                    return true;
                }

                var sid = (SecurityIdentifier)rule.IdentityReference;
                if (privilegedIdentities.Contains(sid))
                {
                    if (rule.FileSystemRights != FileSystemRights.FullControl
                        || rule.InheritanceFlags != fullInheritance
                        || rule.PropagationFlags != PropagationFlags.None)
                    {
                        return true;
                    }

                    seenPrivileged.Add(sid);
                }
                else if (sid == ownerRightsSid)
                {
                    if ((rule.FileSystemRights & ~FileSystemRights.Synchronize) != FileSystemRights.ReadPermissions
                        || rule.InheritanceFlags != fullInheritance
                        || rule.PropagationFlags != PropagationFlags.None)
                    {
                        return true;
                    }

                    hasOwnerRights = true;
                }
                else if (sid == authenticatedUsersSid)
                {
                    if (rule.FileSystemRights != ProgramDataRootAuthenticatedUsersRights
                        || rule.InheritanceFlags != InheritanceFlags.None
                        || rule.PropagationFlags != PropagationFlags.None)
                    {
                        return true;
                    }

                    hasAuthenticatedUsers = true;
                }
                else
                {
                    return true;
                }
            }

            return !seenPrivileged.SetEquals(privilegedIdentities)
                || !hasOwnerRights
                || !hasAuthenticatedUsers;
        }

        public static DirectorySecurity BuildSecurity(IEnumerable<IdentityReference> additionalModifyIdentities) =>
            BuildSecurity(additionalModifyIdentities, inheritToChildren: true);

        public static DirectorySecurity BuildSecurity(
            IEnumerable<IdentityReference> additionalModifyIdentities,
            bool inheritToChildren,
            IEnumerable<SecurityIdentifier>? additionalPrivilegedIdentities = null)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inheritance = inheritToChildren
                ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                : InheritanceFlags.None;

            var allPrivileged = additionalPrivilegedIdentities == null
                ? PrivilegedIdentities().Distinct()
                : PrivilegedIdentities().Concat(additionalPrivilegedIdentities).Distinct();
            foreach (var identity in allPrivileged)
            {
                Grant(security, identity, FileSystemRights.FullControl, inheritance);
            }

            // Explicit OWNER RIGHTS (S-1-3-4) with ReadPermissions only suppresses NTFS's implicit
            // Owner WRITE_DAC, preventing a Runner-owned child file or subdirectory from rewriting
            // its own DACL to re-grant access after Monitor revokes the Runner ACE.
            Grant(
                security,
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions,
                inheritance);

            foreach (var identity in additionalModifyIdentities)
            {
                // Modify, not FullControl: a deployment principal has to create, read and
                // replace its own artefacts, but it has no reason to be able to rewrite the
                // directory's ACL and re-open it to the host.
                Grant(security, identity, FileSystemRights.Modify | FileSystemRights.Synchronize, inheritance);
            }

            return security;
        }

        public static DirectorySecurity BuildReadAndExecuteDirectorySecurity(
            IEnumerable<IdentityReference> additionalReadIdentities,
            bool inheritToChildren = true)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var privilegedSet = PrivilegedIdentities().ToHashSet();
            var inheritance = inheritToChildren
                ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit
                : InheritanceFlags.None;

            foreach (var identity in privilegedSet)
            {
                Grant(security, identity, FileSystemRights.FullControl, inheritance);
            }

            Grant(
                security,
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions,
                inheritance);

            foreach (var identity in additionalReadIdentities.Distinct())
            {
                if (identity is SecurityIdentifier sid && privilegedSet.Contains(sid))
                {
                    continue;
                }

                Grant(
                    security,
                    identity,
                    FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                    inheritance);
            }

            return security;
        }

        public static FileSecurity BuildReadAndExecuteFileSecurity(IEnumerable<IdentityReference> additionalReadIdentities)
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var privilegedSet = PrivilegedIdentities().ToHashSet();

            foreach (var identity in privilegedSet)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));

            foreach (var identity in additionalReadIdentities.Distinct())
            {
                if (identity is SecurityIdentifier sid && privilegedSet.Contains(sid))
                {
                    continue;
                }

                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            return security;
        }

        /// <summary>
        /// Confines an extracted per-request build drop directory and all of its extracted
        /// subdirectories and single-link files to Monitor, SYSTEM, and Administrators
        /// (<see cref="FileSystemRights.FullControl"/>), while granting explicit
        /// <see cref="FileSystemRights.ReadAndExecute"/> (with <c>ContainerInherit | ObjectInherit</c>
        /// on directories) only to <paramref name="additionalReadIdentities"/>.
        /// </summary>
        public static void RestrictReadTree(
            string directoryPath,
            IEnumerable<IdentityReference> additionalReadIdentities)
        {
            var readers = additionalReadIdentities.Distinct().ToArray();
            var dirSecurity = BuildReadAndExecuteDirectorySecurity(readers, inheritToChildren: true);
            var fileSecurity = BuildReadAndExecuteFileSecurity(readers);
            var privilegedOwners = PrivilegedIdentities().ToHashSet();

            using var rootHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                directoryPath,
                ReparseFreeHandles.FileListDirectory
                | ReparseFreeHandles.FileReadAttributes
                | ReparseFreeHandles.ReadControl
                | ReparseFreeHandles.WriteDac);
            VerifyCanonicalChildOfParent(rootHandle, directoryPath, expectedParentIdentity: null);

            var currentOwner = ReparseFreeHandles.GetOwnerSid(rootHandle, directoryPath);
            if (!privilegedOwners.Contains(currentOwner))
            {
                throw new IOException(
                    $"Refusing to grant artefact read access on '{directoryPath}' because its NTFS owner '{currentOwner}' is not a privileged account.");
            }

            var canonicalRoot = ReparseFreeHandles.GetCanonicalPath(rootHandle, directoryPath);
            ReparseFreeHandles.ApplyProtectedDacl(rootHandle, dirSecurity, canonicalRoot);
            RestrictReadTreeChildren(canonicalRoot, canonicalRoot, dirSecurity, fileSecurity);
        }

        private static void RestrictReadTreeChildren(
            string parentCanonicalDirectory,
            string treeCanonicalRoot,
            DirectorySecurity dirSecurity,
            FileSecurity fileSecurity)
        {
            var rootPrefix = treeCanonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? treeCanonicalRoot
                : treeCanonicalRoot + Path.DirectorySeparatorChar;

            foreach (var entry in new DirectoryInfo(parentCanonicalDirectory).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException(
                        $"Refusing to apply artefact read ACL to reparse point '{entry.FullName}'.");
                }

                var expectedChildCanonical = Path.Join(parentCanonicalDirectory, entry.Name);
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    using var childDirHandle = ReparseFreeHandles.OpenVerifiedDirectoryHandle(
                        expectedChildCanonical,
                        ReparseFreeHandles.FileListDirectory
                        | ReparseFreeHandles.FileReadAttributes
                        | ReparseFreeHandles.ReadControl
                        | ReparseFreeHandles.WriteDac);
                    var actualChildCanonical = ReparseFreeHandles.GetCanonicalPath(childDirHandle, expectedChildCanonical);
                    if (!string.Equals(actualChildCanonical, expectedChildCanonical, StringComparison.OrdinalIgnoreCase)
                        || !actualChildCanonical.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException(
                            $"Refusing to apply artefact read ACL to '{expectedChildCanonical}' because its canonical path '{actualChildCanonical}' escaped '{treeCanonicalRoot}'.");
                    }

                    ReparseFreeHandles.ApplyProtectedDacl(childDirHandle, dirSecurity, actualChildCanonical);
                    RestrictReadTreeChildren(actualChildCanonical, treeCanonicalRoot, dirSecurity, fileSecurity);
                }
                else
                {
                    using var fileHandle = ReparseFreeHandles.OpenVerifiedRegularFileForDacl(
                        expectedChildCanonical,
                        expectedChildCanonical);
                    ReparseFreeHandles.ApplyProtectedDacl(fileHandle, fileSecurity, expectedChildCanonical);
                }
            }
        }

        public static FileSecurity BuildFileSecurity(IEnumerable<IdentityReference> additionalModifyIdentities)
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (var identity in PrivilegedIdentities())
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(OwnerRightsSidValue),
                FileSystemRights.ReadPermissions,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));

            foreach (var identity in additionalModifyIdentities)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.Modify | FileSystemRights.Synchronize,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            return security;
        }

        private static void Grant(
            DirectorySecurity security,
            IdentityReference identity,
            FileSystemRights rights,
            InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) =>
            security.AddAccessRule(new FileSystemAccessRule(
                identity,
                rights,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow));

        internal static IEnumerable<SecurityIdentifier> PrivilegedIdentities()
        {
            // Only the service account writing the artefact plus SYSTEM and
            // BUILTIN\Administrators. Everything else - including authenticated interactive
            // users on the Monitor host - is denied by the absence of an inherited Users ACE.
            yield return WindowsIdentity.GetCurrent().User!;
            yield return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            yield return new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            foreach (var trustedMonitorSid in Dorc.Core.DorcProgramData.GetTrustedMonitorSids())
            {
                yield return trustedMonitorSid;
            }
        }
    }
}
