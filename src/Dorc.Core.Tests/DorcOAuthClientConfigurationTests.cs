using Dorc.Core.Configuration;
using Microsoft.Extensions.Configuration;

namespace Dorc.Core.Tests;

[TestClass]
public class DorcOAuthClientConfigurationTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void Scope_RequiresExplicitApplicationPermission(string? configuredScope)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DorcApi:BaseUrl"] = "https://dorc.example.com",
            ["DorcApi:ClientId"] = "client-id",
            ["DorcApi:ClientSecret"] = "client-secret",
            ["DorcApi:Scope"] = configuredScope,
            ["DorcApi:Authority"] = "https://login.microsoftonline.com/test-tenant/v2.0"
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        Assert.ThrowsExactly<InvalidOperationException>(() => new DorcOAuthClientConfiguration(config));
    }

    [TestMethod]
    public void Scope_ReturnsConfiguredApplicationPermission()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DorcApi:BaseUrl"] = "https://dorc.example.com",
                ["DorcApi:ClientId"] = "client-id",
                ["DorcApi:ClientSecret"] = "client-secret",
                ["DorcApi:Scope"] = "api://dorc-api/.default",
                ["DorcApi:Authority"] = "https://login.microsoftonline.com/test-tenant/v2.0"
            })
            .Build();

        var oauthConfig = new DorcOAuthClientConfiguration(config);

        Assert.AreEqual("https://dorc.example.com", oauthConfig.BaseUrl);
        Assert.AreEqual("client-id", oauthConfig.ClientId);
        Assert.AreEqual("client-secret", oauthConfig.ClientSecret);
        Assert.AreEqual("api://dorc-api/.default", oauthConfig.Scope);
        Assert.AreEqual("https://login.microsoftonline.com/test-tenant/v2.0", oauthConfig.Authority);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" ")]
    public void Authority_IsRequired(string? authority)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DorcApi:BaseUrl"] = "https://dorc.example.com",
            ["DorcApi:ClientId"] = "client-id",
            ["DorcApi:ClientSecret"] = "client-secret",
            ["DorcApi:Scope"] = "api://dorc-api/.default",
            ["DorcApi:Authority"] = authority
        }).Build();

        var error = Assert.ThrowsExactly<InvalidOperationException>(() => new DorcOAuthClientConfiguration(config));
        StringAssert.Contains(error.Message, "DorcApi:Authority");
    }
}
