using Dorc.Api.Security;
using Dorc.Api.Interfaces;
using Dorc.PersistentData;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using System.Security.Claims;

namespace Dorc.Api.Tests;

[TestClass]
public class SecurityClaimsPrincipalReaderTests
{
    [TestMethod]
    public void OAuthClaimsReader_UsesServicePrincipalObjectIdForM2mAccessAndAuditIdentity()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("oid", "service-principal-object-id"),
            new Claim("azp", "application-client-id"),
            new Claim("roles", "Dorc.Api.Access")
        ], JwtBearerDefaults.AuthenticationScheme));
        var reader = new OAuthClaimsPrincipalReader(Substitute.For<IUserGroupReader>());

        Assert.AreEqual("service-principal-object-id", reader.GetUserId(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserName(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserLogin(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserFullDomainName(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserSafeIdentifier(principal));
        CollectionAssert.AreEqual(
            new[] { "service-principal-object-id" },
            reader.GetSidsForUser(principal));
    }

    [TestMethod]
    public void ClaimsPrincipalReaderFactory_UsesServicePrincipalObjectIdWhenAdSidsAreEnabled()
    {
        var config = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
        config.GetIsUseAdSidsForAccessControl().Returns(true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("oid", "service-principal-object-id"),
            new Claim("azp", "application-client-id"),
            new Claim("roles", "Dorc.Api.Access")
        ], JwtBearerDefaults.AuthenticationScheme));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.Request.Headers["Authorization"] = $"{JwtBearerDefaults.AuthenticationScheme} ";
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        httpContextAccessor.HttpContext.Returns(httpContext);
        var adReader = Substitute.For<IUserGroupReader>();
        var oauthReader = Substitute.For<IUserGroupReader>();
        var readerFactory = Substitute.For<IUserGroupsReaderFactory>();
        readerFactory.GetWinAuthUserGroupsReader().Returns(adReader);
        readerFactory.GetOAuthUserGroupsReader().Returns(oauthReader);
        var reader = new ClaimsPrincipalReaderFactory(config, httpContextAccessor, readerFactory);

        Assert.AreEqual("service-principal-object-id", reader.GetUserId(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserLogin(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserFullDomainName(principal));
        Assert.AreEqual("service-principal-object-id", reader.GetUserSafeIdentifier(principal));
        CollectionAssert.AreEqual(
            new[] { "service-principal-object-id" },
            reader.GetSidsForUser(principal));
        adReader.DidNotReceiveWithAnyArgs().GetSidsForUser(default!);
    }

    [TestMethod]
    public void OAuthJwtRoleClaimConfiguration_UsesEntraRolesForRoleProtectedActions()
    {
        var validationParameters =
            OAuthJwtBearerConfiguration.CreateTokenValidationParameters("issuer", "api-resource");
        var identity = validationParameters.CreateClaimsIdentity(null!, "issuer");
        identity.AddClaim(new Claim("roles", "Dorc.Api.Access"));

        Assert.AreEqual("roles", identity.RoleClaimType);
        Assert.IsTrue(new ClaimsPrincipal(identity).IsInRole("Dorc.Api.Access"));
    }
}
