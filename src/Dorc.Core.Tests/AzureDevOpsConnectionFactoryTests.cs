using Dorc.AzureDevOps.Client;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.OAuth;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class AzureDevOpsConnectionFactoryTests
    {
        [TestMethod]
        public void CreateConnection_WithBearerToken_UsesOAuthCredentials()
        {
            using var connection = AzureDevOpsConnectionFactory.CreateConnection(
                "https://dev.azure.com/sefe",
                "test-bearer-token");

            Assert.AreEqual(new Uri("https://dev.azure.com/sefe"), connection.Uri);
            Assert.IsInstanceOfType(connection.Credentials.Federated, typeof(VssOAuthAccessTokenCredential));
        }

        [TestMethod]
        public void CreateConnection_WithoutBearerToken_UsesWindowsCredentials()
        {
            using var connection = AzureDevOpsConnectionFactory.CreateConnection(
                "https://tfs.example.local/tfs/DefaultCollection",
                bearerToken: null);

            Assert.AreEqual(new Uri("https://tfs.example.local/tfs/DefaultCollection"), connection.Uri);
            Assert.IsNull(connection.Credentials.Federated);
            Assert.IsInstanceOfType(connection.Credentials.Windows, typeof(WindowsCredential));
        }

        [TestMethod]
        public void CreateConnection_WithBlankUrl_ThrowsArgumentException()
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => AzureDevOpsConnectionFactory.CreateConnection("   ", "token"));
        }

        [TestMethod]
        public void CreateConnection_WithRelativeUrl_ThrowsArgumentException()
        {
            Assert.ThrowsExactly<ArgumentException>(
                () => AzureDevOpsConnectionFactory.CreateConnection("not-a-valid-uri", "token"));
        }
    }
}
