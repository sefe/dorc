using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Monitor.Pipes;
using Dorc.Monitor.Security;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Dorc.Monitor.Tests
{
    /// <summary>
    /// Every local artefact of a deployment - the script group bundle, the Terraform working
    /// directory, and the Terraform plan staged beside it - is derived from resolved
    /// deployment properties, and every one of them was created under %ProgramData% with an
    /// inherited ACL that admits any authenticated user on the host.
    ///
    /// These cover the directory restriction itself, and the plan directory that had been left
    /// out of it: the plan file embeds the variable values the configuration was rendered with,
    /// and the rendering beside it spells them out in clear.
    /// </summary>
    [TestClass]
    [SupportedOSPlatform("windows")]
    public class DeploymentArtefactDirectoryTests
    {
        private string _scratch = null!;

        [TestInitialize]
        public void Setup()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("Windows ACLs are the subject of these tests.");
            }

            // Under the test output rather than the machine's temp directory, so a failed run
            // leaves its evidence with the run that produced it.
            _scratch = Path.Join(AppContext.BaseDirectory, "artefact-acl-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_scratch);
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (_scratch is not null)
            {
                TerraformPlanStorage.ReleaseRootLocks(_scratch);

                if (Directory.Exists(_scratch))
                {
                    Directory.Delete(_scratch, recursive: true);
                }
            }
        }

        private static AuthorizationRuleCollection RulesOf(string path) =>
            new DirectoryInfo(path)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));

        private static bool IsProtected(string path) =>
            new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected;

        private static IEnumerable<FileSystemAccessRule> RulesFor(string path, SecurityIdentifier sid) =>
            RulesOf(path).Cast<FileSystemAccessRule>().Where(rule => rule.IdentityReference.Equals(sid));

        private static SecurityIdentifier Everyone => new(WellKnownSidType.WorldSid, null);

        private static SecurityIdentifier CurrentUser => WindowsIdentity.GetCurrent().User!;

        private static string CurrentAccountName => WindowsIdentity.GetCurrent().Name;

        [TestMethod]
        public void ARestrictedDirectoryInheritsNothingFromProgramData()
        {
            var path = Path.Join(_scratch, "created");

            RestrictedDirectory.Ensure(path);

            Assert.IsTrue(Directory.Exists(path));
            Assert.IsTrue(IsProtected(path), "The DACL must be protected, or %ProgramData%'s Users ACE is inherited.");
            Assert.IsFalse(RulesOf(path).Cast<FileSystemAccessRule>().Any(rule => rule.IsInherited));
            Assert.IsEmpty(RulesFor(path, Everyone));
        }

        /// <summary>
        /// The artefacts are what actually has to be unreadable; the directory is only the
        /// means. Without inheritable ACEs a file created inside it carries no restriction of
        /// its own.
        /// </summary>
        [TestMethod]
        public void TheRestrictionIsInheritedByTheArtefactsWrittenIntoIt()
        {
            var path = Path.Join(_scratch, "inheritable");

            RestrictedDirectory.Ensure(path);

            var writer = RulesFor(path, CurrentUser).Single();
            Assert.AreEqual(
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                writer.InheritanceFlags);
            Assert.AreEqual(FileSystemRights.FullControl, writer.FileSystemRights & FileSystemRights.FullControl);

            var artefact = Path.Join(path, "artefact.json");
            File.WriteAllText(artefact, "{}");

            var artefactRules = new FileInfo(artefact)
                .GetAccessControl()
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();
            Assert.IsEmpty(artefactRules.Where(rule => rule.IdentityReference.Equals(Everyone)));
            Assert.IsNotEmpty(artefactRules.Where(rule => rule.IdentityReference.Equals(CurrentUser)));
        }

        /// <summary>
        /// A directory an administrator deleted and re-created by hand is back to inheriting
        /// %ProgramData%. Applying the restriction only at creation would leave every artefact
        /// written afterwards readable by the host.
        /// </summary>
        [TestMethod]
        public void AnExistingDirectoryIsRestrictedAgainRatherThanLeftAsFound()
        {
            var path = Path.Join(_scratch, "loosened");
            Directory.CreateDirectory(path);

            var loosened = new DirectoryInfo(path).GetAccessControl();
            loosened.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            loosened.AddAccessRule(new FileSystemAccessRule(
                Everyone,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(loosened);
            Assert.IsNotEmpty(RulesFor(path, Everyone), "The test has not reproduced the exposure it is about.");

            RestrictedDirectory.Ensure(path);

            Assert.IsTrue(IsProtected(path));
            Assert.IsEmpty(RulesFor(path, Everyone));
        }

        /// <summary>
        /// The Runner writes the plan as the deployment account, so that account has to be
        /// admitted - but only far enough to write its artefacts, not far enough to re-open the
        /// directory to the host by rewriting the ACL.
        /// </summary>
        [TestMethod]
        public void AnAdmittedDeploymentAccountGetsModifyAndNotOwnershipOfTheAcl()
        {
            var path = Path.Join(_scratch, "admitted");
            var deploymentAccount = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);

            RestrictedDirectory.Ensure(path, deploymentAccount);

            var granted = RulesFor(path, deploymentAccount).Single();
            Assert.AreEqual(FileSystemRights.Modify, granted.FileSystemRights & FileSystemRights.Modify);
            Assert.AreNotEqual(
                FileSystemRights.ChangePermissions,
                granted.FileSystemRights & FileSystemRights.ChangePermissions);
            Assert.AreNotEqual(
                FileSystemRights.TakeOwnership,
                granted.FileSystemRights & FileSystemRights.TakeOwnership);
        }

        [TestMethod]
        public void ThePlanDirectoryIsRestrictedAndAdmitsTheAccountThatWritesThePlan()
        {
            var planDirectory = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                42,
                new ScriptGroupReaderIdentity(domain: null, CurrentAccountName),
                Substitute.For<ILogger>());

            var planStorageRoot = Path.Join(_scratch, TerraformPlanStorage.DirectoryName);
            Assert.AreEqual(planStorageRoot, Path.GetDirectoryName(planDirectory));
            StringAssert.StartsWith(Path.GetFileName(planDirectory), "42-");
            Assert.IsTrue(IsProtected(planStorageRoot));
            Assert.IsEmpty(RulesFor(planStorageRoot, Everyone));
            Assert.IsTrue(IsProtected(planDirectory));
            Assert.IsEmpty(RulesFor(planDirectory, Everyone));
            Assert.IsNotEmpty(RulesFor(planDirectory, CurrentUser));
        }

        [TestMethod]
        public void RepeatedDispatchesForSameResultCreateDistinctRestrictedDirectories()
        {
            var firstSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var secondSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var firstAccount = ((NTAccount)firstSid.Translate(typeof(NTAccount))).Value;
            var secondAccount = ((NTAccount)secondSid.Translate(typeof(NTAccount))).Value;

            var planDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                77,
                new ScriptGroupReaderIdentity(domain: null, firstAccount),
                Substitute.For<ILogger>());

            var applyDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                77,
                new ScriptGroupReaderIdentity(domain: null, secondAccount),
                Substitute.For<ILogger>());

            Assert.AreNotEqual(planDir, applyDir);
            Assert.IsNotEmpty(RulesFor(planDir, firstSid));
            Assert.IsEmpty(RulesFor(planDir, secondSid));
            Assert.IsNotEmpty(RulesFor(applyDir, secondSid));
            Assert.IsEmpty(RulesFor(applyDir, firstSid));
        }

        [TestMethod]
        public void CleanupResultDirectoryRemovesRetiredTraverseGrantWhilePreservingActiveSibling()
        {
            var firstSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var secondSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var firstAccount = ((NTAccount)firstSid.Translate(typeof(NTAccount))).Value;
            var secondAccount = ((NTAccount)secondSid.Translate(typeof(NTAccount))).Value;
            var logger = Substitute.For<ILogger>();

            var firstDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                201,
                new ScriptGroupReaderIdentity(domain: null, firstAccount),
                logger);

            var secondDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                202,
                new ScriptGroupReaderIdentity(domain: null, secondAccount),
                logger);

            var planStorageRoot = Path.Join(_scratch, TerraformPlanStorage.DirectoryName);
            Assert.IsNotEmpty(RulesFor(planStorageRoot, firstSid));
            Assert.IsNotEmpty(RulesFor(planStorageRoot, secondSid));

            TerraformPlanStorage.CleanupResultDirectory(firstDir, _scratch, logger);

            Assert.IsFalse(Directory.Exists(firstDir));
            Assert.IsEmpty(RulesFor(planStorageRoot, firstSid));
            Assert.IsNotEmpty(RulesFor(planStorageRoot, secondSid));

            TerraformPlanStorage.CleanupResultDirectory(secondDir, _scratch, logger);

            Assert.IsFalse(Directory.Exists(secondDir));
            Assert.IsEmpty(RulesFor(planStorageRoot, secondSid));
        }

        [TestMethod]
        public void ReconcileSharedRootTraverseAccessRemovesStaleGrantsOnStartup()
        {
            var staleSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var activeSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var activeAccount = ((NTAccount)activeSid.Translate(typeof(NTAccount))).Value;
            var logger = Substitute.For<ILogger>();

            var activeDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                301,
                new ScriptGroupReaderIdentity(domain: null, activeAccount),
                logger);

            var planStorageRoot = Path.Join(_scratch, TerraformPlanStorage.DirectoryName);
            RestrictedDirectory.EnsureSharedRootWithTraverse(planStorageRoot, staleSid);
            Assert.IsNotEmpty(RulesFor(planStorageRoot, staleSid));

            TerraformPlanStorage.ReconcileSharedRootTraverseAccess(_scratch, logger);

            Assert.IsEmpty(RulesFor(planStorageRoot, staleSid));
            Assert.IsNotEmpty(RulesFor(planStorageRoot, activeSid));
            Assert.IsTrue(Directory.Exists(activeDir));
        }

        [TestMethod]
        public void InstanceScopedPlanStorageIsolatesCoHostedMonitorRoots()
        {
            var prodSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var nonProdSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var prodAccount = ((NTAccount)prodSid.Translate(typeof(NTAccount))).Value;
            var nonProdAccount = ((NTAccount)nonProdSid.Translate(typeof(NTAccount))).Value;
            var logger = Substitute.For<ILogger>();

            var prodDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                401,
                new ScriptGroupReaderIdentity(domain: null, prodAccount),
                logger,
                instanceScope: "DeploymentActionServiceProd");

            var nonProdDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                402,
                new ScriptGroupReaderIdentity(domain: null, nonProdAccount),
                logger,
                instanceScope: "DeploymentActionServiceNonProd");

            var prodRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "DeploymentActionServiceProd", isProduction: true);
            var nonProdRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "DeploymentActionServiceNonProd", isProduction: false);

            Assert.AreNotEqual(prodRoot, nonProdRoot);
            Assert.IsNotEmpty(RulesFor(prodRoot, prodSid));
            Assert.IsEmpty(RulesFor(prodRoot, nonProdSid));
            Assert.IsNotEmpty(RulesFor(nonProdRoot, nonProdSid));
            Assert.IsEmpty(RulesFor(nonProdRoot, prodSid));

            TerraformPlanStorage.ReconcileSharedRootTraverseAccess(_scratch, logger, "DeploymentActionServiceProd");
            Assert.IsNotEmpty(RulesFor(nonProdRoot, nonProdSid));
            Assert.IsTrue(Directory.Exists(prodDir));
            Assert.IsTrue(Directory.Exists(nonProdDir));

            TerraformPlanStorage.CleanupResultDirectory(prodDir, _scratch, logger, "DeploymentActionServiceProd");
            Assert.IsFalse(Directory.Exists(prodDir));
            Assert.IsEmpty(RulesFor(prodRoot, prodSid));
            Assert.IsNotEmpty(RulesFor(nonProdRoot, nonProdSid));
        }

        [TestMethod]
        public void ConcurrentPlanDispatchesIsolatePerResultDirectoriesWithoutOverwritingSiblingOrRootAcl()
        {
            var firstSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var secondSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var firstAccount = ((NTAccount)firstSid.Translate(typeof(NTAccount))).Value;
            var secondAccount = ((NTAccount)secondSid.Translate(typeof(NTAccount))).Value;

            var firstDirectory = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                101,
                new ScriptGroupReaderIdentity(domain: null, firstAccount),
                Substitute.For<ILogger>());

            var secondDirectory = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                102,
                new ScriptGroupReaderIdentity(domain: null, secondAccount),
                Substitute.For<ILogger>());

            var planStorageRoot = Path.Join(_scratch, TerraformPlanStorage.DirectoryName);
            foreach (var sid in new[] { firstSid, secondSid })
            {
                var rootRule = RulesFor(planStorageRoot, sid).Single();
                Assert.AreEqual(System.Security.AccessControl.AccessControlType.Allow, rootRule.AccessControlType);
                Assert.AreEqual(InheritanceFlags.None, rootRule.InheritanceFlags);
                Assert.AreEqual(FileSystemRights.Traverse, rootRule.FileSystemRights & FileSystemRights.Traverse);
                Assert.AreEqual((FileSystemRights)0, rootRule.FileSystemRights & (FileSystemRights.ListDirectory | FileSystemRights.ReadData | FileSystemRights.Write));
            }

            Assert.IsNotEmpty(RulesFor(firstDirectory, firstSid));
            Assert.IsEmpty(RulesFor(firstDirectory, secondSid));

            Assert.IsNotEmpty(RulesFor(secondDirectory, secondSid));
            Assert.IsEmpty(RulesFor(secondDirectory, firstSid));
        }

        /// <summary>
        /// The confinement is the directory ACL and it is applied regardless. Admitting the
        /// deployment account only ever WIDENS access, so a name the local authority cannot
        /// resolve - an unreachable domain controller, a host that is not joined - leaves the
        /// plan unwritable, which fails the deployment loudly, rather than leaving it readable.
        /// </summary>
        [TestMethod]
        public void APlanDirectoryIsStillRestrictedWhenTheDeploymentAccountCannotBeResolved()
        {
            var logger = Substitute.For<ILogger>();

            var planDirectory = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                42,
                new ScriptGroupReaderIdentity("NO-SUCH-DOMAIN", $"no-such-account-{Guid.NewGuid():N}"),
                logger);

            Assert.IsTrue(IsProtected(planDirectory));
            Assert.IsEmpty(RulesFor(planDirectory, Everyone));
        }

        [TestMethod]
        public void SharedRootGrantsNonInheritingTraverseOnlyAndPreservesConcurrentRunnerAccounts()
        {
            var sharedRoot = Path.Join(_scratch, "shared-plans");
            var accountA = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var accountB = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);

            RestrictedDirectory.EnsureSharedRootWithTraverse(sharedRoot, accountA);
            RestrictedDirectory.EnsureSharedRootWithTraverse(sharedRoot, accountB);

            Assert.IsTrue(IsProtected(sharedRoot));
            foreach (var account in new[] { accountA, accountB })
            {
                var rule = RulesFor(sharedRoot, account).Single();
                Assert.AreEqual(System.Security.AccessControl.AccessControlType.Allow, rule.AccessControlType);
                Assert.AreEqual(InheritanceFlags.None, rule.InheritanceFlags);
                Assert.AreEqual(FileSystemRights.Traverse, rule.FileSystemRights & FileSystemRights.Traverse);
                Assert.AreEqual((FileSystemRights)0, rule.FileSystemRights & (FileSystemRights.ListDirectory | FileSystemRights.ReadData | FileSystemRights.Write));
            }
        }

        /// <summary>
        /// A deployment account misconfigured to a broad group would publish every plan staged
        /// on the host to it.
        /// </summary>
        [TestMethod]
        public void APlanDirectoryRefusesADeploymentAccountThatNamesTheWholeHost()
        {
            var everyoneAccountName = ((NTAccount)Everyone.Translate(typeof(NTAccount))).Value;

            var planDirectory = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                42,
                new ScriptGroupReaderIdentity(domain: null, everyoneAccountName),
                Substitute.For<ILogger>());

            Assert.IsTrue(IsProtected(planDirectory));
            Assert.IsEmpty(RulesFor(planDirectory, Everyone));
        }

        [TestMethod]
        public void ResolveInstanceRootDistinguishesPunctuationVariantServiceNamesAndNormalizesCase()
        {
            var dotRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "DOrc.Prod", isProduction: true);
            var underscoreRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "DOrc_Prod", isProduction: true);
            var lowerDotRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "dorc.prod", isProduction: true);

            Assert.AreNotEqual(dotRoot, underscoreRoot);
            Assert.AreEqual(dotRoot, lowerDotRoot);
        }

        [TestMethod]
        public void FreshPlanStorageParentPreservesLegacyTerraformPlansDirectoryOnUpgrade()
        {
            var legacyDir = Path.Join(_scratch, "terraform-plans");
            Directory.CreateDirectory(legacyDir);
            var legacyPlan = Path.Join(legacyDir, "legacy.tfplan");
            File.WriteAllText(legacyPlan, "legacy-plan");

            var newDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                501,
                new ScriptGroupReaderIdentity(domain: null, CurrentAccountName),
                Substitute.For<ILogger>(),
                instanceScope: "DOrc.Prod");

            Assert.IsTrue(File.Exists(legacyPlan));
            StringAssert.Contains(newDir, TerraformPlanStorage.DirectoryName);
        }

        [TestMethod]
        public void RestrictedDirectoryRejectsReparsePointJunctions()
        {
            var targetDir = Path.Join(_scratch, "junction-target");
            var junctionDir = Path.Join(_scratch, "junction-link");
            Directory.CreateDirectory(targetDir);

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            })!;
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, "Expected mklink /J to create a test junction.");

            try
            {
                var childUnderJunction = Path.Join(junctionDir, "42-plan");
                Assert.ThrowsExactly<InvalidOperationException>(() => RestrictedDirectory.Ensure(junctionDir));
                Assert.ThrowsExactly<InvalidOperationException>(() => RestrictedDirectory.Ensure(childUnderJunction));
                Assert.ThrowsExactly<InvalidOperationException>(() => RestrictedDirectory.EnsureSharedRootWithTraverse(junctionDir, CurrentUser));
                Assert.ThrowsExactly<InvalidOperationException>(() => RestrictedDirectory.ReconcileSharedRootTraverseAccess(junctionDir));

                // Startup reconciliation must log and skip rather than aborting Monitor startup,
                // while EnsureRestricted remains fail-closed.
                var logger = Substitute.For<ILogger>();
                TerraformPlanStorage.ReconcileOnStartup(junctionDir, logger);
                TerraformPlanStorage.ReconcileSharedRootTraverseAccess(junctionDir, logger);
                Assert.ThrowsExactly<InvalidOperationException>(() => TerraformPlanStorage.EnsureRestricted(
                    junctionDir,
                    42,
                    new ScriptGroupReaderIdentity(domain: null, CurrentAccountName),
                    logger));
            }
            finally
            {
                if (Directory.Exists(junctionDir))
                {
                    Directory.Delete(junctionDir, recursive: false);
                }
            }
        }

        [TestMethod]
        public void ReconcileOnStartupRemovesAbandonedDirectoriesWhilePreservingLiveDispatches()
        {
            var abandonedSid = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
            var liveSid = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
            var liveAccount = ((NTAccount)liveSid.Translate(typeof(NTAccount))).Value;
            var logger = Substitute.For<ILogger>();

            var planStorageRoot = TerraformPlanStorage.ResolveInstanceRoot(_scratch, "DOrc.StartupTest", isProduction: false);
            var abandonedDir = Path.Join(planStorageRoot, "999-abandoned");
            RestrictedDirectory.EnsureIsolatedChild(planStorageRoot, abandonedDir, abandonedSid);
            File.WriteAllText(Path.Join(abandonedDir, "stale.tfplan"), "stale-plan");

            var liveDir = TerraformPlanStorage.EnsureRestricted(
                _scratch,
                998,
                new ScriptGroupReaderIdentity(domain: null, liveAccount),
                logger,
                instanceScope: "DOrc.StartupTest");

            try
            {
                Assert.IsTrue(Directory.Exists(abandonedDir));
                Assert.IsNotEmpty(RulesFor(planStorageRoot, abandonedSid));

                TerraformPlanStorage.ReconcileOnStartup(_scratch, logger, instanceScope: "DOrc.StartupTest");

                Assert.IsFalse(Directory.Exists(abandonedDir));
                Assert.IsEmpty(RulesFor(planStorageRoot, abandonedSid));
                Assert.IsTrue(Directory.Exists(liveDir));
                Assert.IsNotEmpty(RulesFor(planStorageRoot, liveSid));
            }
            finally
            {
                TerraformPlanStorage.CleanupResultDirectory(liveDir, _scratch, logger, instanceScope: "DOrc.StartupTest");
            }
        }
    }

    /// <summary>
    /// The bundle's file name is composed from HostInstanceId, which can be set from the
    /// environment, and it is not only written but DELETED. Nothing that reaches the writer
    /// today carries a separator - but the writer cannot check that its caller is trustworthy,
    /// only that the name it was given names one file in the directory it is meant to name it
    /// in.
    /// </summary>
    [TestClass]
    [SupportedOSPlatform("windows")]
    public class ScriptGroupBundleNameTests
    {
        private static ScriptGroupFileWriter NewWriter() =>
            new(Substitute.For<ILogger<ScriptGroupFileWriter>>());

        [TestMethod]
        [DataRow(@"..\..\Windows\System32\config\evil")]
        [DataRow("../../evil")]
        [DataRow(@"sub\DOrcMonitor-host-42")]
        [DataRow("sub/DOrcMonitor-host-42")]
        [DataRow(@"c:\Windows\Temp\DOrcMonitor-host-42")]
        [DataRow(@"\\other-host\share\DOrcMonitor-host-42")]
        [DataRow("..")]
        [DataRow("")]
        [DataRow("   ")]
        public void ABundleNameThatEscapesTheBundleDirectoryIsRefused(string pipeName)
        {
            Assert.ThrowsExactly<ArgumentException>(() => NewWriter().Start(
                pipeName,
                new ScriptGroup(),
                new ScriptGroupReaderIdentity("CORP", "svc-dorc"),
                CancellationToken.None));
        }

        /// <summary>
        /// Expire is called from a finally block on the deployment path. A name it refuses must
        /// leave the deployment's own outcome standing, not replace it with an argument
        /// failure raised while cleaning up.
        /// </summary>
        [TestMethod]
        public void ARefusedBundleNameDoesNotThrowOutOfExpiry()
        {
            NewWriter().Expire(@"..\..\evil");
        }
    }
}
