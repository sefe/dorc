using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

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
        /// <summary>
        /// Applies the restriction to <paramref name="path"/>, creating it if it is not there.
        ///
        /// The DACL is re-applied on every call rather than only at creation. A directory that
        /// an administrator deleted and re-created by hand, or restored from a backup, is back
        /// to inheriting %ProgramData%'s permissions, and every artefact written into it
        /// afterwards would inherit them too.
        /// </summary>
        public static DirectoryInfo Ensure(string path, params IdentityReference[] additionalModifyIdentities)
        {
            RejectReparsePointsInHierarchy(path);

            var security = BuildSecurity(additionalModifyIdentities);

            if (!Directory.Exists(path))
            {
                // FileSystemAclExtensions: creates the directory with the supplied DACL
                // atomically, so it never exists with the ACL it would have inherited.
                return security.CreateDirectory(path);
            }

            VerifyTrustedOwner(path);
            var existing = new DirectoryInfo(path);
            existing.SetAccessControl(security);
            return existing;
        }

        internal static void VerifyTrustedOwner(string path)
        {
            var owner = new DirectoryInfo(path)
                .GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier));

            if (owner is null || !PrivilegedIdentities().Contains(owner))
            {
                throw new InvalidOperationException(
                    $"Refusing to use directory '{path}' because its owner '{owner}' is not a trusted privileged account.");
            }
        }

        private static readonly object SharedRootAclLock = new();
        private const FileSystemRights TraverseOnlyRights = FileSystemRights.Traverse | FileSystemRights.Synchronize;

        /// <summary>
        /// Ensures a shared parent directory has a protected DACL for privileged accounts plus
        /// non-inheriting traverse-only access for <paramref name="additionalTraverseIdentity"/>
        /// (without list/read access), preserving existing non-inheriting traverse-only ACEs so
        /// concurrent Runner accounts can reach their own isolated child directories even without
        /// SeChangeNotifyPrivilege.
        /// </summary>
        public static DirectoryInfo EnsureSharedRootWithTraverse(
            string path,
            IdentityReference? additionalTraverseIdentity)
        {
            lock (SharedRootAclLock)
            {
                RejectReparsePointsInHierarchy(path);

                var traverseIdentities = new HashSet<IdentityReference>();

                if (Directory.Exists(path))
                {
                    VerifyTrustedOwner(path);
                    var existingRules = new DirectoryInfo(path)
                        .GetAccessControl()
                        .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                        .Cast<FileSystemAccessRule>();

                    foreach (var rule in existingRules)
                    {
                        if (rule.AccessControlType == AccessControlType.Allow
                            && rule.InheritanceFlags == InheritanceFlags.None
                            && (rule.FileSystemRights & ~TraverseOnlyRights) == 0
                            && (rule.FileSystemRights & FileSystemRights.Traverse) == FileSystemRights.Traverse)
                        {
                            traverseIdentities.Add(rule.IdentityReference);
                        }
                    }
                }

                if (additionalTraverseIdentity is not null)
                {
                    traverseIdentities.Add(additionalTraverseIdentity);
                }

                var security = BuildSecurity([]);
                var privileged = PrivilegedIdentities().ToHashSet();

                foreach (var identity in traverseIdentities)
                {
                    if (privileged.Contains(identity))
                    {
                        continue;
                    }

                    security.AddAccessRule(new FileSystemAccessRule(
                        identity,
                        TraverseOnlyRights,
                        InheritanceFlags.None,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                }

                if (!Directory.Exists(path))
                {
                    // Provision the staging parent with a trusted protected DACL if it does not
                    // already exist, or verify its owner if it does, so unprivileged accounts
                    // cannot pre-create instance roots with untrusted ownership.
                    var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    var parentPath = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(parentPath))
                    {
                        if (!Directory.Exists(parentPath))
                        {
                            BuildSecurity([]).CreateDirectory(parentPath);
                        }
                        else
                        {
                            VerifyTrustedOwner(parentPath);
                        }
                    }

                    return security.CreateDirectory(path);
                }

                var existing = new DirectoryInfo(path);
                existing.SetAccessControl(security);
                return existing;
            }
        }

        /// <summary>
        /// Atomically admits <paramref name="additionalIdentity"/> for non-inheriting traverse on
        /// <paramref name="sharedRoot"/> and creates/restricts <paramref name="childPath"/> beneath
        /// it under <see cref="SharedRootAclLock"/> so concurrent traverse reconciliation never
        /// strips a grant before its child directory exists.
        /// </summary>
        public static DirectoryInfo EnsureIsolatedChild(
            string sharedRoot,
            string childPath,
            IdentityReference? additionalIdentity)
        {
            lock (SharedRootAclLock)
            {
                EnsureSharedRootWithTraverse(sharedRoot, additionalIdentity);
                return Ensure(
                    childPath,
                    additionalIdentity is null ? [] : [additionalIdentity]);
            }
        }

        /// <summary>
        /// Rebuilds the protected DACL on <paramref name="path"/> so that non-inheriting
        /// traverse-only grants exist solely for non-privileged accounts referenced by at least
        /// one currently active child staging directory. Call after removing a staging directory
        /// and on Monitor startup to prevent retired Runner accounts from accumulating in the
        /// Windows ACL.
        ///
        /// When <paramref name="isActiveDirectory"/> is supplied (for example on Monitor startup),
        /// any non-reparse child staging directory it reports as inactive is removed — or, if
        /// locked, quarantined to privileged accounts only — before rebuilding the root's traverse
        /// permissions, without touching live dispatches.
        /// </summary>
        public static void ReconcileSharedRootTraverseAccess(
            string path,
            Func<string, bool>? isActiveDirectory = null,
            Action<string, bool, Exception>? onAbandonedDirectoryFailure = null)
        {
            lock (SharedRootAclLock)
            {
                if (!Directory.Exists(path))
                {
                    return;
                }

                RejectReparsePointsInHierarchy(path);
                VerifyTrustedOwner(path);

                var privileged = PrivilegedIdentities().ToHashSet();
                var activeIdentities = new HashSet<IdentityReference>();

                foreach (var childPath in Directory.EnumerateDirectories(path))
                {
                    try
                    {
                        var childInfo = new DirectoryInfo(childPath);
                        if (!childInfo.Exists || (childInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if (isActiveDirectory is not null && !isActiveDirectory(childPath))
                        {
                            RemoveOrQuarantineAbandonedDirectory(childInfo, onAbandonedDirectoryFailure);
                            continue;
                        }

                        var childRules = childInfo
                            .GetAccessControl()
                            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                            .Cast<FileSystemAccessRule>();

                        foreach (var rule in childRules)
                        {
                            if (rule.AccessControlType == AccessControlType.Allow
                                && !privileged.Contains(rule.IdentityReference))
                            {
                                activeIdentities.Add(rule.IdentityReference);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
                    {
                        // Child disappeared concurrently or cannot be inspected; skip.
                    }
                }

                var security = BuildSecurity([]);
                foreach (var identity in activeIdentities)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        identity,
                        TraverseOnlyRights,
                        InheritanceFlags.None,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                }

                new DirectoryInfo(path).SetAccessControl(security);
            }
        }

        internal static void RemoveOrQuarantineAbandonedDirectory(
            DirectoryInfo childInfo,
            Action<string, bool, Exception>? onFailure)
        {
            var quarantined = false;
            try
            {
                // Strip non-privileged Runner accounts from the directory and all non-reparse
                // contents first so even if recursive deletion is partially blocked by an open
                // handle, leftover files with explicit/protected ACLs are also quarantined.
                quarantined = TryRevokeNonPrivilegedAccessRecursively(childInfo);
                childInfo.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException)
            {
                // Already removed concurrently.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Re-verify that every remaining entry under childInfo has its DACL restricted
                // before reporting successful quarantine.
                if (quarantined && childInfo.Exists)
                {
                    quarantined = TryRevokeNonPrivilegedAccessRecursively(childInfo);
                }

                onFailure?.Invoke(childInfo.FullName, quarantined, ex);
            }
        }

        private static bool TryRevokeNonPrivilegedAccessRecursively(DirectoryInfo rootDir)
        {
            if (!rootDir.Exists)
            {
                return true;
            }

            if ((rootDir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            var allRestricted = true;
            var dirSecurity = BuildSecurity([]);
            var fileSecurity = BuildRestrictedFileSecurity();

            try
            {
                rootDir.SetAccessControl(dirSecurity);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                allRestricted = false;
            }

            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = current.EnumerateFileSystemInfos();
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    allRestricted = false;
                    continue;
                }

                foreach (var entry in entries)
                {
                    try
                    {
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            allRestricted = false;
                            continue;
                        }

                        if (entry is DirectoryInfo subDir)
                        {
                            subDir.SetAccessControl(dirSecurity);
                            stack.Push(subDir);
                        }
                        else if (entry is FileInfo file)
                        {
                            if (!TryQuarantineConfinedFile(rootDir.FullName, file.FullName, fileSecurity))
                            {
                                allRestricted = false;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // Entry disappeared concurrently.
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        allRestricted = false;
                    }
                }
            }

            return allRestricted;
        }

        private static FileSecurity BuildRestrictedFileSecurity()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (var identity in PrivilegedIdentities())
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }

            // Restrict OWNER RIGHTS (S-1-3-4) to ReadPermissions so a non-privileged Runner
            // that owns a leftover file cannot rewrite its own ACL back open.
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier("S-1-3-4"),
                FileSystemRights.ReadPermissions,
                AccessControlType.Allow));

            return security;
        }

        private static void RejectReparsePointsInHierarchy(string path)
        {
            var fullPath = Path.GetFullPath(path);
            var current = fullPath;

            while (!string.IsNullOrEmpty(current))
            {
                if (Directory.Exists(current) || File.Exists(current))
                {
                    var attributes = File.GetAttributes(current);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to apply restricted directory permissions to reparse point path '{current}'.");
                    }
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent;
            }
        }

        public static DirectorySecurity BuildSecurity(IEnumerable<IdentityReference> additionalModifyIdentities)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            foreach (var identity in PrivilegedIdentities())
            {
                Grant(security, identity, FileSystemRights.FullControl);
            }

            foreach (var identity in additionalModifyIdentities)
            {
                // Modify, not FullControl: a deployment principal has to create, read and
                // replace its own artefacts, but it has no reason to be able to rewrite the
                // directory's ACL and re-open it to the host.
                Grant(security, identity, FileSystemRights.Modify | FileSystemRights.Synchronize);
            }

            return security;
        }

        private static void Grant(DirectorySecurity security, IdentityReference identity, FileSystemRights rights) =>
            security.AddAccessRule(new FileSystemAccessRule(
                identity,
                rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

        private static IEnumerable<IdentityReference> PrivilegedIdentities()
        {
            // Only the service account writing the artefact plus SYSTEM and
            // BUILTIN\Administrators. Everything else - including authenticated interactive
            // users on the Monitor host - is denied by the absence of an inherited Users ACE.
            yield return WindowsIdentity.GetCurrent().User!;
            yield return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            yield return new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        }

        private const uint READ_CONTROL = 0x00020000;
        private const uint WRITE_DAC = 0x00040000;
        private const uint FILE_READ_ATTRIBUTES = 0x00000080;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        private const uint SE_FILE_OBJECT = 1;
        private const uint DACL_SECURITY_INFORMATION = 0x00000004;
        private const uint PROTECTED_DACL_SECURITY_INFORMATION = 0x80000000;
        private const uint FILE_NAME_NORMALIZED = 0x0;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            char[] lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorDacl(
            IntPtr pSecurityDescriptor,
            out bool lpbDaclPresent,
            out IntPtr pDacl,
            out bool lpbDaclDefaulted);

        [DllImport("advapi32.dll", SetLastError = false)]
        private static extern uint SetSecurityInfo(
            SafeFileHandle handle,
            uint ObjectType,
            uint SecurityInfo,
            IntPtr psidOwner,
            IntPtr psidGroup,
            IntPtr pDacl,
            IntPtr pSacl);

        /// <summary>
        /// Rewrites the DACL on <paramref name="filePath"/> exclusively through a verified
        /// <see cref="SafeFileHandle"/> opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c>,
        /// skipping the change if the file is a reparse point, has multiple hard links
        /// (<c>nNumberOfLinks &gt; 1</c>), or its resolved final path is not confined beneath
        /// <paramref name="rootFullPath"/>.
        /// </summary>
        internal static bool TryQuarantineConfinedFile(
            string rootFullPath,
            string filePath,
            FileSecurity fileSecurity)
        {
            using var handle = CreateFileW(
                filePath,
                READ_CONTROL | WRITE_DAC | FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var info))
            {
                return false;
            }

            if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 || info.nNumberOfLinks != 1)
            {
                return false;
            }

            var finalPath = TryGetFinalNormalizedPath(handle);
            if (string.IsNullOrEmpty(finalPath))
            {
                return false;
            }

            var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootFullPath));
            var rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;
            if (!finalPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var sdBytes = fileSecurity.GetSecurityDescriptorBinaryForm();
            var pinned = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
            try
            {
                var sdPtr = pinned.AddrOfPinnedObject();
                if (!GetSecurityDescriptorDacl(sdPtr, out var daclPresent, out var daclPtr, out _)
                    || !daclPresent)
                {
                    return false;
                }

                uint result = SetSecurityInfo(
                    handle,
                    SE_FILE_OBJECT,
                    DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    daclPtr,
                    IntPtr.Zero);

                return result == 0;
            }
            finally
            {
                pinned.Free();
            }
        }

        private static string? TryGetFinalNormalizedPath(SafeFileHandle handle)
        {
            uint required = GetFinalPathNameByHandleW(handle, [], 0, FILE_NAME_NORMALIZED);
            if (required == 0)
            {
                return null;
            }

            var buffer = new char[required];
            uint written = GetFinalPathNameByHandleW(handle, buffer, required, FILE_NAME_NORMALIZED);
            if (written == 0 || written >= required)
            {
                return null;
            }

            var raw = new string(buffer, 0, (int)written);
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + raw[@"\\?\UNC\".Length..];
            }

            if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return raw[@"\\?\".Length..];
            }

            return raw;
        }
    }
}
