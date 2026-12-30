using System.Security.Claims;
using Dorc.Api.Security;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class OAuthTokenAuthorizationTests
    {
        [TestMethod]
        public void NormalizeEntraRoles_MirrorsRolesClaimToRoleClaim()
        {
            var identity = new ClaimsIdentity(
                new[] { new Claim("roles", "Admin"), new Claim("roles", "PowerUser") },
                authenticationType: "Bearer",
                nameType: "name",
                roleType: "role");
            var principal = new ClaimsPrincipal(identity);

            OAuthTokenAuthorization.NormalizeEntraRoles(principal);

            Assert.IsTrue(principal.IsInRole("Admin"));
            Assert.IsTrue(principal.IsInRole("PowerUser"));
            Assert.AreEqual(1, identity.FindAll("role").Count(c => c.Value == "Admin"));
        }

        [TestMethod]
        public void NormalizeEntraRoles_DoesNotDuplicateExistingRoleClaim()
        {
            var identity = new ClaimsIdentity(
                new[] { new Claim("roles", "Admin"), new Claim("role", "Admin") },
                authenticationType: "Bearer",
                nameType: "name",
                roleType: "role");
            var principal = new ClaimsPrincipal(identity);

            OAuthTokenAuthorization.NormalizeEntraRoles(principal);

            Assert.AreEqual(1, identity.FindAll("role").Count(c => c.Value == "Admin"));
        }

        [TestMethod]
        public void NormalizeEntraRoles_NullPrincipal_IsNoOp()
        {
            OAuthTokenAuthorization.NormalizeEntraRoles(null);
        }

        [TestMethod]
        public void HasRequiredScope_ScpClaim_SatisfiesConfiguredScope()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("scp", "user_impersonation dorc-api-np.pub") },
                "Bearer"));

            Assert.IsTrue(OAuthTokenAuthorization.HasRequiredScope(user, "dorc-api-np.pub"));
        }

        [TestMethod]
        public void HasRequiredScope_ScopeClaim_SatisfiesConfiguredScope()
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("scope", "dorc-api-np.pub") },
                "Bearer"));

            Assert.IsTrue(OAuthTokenAuthorization.HasRequiredScope(user, "dorc-api-np.pub"));
        }

        [TestMethod]
        public void HasRequiredScope_MissingOrWrongScope_ReturnsFalse()
        {
            var missingScopeUser = new ClaimsPrincipal(new ClaimsIdentity(Array.Empty<Claim>(), "Bearer"));
            var wrongScopeUser = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim("scp", "dorc-api-np.pub.extra other.scope") },
                "Bearer"));

            Assert.IsFalse(OAuthTokenAuthorization.HasRequiredScope(missingScopeUser, "dorc-api-np.pub"));
            Assert.IsFalse(OAuthTokenAuthorization.HasRequiredScope(wrongScopeUser, "dorc-api-np.pub"));
            Assert.IsFalse(OAuthTokenAuthorization.HasRequiredScope(wrongScopeUser, ""));
        }
    }
}
