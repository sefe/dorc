using System.Security.Claims;
using Dorc.Api.Properties;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using NSubstitute;

namespace Dorc.Api.Tests
{
    [TestClass]
    public class VariablePreviewAuthorizerTests
    {
        [TestMethod]
        public void CanAccessEnvironmentForPreview_EvaluatesAllAuthorizationPaths()
        {
            var checker = Substitute.For<ISecurityPrivilegesChecker>();
            var authorizer = new VariablePreviewAuthorizer(checker);
            var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "Test"));

            Assert.IsFalse(authorizer.CanAccessEnvironmentForPreview(user, null));
            Assert.IsFalse(authorizer.CanAccessEnvironmentForPreview(user, new EnvironmentApiModel { EnvironmentName = "   " }));

            var env = new EnvironmentApiModel { EnvironmentName = "DEV-01", UserEditable = false, IsOwner = false };
            Assert.IsFalse(authorizer.CanAccessEnvironmentForPreview(user, env));

            env.UserEditable = true;
            Assert.IsTrue(authorizer.CanAccessEnvironmentForPreview(user, env));

            env.UserEditable = false;
            env.IsOwner = true;
            Assert.IsTrue(authorizer.CanAccessEnvironmentForPreview(user, env));

            env.IsOwner = false;
            checker.CanModifyEnvironment(user, "DEV-01").Returns(true);
            Assert.IsTrue(authorizer.CanAccessEnvironmentForPreview(user, env));

            checker.CanModifyEnvironment(user, "DEV-01").Returns(false);
            checker.IsEnvironmentOwnerOrAdmin(user, "DEV-01").Returns(true);
            Assert.IsTrue(authorizer.CanAccessEnvironmentForPreview(user, env));

            checker.IsEnvironmentOwnerOrAdmin(user, "DEV-01").Returns(false);
            checker.CanReadSecrets(user, "DEV-01").Returns(true);
            Assert.IsTrue(authorizer.CanAccessEnvironmentForPreview(user, env));
        }

        [TestMethod]
        public void TryAcquirePreviewPermit_EnforcesPerUserRateLimitAndHandlesAnonymous()
        {
            var checker = Substitute.For<ISecurityPrivilegesChecker>();
            var authorizer = new VariablePreviewAuthorizer(checker);
            var alice = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "Test"));
            var anon = new ClaimsPrincipal(new ClaimsIdentity());

            for (var i = 0; i < 60; i++)
            {
                Assert.IsTrue(authorizer.TryAcquirePreviewPermit(alice), $"Permit {i + 1} should succeed");
            }

            Assert.IsFalse(authorizer.TryAcquirePreviewPermit(alice), "61st permit within window should be rejected");
            Assert.IsTrue(authorizer.TryAcquirePreviewPermit(anon), "Different (anonymous) user has separate bucket");
        }
    }
}
