using System.Xml.Linq;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class WixInstallerJsonTransformsTests
    {
        private static readonly XNamespace WixNs = "http://wixtoolset.org/schemas/v4/wxs";
        private static readonly XNamespace IisNs = "http://wixtoolset.org/schemas/v4/wxs/iis";
        private static readonly XNamespace JsonNs = "http://schemas.hegsie.com/wix/JsonExtension";

        private static string GetRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !Directory.Exists(Path.Join(dir.FullName, "src", "Setup.Dorc.Api")))
            {
                dir = dir.Parent;
            }
            Assert.IsNotNull(dir, "Could not locate repository root containing src\\Setup.Dorc.Api");
            return dir.FullName;
        }

        private static string JoinUnderRoot(string root, params string[] relativeSegments)
        {
            foreach (var segment in relativeSegments)
            {
                Assert.IsFalse(Path.IsPathRooted(segment), $"Path segment '{segment}' must be relative.");
            }
            return Path.Join(new[] { root }.Concat(relativeSegments).ToArray());
        }

        [TestMethod]
        public void RequestApiWxs_ProdAndNonProd_HaveSymmetricJsonTransformsAndProdUserAccount()
        {
            var path = JoinUnderRoot(GetRepoRoot(), "src", "Setup.Dorc.Api", "RequestApi.wxs");
            var doc = XDocument.Load(path);

            var prodPool = doc.Descendants(IisNs + "WebAppPool")
                .Single(e => (string?)e.Attribute("Id") == "DeployApiPoolProd");
            Assert.AreEqual("ApiUserProd", (string?)prodPool.Attribute("User"),
                "DeployApiPoolProd must reference ApiUserProd so Prod does not fail with duplicate IIS user.");

            var nonProdComponent = doc.Descendants(WixNs + "Component")
                .Single(e => (string?)e.Attribute("Id") == "RequestApiComponent");
            var prodComponent = doc.Descendants(WixNs + "Component")
                .Single(e => (string?)e.Attribute("Id") == "RequestApiComponentProd");

            var nonProdElementPaths = nonProdComponent.Descendants(JsonNs + "JsonFile")
                .Select(e => (string?)e.Attribute("ElementPath"))
                .OrderBy(p => p)
                .ToList();
            var prodElementPaths = prodComponent.Descendants(JsonNs + "JsonFile")
                .Select(e => (string?)e.Attribute("ElementPath"))
                .OrderBy(p => p)
                .ToList();

            CollectionAssert.AreEqual(nonProdElementPaths, prodElementPaths,
                "RequestApiComponentProd must have the exact same JsonFile ElementPath transforms as RequestApiComponent.");
        }

        [TestMethod]
        public void DOrcWebWxs_ProdAppPool_ReferencesDOrcWebServiceUserProd()
        {
            var path = JoinUnderRoot(GetRepoRoot(), "src", "Setup.Dorc.Web", "Web", "Orchestrator", "DOrcWeb.wxs");
            var doc = XDocument.Load(path);

            var prodPool = doc.Descendants(IisNs + "WebAppPool")
                .Single(e => (string?)e.Attribute("Id") == "DOrcWebAppPoolProd");
            Assert.AreEqual("DOrcWebServiceUserProd", (string?)prodPool.Attribute("User"),
                "DOrcWebAppPoolProd must reference DOrcWebServiceUserProd.");
        }

        [TestMethod]
        [DataRow("Request.wxs")]
        [DataRow("PropertyValueCreation.wxs")]
        [DataRow("PostRestoreEndur.wxs")]
        [DataRow("DeployCopyEnvBuild.wxs")]
        public void CliToolsWxs_StampAllFourDorcApiOAuthProperties(string wxsFileName)
        {
            var path = JoinUnderRoot(GetRepoRoot(), "src", "Setup.Dorc.Cli", wxsFileName);
            var doc = XDocument.Load(path);

            var elementPaths = doc.Descendants(JsonNs + "JsonFile")
                .Select(e => (string?)e.Attribute("ElementPath"))
                .ToHashSet();

            CollectionAssert.IsSubsetOf(
                new[] { "$.DorcApi.BaseUrl", "$.DorcApi.ClientId", "$.DorcApi.ClientSecret", "$.DorcApi.Scope" },
                elementPaths.ToList(),
                $"{wxsFileName} must stamp BaseUrl, ClientId, ClientSecret, and Scope.");
        }

        [TestMethod]
        public void SetupAcceptanceProductWxs_StampsDorcApiSettings()
        {
            var path = JoinUnderRoot(GetRepoRoot(), "src", "Setup.Acceptance", "Product.wxs");
            var doc = XDocument.Load(path);

            var directoryNames = doc.Descendants(WixNs + "Directory")
                .Select(e => (string?)e.Attribute("Name"))
                .ToList();
            CollectionAssert.AreEqual(
                new[] { "DOrc", "Testing" },
                directoryNames,
                "Setup.Acceptance Product.wxs must install directly under ProgramFiles64Folder\\DOrc\\Testing.");

            var elementPaths = doc.Descendants(JsonNs + "JsonFile")
                .Select(e => (string?)e.Attribute("ElementPath"))
                .ToHashSet();

            CollectionAssert.IsSubsetOf(
                new[] { "$.DorcApi.BaseUrl", "$.DorcApi.ClientId", "$.DorcApi.ClientSecret", "$.DorcApi.Scope" },
                elementPaths.ToList(),
                "Setup.Acceptance Product.wxs must stamp $.DorcApi.* settings into appsettings.test.json.");
        }

        [TestMethod]
        public void SetupDorcWxs_JsonFileIds_AreGloballyUniqueAcrossAllFragments()
        {
            var srcRoot = JoinUnderRoot(GetRepoRoot(), "src");
            var wxsFiles = Directory.GetDirectories(srcRoot, "Setup.Dorc.*")
                .SelectMany(dir => Directory.GetFiles(dir, "*.wxs", SearchOption.AllDirectories))
                .ToArray();

            var allIds = new List<(string Id, string File)>();
            foreach (var wxsFile in wxsFiles)
            {
                var doc = XDocument.Load(wxsFile);
                foreach (var id in doc.Descendants(JsonNs + "JsonFile")
                    .Select(jsonFile => (string?)jsonFile.Attribute("Id"))
                    .Where(id => !string.IsNullOrWhiteSpace(id)))
                {
                    allIds.Add((id!, Path.GetRelativePath(srcRoot, wxsFile)));
                }
            }

            var duplicates = allIds
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => $"{g.Key} ({string.Join(", ", g.Select(x => x.File))})")
                .ToList();

            Assert.AreEqual(0, duplicates.Count,
                $"Duplicate JsonFile IDs cause WiX WIX0091 compile errors: {string.Join("; ", duplicates)}");
        }
    }
}
