using System.Security.Claims;
using Dorc.Api.Interfaces;
using Dorc.Api.Security;
using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class ClaimsPrincipalReaderFactoryTests
    {
        private IConfigurationSettings _config = null!;
        private IHttpContextAccessor _httpContextAccessor = null!;
        private IUserGroupReader _userGroupReader = null!;
        private ClaimsPrincipalReaderFactory _factory = null!;

        [TestInitialize]
        public void Setup()
        {
            _config = Substitute.For<IConfigurationSettings>();
            _httpContextAccessor = Substitute.For<IHttpContextAccessor>();
            _userGroupReader = Substitute.For<IUserGroupReader>();
            _factory = new ClaimsPrincipalReaderFactory(_config, _httpContextAccessor, _userGroupReader);
        }

        [TestMethod]
        public void GetUserId_WhenUseAdSidsEnabled_UsesLoginClaimRatherThanDisplayName()
        {
            _config.GetIsUseAdSidsForAccessControl().Returns(true);
            _userGroupReader.GetUserData("jdoe").Returns(new UserElementApiModel { Sid = "S-1-5-21-1001" });

            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("name", "Jöhn Döe"),
                new Claim("samAccountName", "jdoe"),
                new Claim("oid", "oid-123")
            }, "Bearer", "name", "role"));

            var userId = _factory.GetUserId(user);

            Assert.AreEqual("S-1-5-21-1001", userId);
            _userGroupReader.Received(1).GetUserData("jdoe");
            _userGroupReader.DidNotReceive().GetUserData("Jöhn Döe");
        }

        [TestMethod]
        public void GetUserId_And_GetSidsForUser_WhenUseAdSidsEnabled_AndOnlyOidPresent_FallBackToOAuthOid()
        {
            _config.GetIsUseAdSidsForAccessControl().Returns(true);
            _userGroupReader.GetSidsForUser("oid-only-456").Returns(new List<string> { "oid-only-456", "group-1" });

            var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim("name", "Display Only"),
                new Claim("oid", "oid-only-456")
            }, "Bearer", "name", "role"));

            var userId = _factory.GetUserId(user);
            var sids = _factory.GetSidsForUser(user);

            Assert.AreEqual("oid-only-456", userId);
            CollectionAssert.AreEqual(new[] { "oid-only-456", "group-1" }, sids);
            _userGroupReader.DidNotReceive().GetUserData(Arg.Any<string>());
            _userGroupReader.DidNotReceive().GetSidsForUser(string.Empty);
        }
    }
}
