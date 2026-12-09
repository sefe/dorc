using System.Security.Claims;
using Dorc.Api.Interfaces;
using Dorc.Api.Security;
using Dorc.Core.Configuration;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class OAuthClaimsPrincipalReaderTests
    {
        [TestMethod]
        public void GetIdentifiersForUser_WhenAdOnlyBackendEnabled_UsesLoginRatherThanOid()
        {
            var groupReader = Substitute.For<IUserGroupReader>();
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(true);
            groupReader.GetIdentifiersForUser("jdoe").Returns(new List<string> { "S-1-5-21-1001", "S-1-5-21-2002" });

            var reader = new OAuthClaimsPrincipalReader(groupReader, config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("oid", "entra-oid-123"),
                new Claim("samAccountName", "jdoe")
            }, "Bearer"));

            var identifiers = reader.GetIdentifiersForUser(user);

            CollectionAssert.AreEqual(new[] { "S-1-5-21-1001", "S-1-5-21-2002", "jdoe" }, identifiers);
            groupReader.Received(1).GetIdentifiersForUser("jdoe");
            groupReader.DidNotReceive().GetIdentifiersForUser("entra-oid-123");
        }

        [TestMethod]
        public void GetIdentifiersForUser_WhenGraphBackendEnabled_UsesOid()
        {
            var groupReader = Substitute.For<IUserGroupReader>();
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(false);
            groupReader.GetIdentifiersForUser("entra-oid-123").Returns(new List<string> { "entra-oid-123", "group-oid-1" });

            var reader = new OAuthClaimsPrincipalReader(groupReader, config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("oid", "entra-oid-123"),
                new Claim("samAccountName", "jdoe")
            }, "Bearer"));

            var identifiers = reader.GetIdentifiersForUser(user);

            CollectionAssert.AreEqual(new[] { "entra-oid-123", "group-oid-1", "jdoe" }, identifiers);
            groupReader.Received(1).GetIdentifiersForUser("entra-oid-123");
        }

        [TestMethod]
        public void GetIdentifiersForUser_WhenM2MToken_ReturnsClientIdWithoutDirectoryLookup()
        {
            var groupReader = Substitute.For<IUserGroupReader>();
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(true);

            var reader = new OAuthClaimsPrincipalReader(groupReader, config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("m2m", "true"),
                new Claim("client_id", "service-client-42")
            }, "Bearer"));

            var identifiers = reader.GetIdentifiersForUser(user);

            CollectionAssert.AreEqual(new[] { "service-client-42" }, identifiers);
            groupReader.DidNotReceive().GetIdentifiersForUser(Arg.Any<string>());
        }

        [TestMethod]
        public void GetUserId_WhenAdSearcherAndAdSidsEnabled_ReturnsOnPremisesSid()
        {
            var groupReader = Substitute.For<IUserGroupReader>();
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(true);
            config.GetIsUseAdSidsForAccessControl().Returns(true);
            groupReader.FindByName("jdoe").Returns(new Dorc.ApiModel.DirectoryPrincipalApiModel
            {
                OnPremisesSid = "S-1-5-21-1001"
            });

            var reader = new OAuthClaimsPrincipalReader(groupReader, config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("oid", "entra-oid-123"),
                new Claim("samAccountName", "jdoe")
            }, "Bearer"));

            var userId = reader.GetUserId(user);

            Assert.AreEqual("S-1-5-21-1001", userId);
            groupReader.Received(1).FindByName("jdoe");
        }

        [TestMethod]
        public void GetIdentifiersForUser_WhenGraphBackendEnabledAndTokenHasNoOid_FallsBackToLogin()
        {
            var groupReader = Substitute.For<IUserGroupReader>();
            var config = Substitute.For<IConfigurationSettings>();
            config.GetIsUseAdAsSearcher().Returns(false);
            groupReader.GetIdentifiersForUser("jdoe@example.com").Returns(new List<string> { "entra-oid-123", "group-oid-1" });

            var reader = new OAuthClaimsPrincipalReader(groupReader, config);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("email", "jdoe@example.com")
            }, "Bearer"));

            var identifiers = reader.GetIdentifiersForUser(user);

            CollectionAssert.AreEqual(new[] { "entra-oid-123", "group-oid-1" }, identifiers);
            groupReader.Received(1).GetIdentifiersForUser("jdoe@example.com");
        }
    }
}
