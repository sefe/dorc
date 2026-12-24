using Dorc.Api.Security;
using Dorc.Api.Controllers;
using Dorc.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Swashbuckle.AspNetCore.Swagger;

namespace Dorc.Api.Tests;

[TestClass]
public class ApiSwaggerConfigurationTests
{
    [TestMethod]
    public void SwaggerOAuth_IsEnabledForOAuthAndBothButNotWindowsOrDefault()
    {
        Assert.IsTrue(ApiSwaggerConfiguration.ShouldConfigureOAuth(Dorc.Core.Security.ConfigAuthScheme.OAuth));
        Assert.IsTrue(ApiSwaggerConfiguration.ShouldConfigureOAuth(Dorc.Core.Security.ConfigAuthScheme.Both));
        Assert.IsFalse(ApiSwaggerConfiguration.ShouldConfigureOAuth(Dorc.Core.Security.ConfigAuthScheme.WinAuth));
        Assert.IsFalse(ApiSwaggerConfiguration.ShouldConfigureOAuth(null));
    }

    [TestMethod]
    public void WindowsOnlySwagger_DoesNotRequireOrAddOAuthDefinition()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers().AddApplicationPart(typeof(RefDataController).Assembly);
        builder.Services.AddEndpointsApiExplorer();
        var settings = Substitute.For<IConfigurationSettings>();

        ApiSwaggerConfiguration.AddSwaggerGen(builder.Services, settings, configureOAuth: false);

        using var app = builder.Build();
        var document = app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        Assert.IsFalse(document.Components.SecuritySchemes?.ContainsKey("oauth2") == true);
        Assert.IsFalse(document.SecurityRequirements?.Any() == true);
    }

    [TestMethod]
    public void OAuthSwagger_StillValidatesConfigurationAndAddsOAuthDefinition()
    {
        var missingConfigServices = new ServiceCollection();
        var missingSettings = Substitute.For<IConfigurationSettings>();
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            ApiSwaggerConfiguration.AddSwaggerGen(missingConfigServices, missingSettings, configureOAuth: true));

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers().AddApplicationPart(typeof(RefDataController).Assembly);
        builder.Services.AddEndpointsApiExplorer();
        var settings = Substitute.For<IConfigurationSettings>();
        settings.GetOAuthAuthority().Returns("https://login.microsoftonline.com/tenant-id/v2.0");
        settings.GetOAuthUiRequestedScopes().Returns("openid profile api://resource-id/dorc.manage");
        settings.GetOAuthApiGlobalScope().Returns("dorc.manage");

        ApiSwaggerConfiguration.AddSwaggerGen(builder.Services, settings, configureOAuth: true);

        using var app = builder.Build();
        var document = app.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        Assert.IsTrue(document.Components.SecuritySchemes!.ContainsKey("oauth2"));
        Assert.IsNotNull(document.SecurityRequirements);
    }
}
