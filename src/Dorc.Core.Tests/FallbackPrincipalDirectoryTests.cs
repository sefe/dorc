using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dorc.Core.Tests
{
    [TestClass]
    public class FallbackPrincipalDirectoryTests
    {
        private sealed class StubDirectory : IPrincipalDirectory
        {
            public Exception? Throws { get; init; }
            public List<DirectoryPrincipalApiModel> SearchResult { get; init; } = new();
            public DirectoryPrincipalApiModel Principal { get; init; } = new();
            public List<string> Identifiers { get; init; } = new();
            public string? GroupId { get; init; }
            public int Calls { get; private set; }

            private T Answer<T>(T value)
            {
                Calls++;
                if (Throws != null) throw Throws;
                return value;
            }

            public List<DirectoryPrincipalApiModel> Search(string objectName) => Answer(SearchResult);
            public DirectoryPrincipalApiModel FindByName(string name) => Answer(Principal);
            public DirectoryPrincipalApiModel FindById(string id) => Answer(Principal);
            public List<string> GetIdentifiersForUser(string username) => Answer(Identifiers);
            public string? FindGroupIfMember(string userName, string groupName, string domainName)
                => Answer(GroupId);
        }

        private static FallbackPrincipalDirectory Build(StubDirectory primary, StubDirectory fallback)
            => new(primary, fallback, NullLogger<FallbackPrincipalDirectory>.Instance);

        [TestMethod]
        public void PrimarySuccess_DoesNotTouchFallback()
        {
            var primary = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "alice" } } };
            var fallback = new StubDirectory();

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
            var primary = new StubDirectory();
            var fallback = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "ghost" } } };

            var result = Build(primary, fallback).Search("ghost");

            Assert.AreEqual(0, result.Count);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryThrows_SearchFallsBack()
        {
            var primary = new StubDirectory { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "bob" } } };

            var users = Build(primary, fallback).Search("bob");

            Assert.AreEqual(1, users.Count);
            Assert.AreEqual("bob", users[0].Username);
            Assert.AreEqual(1, primary.Calls);
            Assert.AreEqual(1, fallback.Calls);
        }

        [TestMethod]
        public void FindByName_PrimaryThrows_DoesNotFallback_FailClosed()
        {
            var primary = new StubDirectory { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubDirectory { Principal = new DirectoryPrincipalApiModel { Username = "bob" } };

            Assert.ThrowsExactly<InvalidOperationException>(() => Build(primary, fallback).FindByName("bob"));
            Assert.AreEqual(1, primary.Calls);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void FindById_EntraGuid_PrimaryThrows_DoesNotFallback()
        {
            var primary = new StubDirectory { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubDirectory { Principal = new DirectoryPrincipalApiModel { Username = "bob" } };

            Assert.ThrowsExactly<InvalidOperationException>(() => Build(primary, fallback).FindById(Guid.NewGuid().ToString()));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void Search_UnauthorizedAccessException_PropagatesWithoutFallback()
        {
            var primary = new StubDirectory { Throws = new UnauthorizedAccessException("denied") };
            var fallback = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "bob" } } };

            Assert.ThrowsExactly<UnauthorizedAccessException>(() => Build(primary, fallback).Search("bob"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        [DataRow(401)]
        [DataRow(403)]
        public void Search_GraphPermissionError_PropagatesWithoutFallback(int statusCode)
        {
            var primary = new StubDirectory { Throws = new Microsoft.Kiota.Abstractions.ApiException("denied") { ResponseStatusCode = statusCode } };
            var fallback = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "bob" } } };

            Assert.ThrowsExactly<Microsoft.Kiota.Abstractions.ApiException>(() => Build(primary, fallback).Search("bob"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        [DataRow(401)]
        [DataRow(403)]
        public void FindGroupIfMember_WrappedGraphPermissionError_PropagatesWithoutFallback(int statusCode)
        {
            var wrapped = new System.Configuration.Provider.ProviderException(
                "Graph failure",
                new Microsoft.Kiota.Abstractions.ApiException("denied") { ResponseStatusCode = statusCode });
            var primary = new StubDirectory { Throws = wrapped };
            var fallback = new StubDirectory { GroupId = "S-1-5-21-1-2-3-513" };

            Assert.ThrowsExactly<System.Configuration.Provider.ProviderException>(
                () => Build(primary, fallback).FindGroupIfMember("u", "g", "d"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void ArgumentException_PropagatesWithoutFallback()
        {
            var primary = new StubDirectory { Throws = new ArgumentException("not found") };
            var fallback = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "bob" } } };

            Assert.ThrowsExactly<ArgumentException>(() => Build(primary, fallback).Search("bob"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void BothThrow_FallbackExceptionPropagates()
        {
            var primary = new StubDirectory { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubDirectory { Throws = new ArgumentException("no such user") };

            Assert.ThrowsExactly<ArgumentException>(
                () => Build(primary, fallback).FindById("S-1-5-21-1-2-3-500"));
        }

        [TestMethod]
        public void GroupMembership_NullFromPrimary_IsNotMembership_NoFallback()
        {
            var primary = new StubDirectory { GroupId = null };
            var fallback = new StubDirectory { GroupId = "S-1-5-21-1-2-3-513" };

            var groupId = Build(primary, fallback).FindGroupIfMember("u", "g", "d");

            Assert.IsNull(groupId);
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void IdentifiersForUser_PrimaryThrows_DoesNotFallback_FailClosed()
        {
            var primary = new StubDirectory { Throws = new InvalidOperationException("graph down") };
            var fallback = new StubDirectory { Identifiers = new List<string> { "S-1-5-21-1-2-3-1104" } };

            Assert.ThrowsExactly<InvalidOperationException>(() => Build(primary, fallback).GetIdentifiersForUser("alice"));
            Assert.AreEqual(0, fallback.Calls);
        }

        [TestMethod]
        public void PrimaryThrowsAuthenticationFailedException_RawOrWrapped_NoFallback()
        {
            var authEx = new Azure.Identity.AuthenticationFailedException("invalid client secret");
            var wrapped = new System.Configuration.Provider.ProviderException("Graph auth failed", authEx);

            var primaryRaw = new StubDirectory { Throws = authEx };
            var fallbackRaw = new StubDirectory { SearchResult = new List<DirectoryPrincipalApiModel> { new() { Username = "bob" } } };
            Assert.ThrowsExactly<Azure.Identity.AuthenticationFailedException>(
                () => Build(primaryRaw, fallbackRaw).Search("bob"));
            Assert.AreEqual(0, fallbackRaw.Calls);

            var primaryWrapped = new StubDirectory { Throws = wrapped };
            var fallbackWrapped = new StubDirectory { GroupId = "S-1-5-21-1-2-3-513" };
            Assert.ThrowsExactly<System.Configuration.Provider.ProviderException>(
                () => Build(primaryWrapped, fallbackWrapped).FindGroupIfMember("alice", "admins", "DOMAIN"));
            Assert.AreEqual(0, fallbackWrapped.Calls);
        }
    }
}
