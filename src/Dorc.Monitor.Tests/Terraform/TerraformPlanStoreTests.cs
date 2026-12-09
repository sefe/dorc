using Dorc.Monitor.Security;
using Dorc.Monitor.Terraform;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Dorc.Monitor.Tests.Terraform
{
    [TestClass]
    public class TerraformPlanStoreTests
    {
        private string _scratchBase = null!;
        private string _planRoot = null!;

        [TestInitialize]
        public void Setup()
        {
            _scratchBase = Path.Join(
                AppContext.BaseDirectory,
                "dorc-tfplan-store-tests-" + Guid.NewGuid().ToString("N"));
            _planRoot = Path.Join(_scratchBase, "terraform-plans");
            Directory.CreateDirectory(_planRoot);
        }

        [TestCleanup]
        public void Cleanup()
        {
            TerraformPlanLifetimeTests.RemoveScratchTreeSafely(_scratchBase);
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void SweepConfinesUnexpiredLegacyFlatTfplanFileToHostPrincipalsWhileKeepingItReadableUntilExpiry()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var legacyPlanPath = Path.Join(_planRoot, "7701.tfplan");
            const string legacyPlanPayload = "legacy-pre-upgrade-tfplan-binary-content";
            File.WriteAllText(legacyPlanPath, legacyPlanPayload, Encoding.UTF8);

            var currentUserSid = WindowsIdentity.GetCurrent().User!;
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var builtinUsersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var authenticatedUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            var ownerRightsSid = new SecurityIdentifier("S-1-3-4");

            // Simulate a pre-upgrade flat <resultId>.tfplan file carrying permissive Users / Authenticated Users read access.
            var permissiveFileSecurity = new FileSecurity();
            permissiveFileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var privilegedSid in new[] { currentUserSid, systemSid, adminsSid })
            {
                permissiveFileSecurity.AddAccessRule(new FileSystemAccessRule(
                    privilegedSid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.None,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            permissiveFileSecurity.AddAccessRule(new FileSystemAccessRule(
                builtinUsersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            permissiveFileSecurity.AddAccessRule(new FileSystemAccessRule(
                authenticatedUsersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            new FileInfo(legacyPlanPath).SetAccessControl(permissiveFileSecurity);

            var recentTimestamp = DateTime.UtcNow.AddDays(-2);
            File.SetLastWriteTimeUtc(legacyPlanPath, recentTimestamp);

            var preSweepRules = GetFileRules(legacyPlanPath);
            Assert.IsTrue(preSweepRules.Any(r => builtinUsersSid.Equals(r.IdentityReference)));
            Assert.IsTrue(preSweepRules.Any(r => authenticatedUsersSid.Equals(r.IdentityReference)));

            using (var active = TerraformPlanStore.Reserve(NullLogger.Instance, _planRoot, 7702))
            {
                Assert.IsTrue(
                    File.Exists(legacyPlanPath),
                    "Unexpired legacy flat .tfplan file must be retained until OrphanedPlanRetention elapses.");

                var confinedAcl = new FileInfo(legacyPlanPath).GetAccessControl();
                Assert.IsTrue(confinedAcl.AreAccessRulesProtected, "Retained legacy flat .tfplan must receive a protected DACL on the first sweep.");

                var postSweepRules = GetFileRules(legacyPlanPath);
                Assert.IsFalse(postSweepRules.Any(r => r.IsInherited), "Retained legacy flat .tfplan must carry zero inherited rules.");
                Assert.IsFalse(postSweepRules.Any(r => builtinUsersSid.Equals(r.IdentityReference)), "BUILTIN\\Users read access must be stripped on the first sweep.");
                Assert.IsFalse(postSweepRules.Any(r => authenticatedUsersSid.Equals(r.IdentityReference)), "Authenticated Users read access must be stripped on the first sweep.");
                Assert.IsFalse(postSweepRules.Any(r => everyoneSid.Equals(r.IdentityReference)), "Everyone access must not be present.");

                foreach (var expectedHostSid in new[] { currentUserSid, systemSid, adminsSid })
                {
                    var hostRule = postSweepRules.Single(r => expectedHostSid.Equals(r.IdentityReference));
                    Assert.AreEqual(AccessControlType.Allow, hostRule.AccessControlType);
                    Assert.AreEqual(FileSystemRights.FullControl, hostRule.FileSystemRights);
                }

                var ownerRule = postSweepRules.Single(r => ownerRightsSid.Equals(r.IdentityReference));
                Assert.AreEqual(
                    FileSystemRights.ReadPermissions,
                    ownerRule.FileSystemRights & ~FileSystemRights.Synchronize);
                Assert.AreEqual(
                    (FileSystemRights)0,
                    ownerRule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.ChangePermissions));

                // Host/store remains able to read the confined legacy flat .tfplan file before expiry.
                Assert.AreEqual(legacyPlanPayload, File.ReadAllText(legacyPlanPath, Encoding.UTF8));
                using (var stream = new FileStream(legacyPlanPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    Assert.AreEqual(legacyPlanPayload, reader.ReadToEnd());
                }

                active.Expire();
            }

            // Once the legacy flat .tfplan file ages past OrphanedPlanRetention, the sweep deletes it.
            File.SetLastWriteTimeUtc(
                legacyPlanPath,
                DateTime.UtcNow - TerraformPlanStore.OrphanedPlanRetention - TimeSpan.FromHours(1));

            using (var secondSweep = TerraformPlanStore.Reserve(NullLogger.Instance, _planRoot, 7703))
            {
                Assert.IsFalse(
                    File.Exists(legacyPlanPath),
                    "Expired legacy flat .tfplan file must be deleted once past OrphanedPlanRetention.");
                secondSweep.Expire();
            }
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void SweepRefusesToRewriteDaclOnUnexpiredHardLinkOrReparseEntriesInPlanRoot()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var builtinUsersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

            var externalFile = Path.Join(_scratchBase, "external-target.tfplan");
            File.WriteAllText(externalFile, "external-file-content");
            var externalFileAcl = new FileInfo(externalFile).GetAccessControl();
            externalFileAcl.AddAccessRule(new FileSystemAccessRule(
                builtinUsersSid,
                FileSystemRights.Read,
                InheritanceFlags.None,
                PropagationFlags.None,
                AccessControlType.Allow));
            new FileInfo(externalFile).SetAccessControl(externalFileAcl);

            var externalDir = Path.Join(_scratchBase, "external-dir");
            Directory.CreateDirectory(externalDir);
            var externalDirFile = Path.Join(externalDir, "secret.txt");
            File.WriteAllText(externalDirFile, "external-dir-content");

            // Plant both a multi-link hard link and a directory junction directly inside _planRoot younger than cutoff.
            var plantedHardLink = Path.Join(_planRoot, "7704.tfplan");
            TerraformPlanLifetimeTests.CreateHardLink(plantedHardLink, externalFile);

            var plantedJunction = Path.Join(_planRoot, "7705.tfplan");
            TerraformPlanLifetimeTests.CreateDirectoryLink(plantedJunction, externalDir);

            using (var active = TerraformPlanStore.Reserve(NullLogger.Instance, _planRoot, 7706))
            {
                var postSweepExternalFileAcl = new FileInfo(externalFile).GetAccessControl();
                Assert.IsFalse(
                    postSweepExternalFileAcl.AreAccessRulesProtected,
                    "Sweep must refuse to rewrite or protect DACL on a multi-link hard link's external target.");
                Assert.IsTrue(
                    GetFileRules(externalFile).Any(r => builtinUsersSid.Equals(r.IdentityReference)),
                    "External hard-link target must keep its original Users ACE.");
                Assert.AreEqual("external-file-content", File.ReadAllText(externalFile));
                Assert.AreEqual("external-dir-content", File.ReadAllText(externalDirFile));

                active.Expire();
            }
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void EnsureProgramDataRoot_LegacyV2Subtree_RecursivelyConfinesAndRetainsByNewestDescendant()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows NTFS ACL test.");
            }

            var fakeProgramData = Path.Join(_scratchBase, "progdata-legacy");
            var legacyRoot = Path.Join(fakeProgramData, "terraform-plans-v2");
            var oldParent = Path.Join(legacyRoot, "42");
            var nestedDispatch = Path.Join(oldParent, "dispatch-1");
            Directory.CreateDirectory(nestedDispatch);

            var nestedFile = Path.Join(nestedDispatch, "42.tfplan");
            File.WriteAllText(nestedFile, "recent-plan");

            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var looseDirAcl = new DirectoryInfo(nestedDispatch).GetAccessControl();
            looseDirAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            looseDirAcl.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            looseDirAcl.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(nestedDispatch).SetAccessControl(looseDirAcl);

            var looseFileAcl = new FileInfo(nestedFile).GetAccessControl();
            looseFileAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            looseFileAcl.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            looseFileAcl.AddAccessRule(new FileSystemAccessRule(
                usersSid,
                FileSystemRights.Read,
                AccessControlType.Allow));
            new FileInfo(nestedFile).SetAccessControl(looseFileAcl);

            // Make the top child directory look expired, while the nested file is fresh.
            Directory.SetLastWriteTimeUtc(oldParent, DateTime.UtcNow - TimeSpan.FromDays(30));

            RestrictedDirectory.EnsureProgramDataRoot(fakeProgramData);

            Assert.IsTrue(File.Exists(nestedFile), "Legacy subtree with fresh nested file must not be expired.");
            Assert.IsFalse(
                GetFileRules(nestedFile).Any(r => usersSid.Equals(r.IdentityReference)),
                "Nested legacy file must have non-privileged reader ACE revoked.");
            var nestedDirRules = new DirectoryInfo(nestedDispatch)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            Assert.IsFalse(
                nestedDirRules.Any(r => usersSid.Equals(r.IdentityReference)),
                "Nested legacy directory must have non-privileged reader ACE revoked.");
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void EnsureProgramDataRoot_LegacyV2RetainedDirectory_PreservesTimestampAndExpiresOnLaterSweep()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows NTFS ACL test.");
            }

            var fakeProgramData = Path.Join(_scratchBase, "progdata-legacy-preserve-ts");
            var legacyRoot = Path.Join(fakeProgramData, "terraform-plans-v2");
            var retainedDir = Path.Join(legacyRoot, "service-no-lock");
            Directory.CreateDirectory(retainedDir);

            var artefact = Path.Join(retainedDir, "plan.tfplan");
            File.WriteAllText(artefact, "retained");
            var fiveDaysAgo = DateTime.UtcNow - TimeSpan.FromDays(5);
            File.SetLastWriteTimeUtc(artefact, fiveDaysAgo);
            Directory.SetLastWriteTimeUtc(retainedDir, fiveDaysAgo);

            // First sweep: retained (< 7 days), and temporary lock must not refresh retainedDir's LastWriteTimeUtc.
            RestrictedDirectory.EnsureProgramDataRoot(fakeProgramData);

            Assert.IsTrue(Directory.Exists(retainedDir), "5-day-old legacy directory must be retained.");
            Assert.IsTrue(
                Math.Abs((Directory.GetLastWriteTimeUtc(retainedDir) - fiveDaysAgo).TotalSeconds) < 5,
                "Temporary legacy lock lifecycle must preserve directory LastWriteTimeUtc.");

            // Age the artefact past retention and re-sweep: must expire and be removed cleanly.
            var tenDaysAgo = DateTime.UtcNow - TimeSpan.FromDays(10);
            File.SetLastWriteTimeUtc(artefact, tenDaysAgo);
            RestrictedDirectory.EnsureProgramDataRoot(fakeProgramData);

            Assert.IsFalse(Directory.Exists(retainedDir), "Legacy directory whose artefacts aged past 7 days must expire.");
        }

        [TestMethod]
        [SupportedOSPlatform("windows")]
        public void AdmitRunner_GrantsScopedNonInheritingTraverseOnSharedRoot_AndRevokesWhenAllDispatchesFinish()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows NTFS ACL test.");
            }

            var planRoot = Path.Join(_scratchBase, "terraform-plans-traverse");
            var runnerSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var runnerAccount = runnerSid.Translate(typeof(NTAccount)).Value;

            var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            using var store1 = TerraformPlanStore.Reserve(logger, planRoot, 101);
            using var store2 = TerraformPlanStore.Reserve(logger, planRoot, 102);

            store1.AdmitRunner(runnerAccount);
            store2.AdmitRunner(runnerAccount);

            var rootRulesDuringRun = new DirectoryInfo(planRoot)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(r => runnerSid.Equals(r.IdentityReference))
                .ToList();

            Assert.HasCount(1, rootRulesDuringRun, "Shared root must grant a single scoped Traverse ACE for the active runner.");
            Assert.AreEqual(AccessControlType.Allow, rootRulesDuringRun[0].AccessControlType);
            Assert.AreEqual(InheritanceFlags.None, rootRulesDuringRun[0].InheritanceFlags, "Root Traverse ACE must not inherit to sibling dispatch directories.");
            Assert.AreEqual(FileSystemRights.Traverse, rootRulesDuringRun[0].FileSystemRights & ~FileSystemRights.Synchronize, "Root ACE must grant Traverse only (no ListDirectory or Modify).");

            // Revoking the first dispatch while the second is still active must preserve Traverse on the root.
            store1.RevokeRunner();
            var rootRulesAfterFirstRevoke = new DirectoryInfo(planRoot)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(r => runnerSid.Equals(r.IdentityReference))
                .ToList();
            Assert.HasCount(1, rootRulesAfterFirstRevoke, "Shared root must retain Traverse ACE while a concurrent dispatch for the same runner is active.");

            // Revoking the final dispatch must remove the runner's Traverse ACE from the shared root.
            store2.RevokeRunner();
            var rootRulesAfterAllRevoked = new DirectoryInfo(planRoot)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(r => runnerSid.Equals(r.IdentityReference))
                .ToList();
            Assert.IsEmpty(rootRulesAfterAllRevoked, "Shared root Traverse ACE must be revoked once all dispatches for that runner finish.");
        }

        [SupportedOSPlatform("windows")]
        private static List<FileSystemAccessRule> GetFileRules(string filePath) =>
            new FileInfo(filePath)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
    }
}
