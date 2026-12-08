using Dorc.Api.Controllers;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using System.Security.Claims;
using System.Security.Principal;

namespace Dorc.Api.Tests.Controllers
{
    [TestClass]
    public class RefDataEnvironmentsControllerTests
    {
        private IEnvironmentsPersistentSource _environmentsPersistentSource;
        private ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private IRolePrivilegesChecker _rolePrivilegesChecker;
        private RefDataEnvironmentsController _controller;
        private ClaimsPrincipal _user;

        [TestInitialize]
        public void Setup()
        {
            _environmentsPersistentSource = Substitute.For<IEnvironmentsPersistentSource>();
            _securityPrivilegesChecker = Substitute.For<ISecurityPrivilegesChecker>();
            _rolePrivilegesChecker = Substitute.For<IRolePrivilegesChecker>();
            _controller = new RefDataEnvironmentsController(_environmentsPersistentSource, _securityPrivilegesChecker, _rolePrivilegesChecker)
            {
                ControllerContext = new ControllerContext()
                {
                    HttpContext = new DefaultHttpContext()
                }
            };
            _user = new ClaimsPrincipal(new ClaimsIdentity(new Claim[] {
            new Claim(ClaimTypes.Name, "TestUser")
        }));
            _controller.HttpContext.User = _user;
        }

        [TestMethod]
        public void AdminCreatingProdEnvironment_SuccessfulCreation()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "ProdEnvironment", EnvironmentIsProd = true };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(true);
            _environmentsPersistentSource.CreateEnvironment(model, _user).Returns(new EnvironmentApiModel { EnvironmentId = 3, EnvironmentName = "ProdEnvironment" });

            // Act
            var result = _controller.Post(model) as ObjectResult;

            // Assert
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            var environment = result.Value as EnvironmentApiModel;
            Assert.AreEqual(3, environment.EnvironmentId);
            Assert.AreEqual("ProdEnvironment", environment.EnvironmentName);
        }

        [TestMethod]
        public void UnauthorizedUserCreatingEnvironment_ReturnsForbidden()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "NewEnvironment", EnvironmentIsProd = false };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(false);
            _rolePrivilegesChecker.IsPowerUser(_user).Returns(false);

            // Act
            var result = _controller.Post(model) as ObjectResult;

            // Assert
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
        }

        [TestMethod]
        public void UnexpectedException_ReturnsBadRequest()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "FaultyEnvironment" };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(true);
            _environmentsPersistentSource.When(x => x.CreateEnvironment(Arg.Any<EnvironmentApiModel>(), Arg.Any<ClaimsPrincipal>()))
                .Do(x => { throw new Exception("Unexpected error"); });

            // Act
            var result = _controller.Post(model) as ObjectResult;

            // Assert
            Assert.AreEqual(StatusCodes.Status400BadRequest, result.StatusCode);
            Assert.AreEqual("Unexpected error", result.Value);
        }

        [TestMethod]
        public void ValidEnvironment_CreatesNewEnvironment()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "NewEnvironment" };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(true);
            _environmentsPersistentSource.CreateEnvironment(model, _user).Returns(new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "NewEnvironment" });

            // Act
            var result = _controller.Post(model) as ObjectResult;

            // Assert
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            var environment = result.Value as EnvironmentApiModel;
            Assert.AreEqual(1, environment.EnvironmentId);
            Assert.AreEqual("NewEnvironment", environment.EnvironmentName);
        }

        [TestMethod]
        public void MissingEnvironmentName_ThrowsArgumentException()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "" };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(true);
            _environmentsPersistentSource.When(x => x.CreateEnvironment(Arg.Any<EnvironmentApiModel>(), Arg.Any<ClaimsPrincipal>()))
                .Do(x => throw new ArgumentException("EnvironmentName not set"));

            // Act
            var result = _controller.Post(model) as ObjectResult;

            // Assert
            Assert.AreEqual(StatusCodes.Status400BadRequest, result.StatusCode);
            Assert.AreEqual("EnvironmentName not set", result.Value);
        }

        [TestMethod]
        public void DeletingEnvironmentWithoutOwnership_ReturnsForbiddenSayingWhoCanDelete()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "SomeoneElsesEnvironment" };
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "SomeoneElsesEnvironment").Returns(false);

            // Act
            var result = _controller.Delete(model) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            var message = result.Value as string;
            Assert.IsNotNull(message);
            StringAssert.Contains(message, "SomeoneElsesEnvironment");
            _environmentsPersistentSource.DidNotReceive().DeleteEnvironment(Arg.Any<EnvironmentApiModel>(), Arg.Any<IPrincipal>());
        }

        [TestMethod]
        public void DeletingEnvironmentThatIsNotThere_ReturnsNotFound()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "GoneEnvironment" };
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "GoneEnvironment").Returns(true);
            _environmentsPersistentSource.DeleteEnvironment(model, _user).Returns(false);

            // Act
            var result = _controller.Delete(model) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status404NotFound, result.StatusCode);
            var message = result.Value as string;
            Assert.IsNotNull(message);
            StringAssert.Contains(message, "GoneEnvironment");
        }

        [TestMethod]
        public void DeletingOwnEnvironment_ReturnsTrue()
        {
            // Arrange
            var model = new EnvironmentApiModel { EnvironmentName = "MyEnvironment" };
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "MyEnvironment").Returns(true);
            _environmentsPersistentSource.DeleteEnvironment(model, _user).Returns(true);

            // Act
            var result = _controller.Delete(model) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            Assert.AreEqual(true, result.Value);
        }

        [TestMethod]
        public void Put_WhenCallerPassesOwnedNameButUnownedEnvironmentId_AuthorizesAgainstActualIdAndReturns403()
        {
            // Arrange: caller owns "MySandbox" (Id = 10) but passes EnvironmentId = 99 ("ProdEnv")
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 99,
                EnvironmentName = "MySandbox",
                EnvironmentIsProd = false
            };
            _environmentsPersistentSource.GetEnvironment(99, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 99, EnvironmentName = "ProdEnv", EnvironmentIsProd = true });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "MySandbox").Returns(true);
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "ProdEnv").Returns(false);

            // Act
            var result = _controller.Put(request) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().UpdateEnvironment(default!, default!);
        }

        [TestMethod]
        public void Put_WhenNonAdminFlipsIsProd_Returns403Forbidden()
        {
            // Arrange
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "DevEnv",
                EnvironmentIsProd = true
            };
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "DevEnv", EnvironmentIsProd = false });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DevEnv").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);

            // Act
            var result = _controller.Put(request) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "Only Admins can change the Production status");
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().UpdateEnvironment(default!, default!);
        }

        [TestMethod]
        public void Put_WhenPromotingBaseWithActiveEphemeralChildren_Returns400BadRequest()
        {
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "DevEnv",
                EnvironmentIsProd = true
            };
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "DevEnv", EnvironmentIsProd = false });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DevEnv").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _environmentsPersistentSource.UpdateEnvironment(request, Arg.Any<ClaimsPrincipal>())
                .Returns(_ => throw new InvalidOperationException("Environment 'DevEnv' cannot be marked as production while it has active ephemeral child environments."));

            var result = _controller.Put(request) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status400BadRequest, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "active ephemeral child environments");
        }

        [TestMethod]
        public void Clone_WhenPowerUserCopiesInfrastructureMappingsFromProd_Returns403Forbidden()
        {
            // Arrange
            var request = new CloneEnvironmentRequest
            {
                SourceEnvironmentId = 1,
                NewEnvironmentName = "ClonedFromProd",
                CopyServerMappings = true,
                CopyPropertyValues = false
            };
            _environmentsPersistentSource.GetEnvironment(1, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "ProdEnv", EnvironmentIsProd = true });
            _rolePrivilegesChecker.IsPowerUser(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);

            // Act
            var result = _controller.Clone(request) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "Only Admins can copy infrastructure mappings");
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().CloneEnvironment(default!, default!);
        }

        [TestMethod]
        public void Clone_WhenPowerUserCopiesPropertyValuesWithoutReadSecrets_Returns403Forbidden()
        {
            // Arrange
            var request = new CloneEnvironmentRequest
            {
                SourceEnvironmentId = 2,
                NewEnvironmentName = "ClonedWithoutSecrets",
                CopyPropertyValues = true,
                CopyServerMappings = false,
                CopyDatabaseMappings = false
            };
            _environmentsPersistentSource.GetEnvironment(2, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 2, EnvironmentName = "OtherTeamEnv", EnvironmentIsProd = false });
            _rolePrivilegesChecker.IsPowerUser(Arg.Any<ClaimsPrincipal>()).Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);
            _securityPrivilegesChecker.CanReadSecrets(Arg.Any<ClaimsPrincipal>(), "OtherTeamEnv").Returns(false);

            // Act
            var result = _controller.Clone(request) as ObjectResult;

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "requires Read Secrets permission");
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().CloneEnvironment(default!, default!);
        }

        [TestMethod]
        public void Post_WhenParentIdIsSet_Returns400BadRequest()
        {
            var model = new EnvironmentApiModel { EnvironmentName = "ChildEnv", ParentId = 42 };
            _rolePrivilegesChecker.IsAdmin(_user).Returns(true);

            var result = _controller.Post(model) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status400BadRequest, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "SetParentForEnvironment");
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().CreateEnvironment(default!, default!);
        }

        [TestMethod]
        public void Put_WhenNonOwnerChangesEnvironmentSecure_Returns403Forbidden()
        {
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "DevEnv",
                EnvironmentSecure = false
            };
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "DevEnv", EnvironmentSecure = true });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "DevEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "DevEnv").Returns(false);

            var result = _controller.Put(request) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            StringAssert.Contains(result.Value?.ToString(), "Secure status");
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().UpdateEnvironment(default!, default!);
        }

        [TestMethod]
        public void Put_WhenNonOwnerOfParentSetsParentId_Returns403Forbidden()
        {
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "ChildEnv",
                ParentId = 20
            };
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = null });
            _environmentsPersistentSource.GetEnvironment(20, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 20, EnvironmentName = "ParentEnv", EnvironmentSecure = true });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ParentEnv").Returns(false);

            var result = _controller.Put(request) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status403Forbidden, result.StatusCode);
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().SetParentForEnvironment(default, default, default!);
            _environmentsPersistentSource.DidNotReceiveWithAnyArgs().UpdateEnvironment(default!, default!);
        }

        [TestMethod]
        public void Put_WhenOwnerWithReadSecretsSetsParentId_DelegatesToSetParentForEnvironmentAndReturns200()
        {
            var request = new EnvironmentApiModel
            {
                EnvironmentId = 10,
                EnvironmentName = "ChildEnv",
                ParentId = 20
            };
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = null });
            _environmentsPersistentSource.GetEnvironment(20, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 20, EnvironmentName = "ParentEnv", EnvironmentSecure = true });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ParentEnv").Returns(true);
            _securityPrivilegesChecker.CanReadSecrets(Arg.Any<ClaimsPrincipal>(), "ParentEnv").Returns(true);
            _environmentsPersistentSource.UpdateEnvironment(request, Arg.Any<ClaimsPrincipal>()).Returns(request);

            var result = _controller.Put(request) as ObjectResult;

            Assert.IsNotNull(result);
            Assert.AreEqual(StatusCodes.Status200OK, result.StatusCode);
            _environmentsPersistentSource.Received(1).SetParentForEnvironment(20, 10, Arg.Any<IPrincipal>());
            _environmentsPersistentSource.Received(1).UpdateEnvironment(request, Arg.Any<ClaimsPrincipal>());
        }

        [TestMethod]
        public void Put_CoversAllValidationAndHierarchyCovenantBranches()
        {
            // 0. Null body or whitespace EnvironmentName on Delete and Put -> 400
            var delNull = _controller.Delete(null!);
            Assert.IsInstanceOfType<ObjectResult>(delNull);
            Assert.AreEqual(StatusCodes.Status400BadRequest, ((ObjectResult)delNull).StatusCode);

            var delBlank = _controller.Delete(new EnvironmentApiModel { EnvironmentName = "   " });
            Assert.IsInstanceOfType<ObjectResult>(delBlank);
            Assert.AreEqual(StatusCodes.Status400BadRequest, ((ObjectResult)delBlank).StatusCode);

            var putNull = _controller.Put(null!);
            Assert.IsInstanceOfType<ObjectResult>(putNull);
            Assert.AreEqual(StatusCodes.Status400BadRequest, ((ObjectResult)putNull).StatusCode);

            // 1. Invalid EnvironmentId <= 0 -> 400
            Assert.AreEqual(StatusCodes.Status400BadRequest, (_controller.Put(new EnvironmentApiModel { EnvironmentId = 0 }) as ObjectResult)?.StatusCode);

            // 2. Environment not found -> 404
            _environmentsPersistentSource.GetEnvironment(404, Arg.Any<ClaimsPrincipal>()).Returns((EnvironmentApiModel)null!);
            Assert.AreEqual(StatusCodes.Status404NotFound, (_controller.Put(new EnvironmentApiModel { EnvironmentId = 404 }) as ObjectResult)?.StatusCode);

            // 2b. Blank/whitespace EnvironmentName on Put -> 400
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "OldName" });
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "   " }) as ObjectResult)?.StatusCode);

            // 3. Non-owner renaming environment -> 403
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "OldName" });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "OldName").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "OldName").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "NewName" }) as ObjectResult)?.StatusCode);

            // 4. ParentId change when caller is not owner of child -> 403
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "OldName", ParentId = 20 }) as ObjectResult)?.StatusCode);

            // 5. ParentId change when child is Prod and caller is non-Admin -> 403
            _environmentsPersistentSource.GetEnvironment(11, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 11, EnvironmentName = "ProdChild", EnvironmentIsProd = true, ParentId = null });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "ProdChild").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ProdChild").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 11, EnvironmentName = "ProdChild", EnvironmentIsProd = true, ParentId = 20 }) as ObjectResult)?.StatusCode);

            // 6. ParentId change when detaching from existing parent and caller is not owner of existing parent -> 403
            _environmentsPersistentSource.GetEnvironment(12, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "AttachedChild", ParentId = 30 });
            _environmentsPersistentSource.GetEnvironment(30, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "OldParent", EnvironmentIsProd = false });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "AttachedChild").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "AttachedChild").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "OldParent").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "AttachedChild", ParentId = null }) as ObjectResult)?.StatusCode);

            // 7. ParentId change when detaching from existing Prod parent and caller is non-Admin -> 403
            _environmentsPersistentSource.GetEnvironment(30, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "OldParent", EnvironmentIsProd = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "OldParent").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "AttachedChild", ParentId = null }) as ObjectResult)?.StatusCode);

            // 8. ParentId change when new parent is not found -> 400
            _environmentsPersistentSource.GetEnvironment(10, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = null });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ChildEnv").Returns(true);
            _environmentsPersistentSource.GetEnvironment(999, Arg.Any<ClaimsPrincipal>()).Returns((EnvironmentApiModel)null!);
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = 999 }) as ObjectResult)?.StatusCode);
            _environmentsPersistentSource.GetEnvironment(998, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 998, EnvironmentName = "EphParent", IsEphemeral = true });
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = 998 }) as ObjectResult)?.StatusCode);

            // 9. ParentId change when new parent is Prod and caller is non-Admin -> 403
            _environmentsPersistentSource.GetEnvironment(40, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 40, EnvironmentName = "ProdParent", EnvironmentIsProd = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ProdParent").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = 40 }) as ObjectResult)?.StatusCode);

            // 10. ParentId change when new parent is Secure and caller lacks CanReadSecrets -> 403
            _environmentsPersistentSource.GetEnvironment(41, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 41, EnvironmentName = "SecureParent", EnvironmentSecure = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "SecureParent").Returns(true);
            _securityPrivilegesChecker.CanReadSecrets(Arg.Any<ClaimsPrincipal>(), "SecureParent").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = 41 }) as ObjectResult)?.StatusCode);

            // 11. ParentId change when SetParentForEnvironment throws -> 400
            _securityPrivilegesChecker.CanReadSecrets(Arg.Any<ClaimsPrincipal>(), "SecureParent").Returns(true);
            _environmentsPersistentSource.When(x => x.SetParentForEnvironment(41, 10, Arg.Any<IPrincipal>()))
                .Do(_ => throw new ArgumentException("Hierarchy depth exceeded"));
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "ChildEnv", ParentId = 41 }) as ObjectResult)?.StatusCode);

            // 12. Renaming an ephemeral environment -> 409 Conflict (and non-renaming update on ephemeral -> 200 OK)
            _environmentsPersistentSource.GetEnvironment(55, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 55, EnvironmentName = "eph-orig", IsEphemeral = true });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "eph-orig").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "eph-orig").Returns(true);
            Assert.AreEqual(StatusCodes.Status409Conflict,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 55, EnvironmentName = "eph-renamed", IsEphemeral = true }) as ObjectResult)?.StatusCode);
            _environmentsPersistentSource.UpdateEnvironment(Arg.Any<EnvironmentApiModel>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 55, EnvironmentName = "eph-orig", IsEphemeral = true });
            Assert.AreEqual(StatusCodes.Status200OK,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 55, EnvironmentName = "eph-orig", IsEphemeral = true }) as ObjectResult)?.StatusCode);

            // 13. Delete when active ephemeral throws InvalidOperationException -> 409 Conflict
            var activeEph = new EnvironmentApiModel { EnvironmentName = "eph-active", IsEphemeral = true, EphemeralState = "Ready" };
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "eph-active").Returns(true);
            _environmentsPersistentSource
                .When(x => x.DeleteEnvironment(activeEph, Arg.Any<ClaimsPrincipal>()))
                .Do(_ => throw new InvalidOperationException("Active ephemeral environment 'eph-active' cannot be deleted directly without running ephemeral teardown first."));
            Assert.AreEqual(StatusCodes.Status409Conflict,
                (_controller.Delete(activeEph) as ObjectResult)?.StatusCode);
        }

        [TestMethod]
        public void Clone_CoversAllAuthorizationAndInfrastructureFlags()
        {
            // 1. Source environment not found -> 400
            _environmentsPersistentSource.GetEnvironment(99, Arg.Any<ClaimsPrincipal>()).Returns((EnvironmentApiModel)null!);
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 99, NewEnvironmentName = "Clone" }) as ObjectResult)?.StatusCode);

            // 2. Caller is neither PowerUser, Admin, nor Owner -> 403
            _environmentsPersistentSource.GetEnvironment(1, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 1, EnvironmentName = "ProdEnv", EnvironmentIsProd = true });
            _rolePrivilegesChecker.IsPowerUser(Arg.Any<ClaimsPrincipal>()).Returns(false);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(false);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "ProdEnv").Returns(false);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 1, NewEnvironmentName = "Clone" }) as ObjectResult)?.StatusCode);

            // 3. PowerUser copying each remaining infrastructure type from Prod -> 403
            _rolePrivilegesChecker.IsPowerUser(Arg.Any<ClaimsPrincipal>()).Returns(true);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 1, NewEnvironmentName = "Clone", CopyDatabaseMappings = true }) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 1, NewEnvironmentName = "Clone", CopyContainerMappings = true }) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 1, NewEnvironmentName = "Clone", CopyCloudResourceMappings = true }) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status403Forbidden,
                (_controller.Clone(new CloneEnvironmentRequest { SourceEnvironmentId = 1, NewEnvironmentName = "Clone", CopyApiRegistrationMappings = true }) as ObjectResult)?.StatusCode);

            // 4. Success path -> 200 (when infrastructure mappings are false on Prod for PowerUser)
            _securityPrivilegesChecker.CanReadSecrets(Arg.Any<ClaimsPrincipal>(), "ProdEnv").Returns(true);
            _environmentsPersistentSource.CloneEnvironment(Arg.Any<CloneEnvironmentRequest>(), Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 50, EnvironmentName = "Clone" });
            var okResult = _controller.Clone(new CloneEnvironmentRequest
            {
                SourceEnvironmentId = 1,
                NewEnvironmentName = "Clone",
                CopyPropertyValues = true,
                CopyServerMappings = false,
                CopyDatabaseMappings = false,
                CopyProjectMappings = false,
                CopyContainerMappings = false,
                CopyCloudResourceMappings = false,
                CopyApiRegistrationMappings = false
            }) as ObjectResult;
            Assert.AreEqual(StatusCodes.Status200OK, okResult?.StatusCode);

            // 5. Post with IsEphemeral = true is rejected with 400 BadRequest
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Post(new EnvironmentApiModel { EnvironmentName = "eph-direct", IsEphemeral = true }) as ObjectResult)?.StatusCode);

            // 6. Put on ephemeral environment with EnvironmentIsProd = true -> 400 BadRequest, and case-only rename -> 409 Conflict
            _environmentsPersistentSource.GetEnvironment(77, Arg.Any<ClaimsPrincipal>())
                .Returns(new EnvironmentApiModel { EnvironmentId = 77, EnvironmentName = "eph-case", IsEphemeral = true, EnvironmentIsProd = false });
            _securityPrivilegesChecker.CanModifyEnvironment(Arg.Any<ClaimsPrincipal>(), "eph-case").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(Arg.Any<ClaimsPrincipal>(), "eph-case").Returns(true);
            _rolePrivilegesChecker.IsAdmin(Arg.Any<ClaimsPrincipal>()).Returns(true);
            Assert.AreEqual(StatusCodes.Status400BadRequest,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 77, EnvironmentName = "eph-case", EnvironmentIsProd = true }) as ObjectResult)?.StatusCode);
            Assert.AreEqual(StatusCodes.Status409Conflict,
                (_controller.Put(new EnvironmentApiModel { EnvironmentId = 77, EnvironmentName = "Eph-Case", EnvironmentIsProd = false }) as ObjectResult)?.StatusCode);
        }

        [TestMethod]
        public void RefDataEnvironmentsDetailsController_CoversPutAndSetParentForEnvironmentBranches()
        {
            var apiServices = Substitute.For<Dorc.Api.Interfaces.IApiServices>();
            var serversSource = Substitute.For<IServersPersistentSource>();
            var dbsSource = Substitute.For<IDatabasesPersistentSource>();
            var serversAudit = Substitute.For<IServersAuditPersistentSource>();
            var dbsAudit = Substitute.For<IDatabasesAuditPersistentSource>();
            var claimsReader = Substitute.For<IClaimsPrincipalReader>();

            var detailsController = new RefDataEnvironmentsDetailsController(
                apiServices,
                serversSource,
                dbsSource,
                _environmentsPersistentSource,
                _securityPrivilegesChecker,
                serversAudit,
                dbsAudit,
                claimsReader,
                _rolePrivilegesChecker)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _user } }
            };

            // Put: null environment -> false
            _environmentsPersistentSource.GetEnvironment(404, _user).Returns((EnvironmentApiModel)null!);
            Assert.IsFalse(detailsController.Put(404, 1, "attach", "server").Result);

            // Put: non-owner -> false
            _environmentsPersistentSource.GetEnvironment(10, _user).Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "Env10" });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Env10").Returns(false);
            Assert.IsFalse(detailsController.Put(10, 1, "attach", "server").Result);

            // Put: owner -> true
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Env10").Returns(true);
            apiServices.ChangeEnvComponent<EnvironmentApiModel>(10, 1, "attach", "server", _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 10, EnvironmentName = "Env10" });
            Assert.IsTrue(detailsController.Put(10, 1, "attach", "server").Result);

            // SetParentForEnvironment:
            // 1. Child not found -> false
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 404).Result);

            // 2. Non-owner of child -> false
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Env10").Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 10).Result);

            // 3. Prod child when non-Admin -> false
            _environmentsPersistentSource.GetEnvironment(11, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 11, EnvironmentName = "ProdChild", EnvironmentIsProd = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "ProdChild").Returns(true);
            _rolePrivilegesChecker.IsAdmin(_user).Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 11).Result);

            // 4. Existing parent: non-owner of existing parent -> false
            _environmentsPersistentSource.GetEnvironment(12, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 12, EnvironmentName = "ChildWithParent", ParentId = 30 });
            _environmentsPersistentSource.GetEnvironment(30, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "OldParent", EnvironmentIsProd = false });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "ChildWithParent").Returns(true);
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "OldParent").Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(null, 12).Result);

            // 5. Existing parent is Prod and non-Admin -> false
            _environmentsPersistentSource.GetEnvironment(30, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "OldParent", EnvironmentIsProd = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "OldParent").Returns(true);
            _rolePrivilegesChecker.IsAdmin(_user).Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(null, 12).Result);

            // 6. Detach when existing parent is non-Prod and caller is owner -> true
            _environmentsPersistentSource.GetEnvironment(30, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 30, EnvironmentName = "OldParent", EnvironmentIsProd = false });
            Assert.IsTrue(detailsController.SetParentForEnvironment(null, 12).Result);

            // 7. New parent not found or is ephemeral -> false
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "Env10").Returns(true);
            _environmentsPersistentSource.GetEnvironment(999, _user).Returns((EnvironmentApiModel)null!);
            Assert.IsFalse(detailsController.SetParentForEnvironment(999, 10).Result);
            _environmentsPersistentSource.GetEnvironment(998, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 998, EnvironmentName = "EphParent", IsEphemeral = true });
            Assert.IsFalse(detailsController.SetParentForEnvironment(998, 10).Result);

            // 8. Non-owner of new parent -> false
            _environmentsPersistentSource.GetEnvironment(20, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 20, EnvironmentName = "NewParent", EnvironmentIsProd = false, EnvironmentSecure = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "NewParent").Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 10).Result);

            // 9. New parent is Prod and non-Admin -> false
            _environmentsPersistentSource.GetEnvironment(21, _user)
                .Returns(new EnvironmentApiModel { EnvironmentId = 21, EnvironmentName = "ProdParent", EnvironmentIsProd = true });
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "ProdParent").Returns(true);
            _rolePrivilegesChecker.IsAdmin(_user).Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(21, 10).Result);

            // 10. New parent is Secure and caller lacks CanReadSecrets -> false
            _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(_user, "NewParent").Returns(true);
            _securityPrivilegesChecker.CanReadSecrets(_user, "NewParent").Returns(false);
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 10).Result);

            // 11. Valid attach -> true
            _securityPrivilegesChecker.CanReadSecrets(_user, "NewParent").Returns(true);
            Assert.IsTrue(detailsController.SetParentForEnvironment(20, 10).Result);

            // 12. Exception in SetParentForEnvironment -> false
            _environmentsPersistentSource.When(x => x.SetParentForEnvironment(20, 10, _user))
                .Do(_ => throw new ArgumentException("Cycle detected"));
            Assert.IsFalse(detailsController.SetParentForEnvironment(20, 10).Result);
        }
    }
}
