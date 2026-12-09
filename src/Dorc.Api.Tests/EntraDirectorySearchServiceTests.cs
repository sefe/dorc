using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Configuration;
using Dorc.Core.Interfaces;
using Lamar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class EntraDirectorySearchServiceTests
    {
        [TestMethod]
        public void FindUsers_ReturnsOnlyVerifiedOnPremIdentitiesInRequestedDomain()
        {
            var searcher = Substitute.For<IActiveDirectorySearcher>();
            searcher.Search("ali").Returns(new List<UserElementApiModel>
            {
                new() { DisplayName = "Alice Corp", Username = "alice.smith@corp.example.com", SamAccountName = "asmith", OnPremisesDomainName = "corp.example.com", IsGroup = false },
                new() { DisplayName = "Alice OtherDomain", Username = "alice.other@other.example.com", SamAccountName = "asmith", OnPremisesDomainName = "other.example.com", IsGroup = false },
                new() { DisplayName = "Alice MissingDomain", Username = "alice.nodom@contoso.com", SamAccountName = "anodom", OnPremisesDomainName = null, IsGroup = false },
                new() { DisplayName = "Alice CloudOnly", Username = "alice.cloud@contoso.com", SamAccountName = null, OnPremisesDomainName = "corp.example.com", IsGroup = false },
                new() { DisplayName = "Alice Guest", Username = "alice_ext#EXT#@contoso.onmicrosoft.com", SamAccountName = "", OnPremisesDomainName = "corp.example.com", IsGroup = false },
                new() { DisplayName = "App Principal", Username = Guid.NewGuid().ToString(), SamAccountName = "sp", OnPremisesDomainName = "corp.example.com", IsGroup = false },
                new() { DisplayName = "Synced Group", Username = "grp-ali", SamAccountName = "grp-ali", OnPremisesDomainName = "corp.example.com", IsGroup = true }
            });

            var sut = new EntraDirectorySearchService(searcher);
            var users = sut.FindUsers("ali", "CORP");

            Assert.AreEqual(1, users.Count);
            Assert.AreEqual("Alice Corp", users[0].DisplayName);
            Assert.AreEqual(@"CORP\asmith", users[0].FullLogonName);
        }

        [TestMethod]
        public void FindGroups_ReturnsOnlyVerifiedOnPremGroupsInRequestedDomain()
        {
            var searcher = Substitute.For<IActiveDirectorySearcher>();
            searcher.Search("ops").Returns(new List<UserElementApiModel>
            {
                new() { DisplayName = "Ops Corp", Username = "ops-mail", SamAccountName = "GRP_OPS", OnPremisesDomainName = "corp.example.com", IsGroup = true },
                new() { DisplayName = "Ops OtherDomain", Username = "ops-other", SamAccountName = "GRP_OPS", OnPremisesDomainName = "other.example.com", IsGroup = true },
                new() { DisplayName = "Ops MissingDomain", Username = "ops-nodom", SamAccountName = "GRP_NODOM", OnPremisesDomainName = null, IsGroup = true },
                new() { DisplayName = "Ops CloudOnly", Username = "ops-cloud-alias", SamAccountName = null, OnPremisesDomainName = "corp.example.com", IsGroup = true },
                new() { DisplayName = "Ops User", Username = "opsuser@contoso.com", SamAccountName = "opsuser", OnPremisesDomainName = "corp.example.com", IsGroup = false }
            });

            var sut = new EntraDirectorySearchService(searcher);
            var groups = sut.FindGroups("ops", "CORP");

            Assert.AreEqual(1, groups.Count);
            Assert.AreEqual("Ops Corp", groups[0].DisplayName);
            Assert.AreEqual(@"CORP\GRP_OPS", groups[0].FullLogonName);
        }

        [TestMethod]
        public void CreateEntraUserResolver_UsesAzureEntraSearcher_EvenWhenIsUseAdAsSearcherIsTrue()
        {
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(true);
            var ctx = Substitute.For<IServiceContext>();
            ctx.GetInstance<IConfigurationSettings>().Returns(config);
            ctx.GetInstance<ILoggerFactory>().Returns(NullLoggerFactory.Instance);

            var resolver = ApiRegistry.CreateEntraUserResolver(ctx);

            Assert.IsInstanceOfType<AzureEntraSearcher>(resolver);
        }
    }
}
