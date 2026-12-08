using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class EntraDirectorySearchServiceTests
    {
        [TestMethod]
        public void FindUsers_ReturnsOnlyVerifiedOnPremIdentitiesWithSamAccountName()
        {
            var searcher = Substitute.For<IActiveDirectorySearcher>();
            searcher.Search("ali").Returns(new List<UserElementApiModel>
            {
                new() { DisplayName = "Alice Synced", Username = "alice.smith@contoso.com", SamAccountName = "asmith", IsGroup = false },
                new() { DisplayName = "Alice CloudOnly", Username = "alice.cloud@contoso.com", SamAccountName = null, IsGroup = false },
                new() { DisplayName = "Alice Guest", Username = "alice_ext#EXT#@contoso.onmicrosoft.com", SamAccountName = "", IsGroup = false },
                new() { DisplayName = "App Principal", Username = Guid.NewGuid().ToString(), SamAccountName = "sp", IsGroup = false },
                new() { DisplayName = "Synced Group", Username = "grp-ali", SamAccountName = "grp-ali", IsGroup = true }
            });

            var sut = new EntraDirectorySearchService(searcher);
            var users = sut.FindUsers("ali", "CORP");

            Assert.AreEqual(1, users.Count);
            Assert.AreEqual("Alice Synced", users[0].DisplayName);
            Assert.AreEqual(@"CORP\asmith", users[0].FullLogonName);
        }

        [TestMethod]
        public void FindGroups_ReturnsOnlyVerifiedOnPremGroupsWithSamAccountName()
        {
            var searcher = Substitute.For<IActiveDirectorySearcher>();
            searcher.Search("ops").Returns(new List<UserElementApiModel>
            {
                new() { DisplayName = "Ops Synced", Username = "ops-mail", SamAccountName = "GRP_OPS", IsGroup = true },
                new() { DisplayName = "Ops CloudOnly", Username = "ops-cloud-alias", SamAccountName = null, IsGroup = true },
                new() { DisplayName = "Ops User", Username = "opsuser@contoso.com", SamAccountName = "opsuser", IsGroup = false }
            });

            var sut = new EntraDirectorySearchService(searcher);
            var groups = sut.FindGroups("ops", "CORP");

            Assert.AreEqual(1, groups.Count);
            Assert.AreEqual("Ops Synced", groups[0].DisplayName);
            Assert.AreEqual(@"CORP\GRP_OPS", groups[0].FullLogonName);
        }
    }
}
