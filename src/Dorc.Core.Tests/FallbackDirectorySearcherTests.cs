using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class FallbackDirectorySearcherTests
    {
        private sealed class StubSearcher : IActiveDirectorySearcher
        {
            public Exception? Throws { get; init; }
            public List<UserElementApiModel> SearchResult { get; init; } = new();
            public UserElementApiModel UserData { get; init; } = new();
            public List<string> Sids { get; init; } = new();
            public string? GroupSid { get; init; }
            public int Calls { get; private set; }

            private T Answer<T>(T value)
            {
                Calls++;
                if (Throws != null) throw Throws;
                return value;
            }

            public List<UserElementApiModel> Search(string objectName) => Answer(SearchResult);
            public UserElementApiModel GetUserData(string name) => Answer(UserData);
            public UserElementApiModel GetUserDataById(string id) => Answer(UserData);
            public List<string> GetSidsForUser(string username) => Answer(Sids);
            public string? GetGroupSidIfUserIsMemberRecursive(string userName, string groupName, string domainName)
                => Answer(GroupSid);
        }

        private static FallbackDirectorySearcher Build(StubSearcher primary, StubSearcher fallback)
            => new(primary, fallback, NullLogger<FallbackDirectorySearcher>.Instance);

        [TestMethod]
        public void PrimarySuccess_DoesNotTouchFallback()
        {
            var primary = new StubSearcher { SearchResult = new List<UserElementApiModel> { new() { Username = "alice" } } };
            var fallback = new StubSearcher();

            var result = Build(primary, fallback).Search("alice");

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("alice", result[0].Username);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryEmptyAnswer_IsARealAnswer_NoFallback()
        {
            // Graph saying "nobody matches" must not be second-guessed via AD, or the two
            // directories could disagree depending on transient Graph health.
            var primary = new StubSearcher();
            var fallback = new StubSearcher { SearchResult = new List<UserElementApiModel> { new() { Username = "ghost" } } };

            var result = Build(primary, fallback).Search("ghost");

            Assert.AreEqual(0, result.Count);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryThrows_FallbackAnswers()
        {
            var primary = new StubSearcher { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubSearcher { SearchResult = new List<UserElementApiModel> { new() { Username = "bob" } } };

            var users = Build(primary, fallback).Search("bob");

            Assert.AreEqual(1, users.Count);
            Assert.AreEqual("bob", users[0].Username);
            Assert.AreEqual(1, primary.Calls);
            Assert.AreEqual(1, fallback.Calls);
        }

        [TestMethod]
        public void GetUserData_PrimaryThrows_FailsClosedWithoutFallback()
        {
            var primary = new StubSearcher { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubSearcher { UserData = new UserElementApiModel { Username = "alice.admin" } };

            Assert.ThrowsExactly<InvalidOperationException>(
                () => Build(primary, fallback).GetUserData("alice"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryThrowsArgumentException_IsADefinitiveAnswer_NoFallback()
        {
            // The searcher contract throws ArgumentException for "not found" and for
            // guard-rejected input. Neither is an availability failure: falling back would
            // let who-exists vary with Graph health and replay guard-rejected input
            // against the LDAP path.
            var primary = new StubSearcher { Throws = new ArgumentException("no such user") };
            var fallback = new StubSearcher { UserData = new UserElementApiModel { Username = "ghost" } };

            Assert.ThrowsExactly<ArgumentException>(
                () => Build(primary, fallback).GetUserData("ghost"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void BothThrow_FallbackExceptionPropagates()
        {
            var primary = new StubSearcher { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubSearcher { Throws = new ArgumentException("no such user") };

            Assert.ThrowsExactly<ArgumentException>(
                () => Build(primary, fallback).GetUserDataById("S-1-5-21-1-2-3-500"));
        }

        [TestMethod]
        public void GroupMembership_NullFromPrimary_IsNotMembership_NoFallback()
        {
            var primary = new StubSearcher { GroupSid = null };
            var fallback = new StubSearcher { GroupSid = "S-1-5-21-1-2-3-513" };

            var sid = Build(primary, fallback).GetGroupSidIfUserIsMemberRecursive("u", "g", "d");

            Assert.IsNull(sid);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void SidsForUser_PrimaryThrows_FailsClosedWithoutFallback()
        {
            // Membership expansion must fail closed during a Graph outage: on-prem AD omits
            // Entra cloud-group identifiers, so falling back would drop cloud-group denies
            // while legacy SID allows still matched.
            var primary = new StubSearcher { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubSearcher { Sids = new List<string> { "S-1-5-21-1-2-3-1104" } };

            Assert.ThrowsExactly<InvalidOperationException>(
                () => Build(primary, fallback).GetSidsForUser("alice"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryThrowsUnauthorizedAccessException_NoFallback()
        {
            var primary = new StubSearcher { Throws = new UnauthorizedAccessException("forbidden") };
            var fallback = new StubSearcher { UserData = new UserElementApiModel { Username = "bob" } };

            Assert.ThrowsExactly<UnauthorizedAccessException>(
                () => Build(primary, fallback).GetUserData("bob"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        [DataRow(401)]
        [DataRow(403)]
        public void PrimaryThrowsGraphPermissionApiException_RawOrWrapped_NoFallback(int statusCode)
        {
            var apiEx = new Microsoft.Kiota.Abstractions.ApiException("denied") { ResponseStatusCode = statusCode };
            var wrapped = new System.Configuration.Provider.ProviderException("Insufficient permissions", apiEx);

            var primaryRaw = new StubSearcher { Throws = apiEx };
            var fallbackRaw = new StubSearcher { UserData = new UserElementApiModel { Username = "bob" } };
            Assert.ThrowsExactly<Microsoft.Kiota.Abstractions.ApiException>(
                () => Build(primaryRaw, fallbackRaw).GetUserData("bob"));
            Assert.AreEqual(0, fallbackRaw.Calls);

            var primaryWrapped = new StubSearcher { Throws = wrapped };
            var fallbackWrapped = new StubSearcher { GroupSid = "S-1-5-21-1-2-3-513" };
            Assert.ThrowsExactly<System.Configuration.Provider.ProviderException>(
                () => Build(primaryWrapped, fallbackWrapped).GetGroupSidIfUserIsMemberRecursive("alice", "admins", "DOMAIN"));
            Assert.AreEqual(0, fallbackWrapped.Calls);
        }

        [TestMethod]
        public void PrimaryThrowsAuthenticationFailedException_RawOrWrapped_NoFallback()
        {
            var authEx = new Azure.Identity.AuthenticationFailedException("invalid client secret");
            var wrapped = new System.Configuration.Provider.ProviderException("Graph auth failed", authEx);

            var primaryRaw = new StubSearcher { Throws = authEx };
            var fallbackRaw = new StubSearcher { SearchResult = new List<UserElementApiModel> { new() { Username = "bob" } } };
            Assert.ThrowsExactly<Azure.Identity.AuthenticationFailedException>(
                () => Build(primaryRaw, fallbackRaw).Search("bob"));
            Assert.AreEqual(0, fallbackRaw.Calls);

            var primaryWrapped = new StubSearcher { Throws = wrapped };
            var fallbackWrapped = new StubSearcher { GroupSid = "S-1-5-21-1-2-3-513" };
            Assert.ThrowsExactly<System.Configuration.Provider.ProviderException>(
                () => Build(primaryWrapped, fallbackWrapped).GetGroupSidIfUserIsMemberRecursive("alice", "admins", "DOMAIN"));
            Assert.AreEqual(0, fallbackWrapped.Calls);
        }

        [TestMethod]
        public void EntraGuidInput_PrimaryThrows_SkipsAdFallback()
        {
            var primary = new StubSearcher { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubSearcher
            {
                UserData = new UserElementApiModel { Username = "should-not-run" },
                Sids = new List<string> { "S-1-5-21-1-2-3-1104" }
            };
            var entraOid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

            Assert.ThrowsExactly<InvalidOperationException>(
                () => Build(primary, fallback).GetUserDataById(entraOid));
            Assert.ThrowsExactly<InvalidOperationException>(
                () => Build(primary, fallback).GetSidsForUser(entraOid));
            Assert.AreEqual(0, fallback.Calls);
        }
    }
}
