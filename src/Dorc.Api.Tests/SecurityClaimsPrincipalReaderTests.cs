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
    public void ClaimsPrincipalReaderFactory_UsesConfiguredOnPremisesClaimForAdSidMapping()
    {
        var config = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
        config.GetIsUseAdSidsForAccessControl().Returns(true);
        config.GetOAuthOnPremisesAccountClaimType().Returns("onPremSam");
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("oid", "user-object-id"),
            new Claim("email", "someone@example.com"),
            new Claim("onPremSam", "verified-sam")
        ], JwtBearerDefaults.AuthenticationScheme));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.Request.Headers["Authorization"] = $"{JwtBearerDefaults.AuthenticationScheme} ";
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        httpContextAccessor.HttpContext.Returns(httpContext);
        var adReader = Substitute.For<IUserGroupReader>();
        adReader.GetSidsForUser("verified-sam").Returns(new List<string> { "S-1-5-21-verified-user" });
        var oauthReader = Substitute.For<IUserGroupReader>();
        var readerFactory = Substitute.For<IUserGroupsReaderFactory>();
        readerFactory.GetWinAuthUserGroupsReader().Returns(adReader);
        readerFactory.GetOAuthUserGroupsReader().Returns(oauthReader);
        var reader = new ClaimsPrincipalReaderFactory(config, httpContextAccessor, readerFactory);

        Assert.AreEqual("S-1-5-21-verified-user", reader.GetUserId(principal));
        CollectionAssert.AreEqual(
            new[] { "S-1-5-21-verified-user" },
            reader.GetSidsForUser(principal));
        adReader.Received(2).GetSidsForUser("verified-sam");
        adReader.DidNotReceiveWithAnyArgs().GetUserData(default!);
        oauthReader.DidNotReceiveWithAnyArgs().GetUserDataById(default!);
    }

    [TestMethod]
    public void ClaimsPrincipalReaderFactory_UsesEntraVerifiedSamWhenConfiguredClaimIsAbsent()
    {
        var config = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
        config.GetIsUseAdSidsForAccessControl().Returns(true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("oid", "user-object-id"),
            new Claim("email", "someone@example.com"),
            new Claim("name", "Someone")
        ], JwtBearerDefaults.AuthenticationScheme));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.Request.Headers["Authorization"] = $"{JwtBearerDefaults.AuthenticationScheme} ";
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        httpContextAccessor.HttpContext.Returns(httpContext);
        var adReader = Substitute.For<IUserGroupReader>();
        adReader.GetSidsForUser("verified-sam").Returns(new List<string> { "S-1-5-21-verified-user" });
        var oauthReader = Substitute.For<IUserGroupReader>();
        oauthReader.GetUserDataById("user-object-id").Returns(new Dorc.ApiModel.UserElementApiModel
        {
            Username = "verified-sam",
            IsGroup = false
        });
        var readerFactory = Substitute.For<IUserGroupsReaderFactory>();
        readerFactory.GetWinAuthUserGroupsReader().Returns(adReader);
        readerFactory.GetOAuthUserGroupsReader().Returns(oauthReader);
        var reader = new ClaimsPrincipalReaderFactory(config, httpContextAccessor, readerFactory);

        CollectionAssert.AreEqual(
            new[] { "S-1-5-21-verified-user" },
            reader.GetSidsForUser(principal));
        oauthReader.Received(1).GetUserDataById("user-object-id");
        adReader.Received(1).GetSidsForUser("verified-sam");
        adReader.DidNotReceiveWithAnyArgs().GetUserData(default!);
    }

    [TestMethod]
    public void ClaimsPrincipalReaderFactory_DoesNotGuessAdAccountFromEmailOrName()
    {
        var config = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
        config.GetIsUseAdSidsForAccessControl().Returns(true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("oid", "unmapped-user-object-id"),
            new Claim("email", "someone@example.com"),
            new Claim("name", "Someone")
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

        Assert.AreEqual(string.Empty, reader.GetUserId(principal));
        CollectionAssert.AreEqual(new string[0], reader.GetSidsForUser(principal));
        adReader.DidNotReceiveWithAnyArgs().GetSidsForUser(default!);
        adReader.DidNotReceiveWithAnyArgs().GetUserData(default!);
        oauthReader.Received(2).GetUserDataById("unmapped-user-object-id");
    }

    [TestMethod]
    public void ClaimsPrincipalReaderFactory_PreservesWindowsIdentityWhenAdSidModeIsEnabled()
    {
        var config = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
        config.GetIsUseAdSidsForAccessControl().Returns(true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, @"DOMAIN\windows-user")
        ], "Negotiate"));
        var httpContext = new DefaultHttpContext { User = principal };
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        httpContextAccessor.HttpContext.Returns(httpContext);
        var adReader = Substitute.For<IUserGroupReader>();
        adReader.GetSidsForUser("windows-user").Returns(new List<string> { "S-1-5-21-windows-user" });
        var oauthReader = Substitute.For<IUserGroupReader>();
        var readerFactory = Substitute.For<IUserGroupsReaderFactory>();
        readerFactory.GetWinAuthUserGroupsReader().Returns(adReader);
        readerFactory.GetOAuthUserGroupsReader().Returns(oauthReader);
        var reader = new ClaimsPrincipalReaderFactory(config, httpContextAccessor, readerFactory);

        Assert.AreEqual("S-1-5-21-windows-user", reader.GetUserId(principal));
        CollectionAssert.AreEqual(
            new[] { "S-1-5-21-windows-user" },
            reader.GetSidsForUser(principal));
        adReader.Received(2).GetSidsForUser("windows-user");
        oauthReader.DidNotReceiveWithAnyArgs().GetUserDataById(default!);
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
