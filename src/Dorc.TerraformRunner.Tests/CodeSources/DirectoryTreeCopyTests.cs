using Dorc.TerraformRunner.CodeSources;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Dorc.TerraformRunner.Tests.CodeSources
{
    [TestClass]
    public class DirectoryTreeCopyTests
    {
        [TestMethod]
        public void RejectReparsePointsInPathAncestors_AllowsNormalDirectoryAndMissingLeaf()
        {
            var root = Path.Combine(Path.GetTempPath(), "dorc-dtc-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var nested = Path.Combine(root, "sub", "missing");
                Directory.CreateDirectory(Path.Combine(root, "sub"));

                DirectoryTreeCopy.RejectReparsePointsInPathAncestors(Path.Combine(root, "sub"));
                DirectoryTreeCopy.RejectReparsePointsInPathAncestors(nested);
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }

        [TestMethod]
        public void RejectReparsePointsInPathAncestors_ThrowsWhenAncestorIsJunction()
        {
            var root = Path.Combine(Path.GetTempPath(), "dorc-dtc-reparse-" + Guid.NewGuid().ToString("N"));
            var target = Path.Combine(root, "target");
            var link = Path.Combine(root, "link");
            Directory.CreateDirectory(target);
            try
            {
                try
                {
                    Directory.CreateSymbolicLink(link, target);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Fall back to a Windows NTFS junction (requires no SeCreateSymbolicLinkPrivilege).
                    if (!OperatingSystem.IsWindows())
                    {
                        Assert.Inconclusive("Cannot create symbolic link in this environment.");
                    }

                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    proc!.WaitForExit();
                    Assert.AreEqual(0, proc.ExitCode, "Failed to create NTFS junction for test.");
                }

                var childUnderLink = Path.Combine(link, "sub", "main.tf");
                Assert.ThrowsExactly<InvalidOperationException>(() =>
                    DirectoryTreeCopy.RejectReparsePointsInPathAncestors(childUnderLink));
            }
            finally
            {
                if (Directory.Exists(link))
                {
                    Directory.Delete(link, recursive: false);
                }
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }
}
