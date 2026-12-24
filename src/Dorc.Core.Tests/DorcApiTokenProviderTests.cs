using System.Net;
using System.Net.Http.Json;
using Dorc.Core;
using Dorc.Core.Configuration;

namespace Dorc.Core.Tests;

[TestClass]
public class DorcApiTokenProviderTests
{
    [TestMethod]
    public async Task GetsTokenFromOidcDiscoveredEntraEndpointWithDefaultScope()
    {
        var handler = new EntraTokenHandler();
        await using var provider = new DorcApiTokenProvider(
            new TestOAuthClientConfiguration(
                "https://dorc.example.com",
                "monitor-client",
                "client-secret",
                "api://dorc-api/.default"),
            handler);

        var token = await provider.GetTokenAsync();

        Assert.AreEqual("test-access-token", token);
        Assert.AreEqual(token, await provider.GetTokenAsync());
        Assert.AreEqual(1, handler.TokenRequestCount);
        Assert.AreEqual(1, handler.MetadataRequestCount);
        Assert.AreEqual(
            "https://login.microsoftonline.com/test-tenant/oauth2/v2.0/token",
            handler.TokenRequestUri);
        StringAssert.Contains(handler.TokenRequestBody!, "grant_type=client_credentials");
        StringAssert.Contains(handler.TokenRequestBody!, "client_id=monitor-client");
        StringAssert.Contains(handler.TokenRequestBody!, "scope=api%3A%2F%2Fdorc-api%2F.default");
    }

    [TestMethod]
    public async Task RejectsDelegatedScopeForClientCredentials()
    {
        await using var provider = new DorcApiTokenProvider(
            new TestOAuthClientConfiguration(
                "https://dorc.example.com",
                "monitor-client",
                "client-secret",
                "api://dorc-api/dorc.manage"),
            new EntraTokenHandler());

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => provider.GetTokenAsync());

        StringAssert.Contains(error.Message, "ending in '/.default'");
    }

    [TestMethod]
    [DataRow("https://evil.example/test-tenant/v2.0")]
    [DataRow("https://login.microsoftonline.com/other-tenant/v2.0")]
    [DataRow("http://login.microsoftonline.com/test-tenant/v2.0")]
    [DataRow("https://login.microsoftonline.com/test-tenant-evil/v2.0")]
    [DataRow("https://login.microsoftonline.com/test-tenant")]
    public async Task RejectsUntrustedApiAuthority(string authority)
    {
        var handler = new EntraTokenHandler { ApiAuthority = authority };
        await using var provider = new DorcApiTokenProvider(Config(), handler);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => provider.GetTokenAsync());
        Assert.AreEqual(0, handler.MetadataRequestCount);
        Assert.AreEqual(0, handler.TokenRequestCount);
    }

    [TestMethod]
    [DataRow("https://evil.example/test-tenant/oauth2/v2.0/token")]
    [DataRow("https://login.microsoftonline.com/other-tenant/oauth2/v2.0/token")]
    [DataRow("http://login.microsoftonline.com/test-tenant/oauth2/v2.0/token")]
    [DataRow("https://login.microsoftonline.com/test-tenant-evil/oauth2/v2.0/token")]
    [DataRow("https://login.microsoftonline.com/test-tenant/oauth2/v2.0/token?redirect=evil")]
    [DataRow("https://login.microsoftonline.com/test-tenant/oauth2/token")]
    public async Task RejectsUntrustedDiscoveredTokenEndpoint(string endpoint)
    {
        var handler = new EntraTokenHandler { TokenEndpoint = endpoint };
        await using var provider = new DorcApiTokenProvider(Config(), handler);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => provider.GetTokenAsync());
        Assert.AreEqual(0, handler.TokenRequestCount);
    }

    [TestMethod]
    [DataRow("http://login.microsoftonline.com/test-tenant/v2.0")]
    [DataRow("https://login.microsoftonline.com/common/v2.0")]
    [DataRow("https://login.microsoftonline.com/test-tenant")]
    public async Task RejectsInvalidLocallyConfiguredAuthority(string authority)
    {
        var handler = new EntraTokenHandler();
        await using var provider = new DorcApiTokenProvider(Config(authority), handler);
        await Assert.ThrowsExactlyAsync<ApplicationException>(() => provider.GetTokenAsync());
        Assert.AreEqual(0, handler.RequestCount);
    }

    [TestMethod]
    [DataRow("http://dorc.example.com")]
    [DataRow("not-an-absolute-url")]
    [DataRow("ftp://dorc.example.com")]
    public async Task RejectsNonHttpsApiBaseUrlBeforeAnyNetworkRequest(string baseUrl)
    {
        var handler = new EntraTokenHandler();
        await using var provider = new DorcApiTokenProvider(
            new TestOAuthClientConfiguration(baseUrl, "client", "secret", "api://dorc/.default"), handler);

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => provider.GetTokenAsync());
        StringAssert.Contains(error.Message, "HTTPS");
        Assert.AreEqual(0, handler.RequestCount);
    }

    [TestMethod]
    public async Task RejectsRedirectFromTokenEndpoint()
    {
        var handler = new EntraTokenHandler { RedirectTokenRequest = true };
        await using var provider = new DorcApiTokenProvider(Config(), handler);
        var error = await Assert.ThrowsExactlyAsync<ApplicationException>(() => provider.GetTokenAsync());
        StringAssert.Contains(error.Message, "307");
        Assert.AreEqual(1, handler.TokenRequestCount);
        Assert.IsFalse(handler.UnexpectedRequest);
    }

    [TestMethod]
    public async Task DisablesAutomaticRedirectsForInjectedHttpClientHandler()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        await using var provider = new DorcApiTokenProvider(Config(), handler);
        Assert.IsFalse(handler.AllowAutoRedirect);
    }

    [TestMethod]
    public async Task ReusesDiscoveryWhenTokenExpires()
    {
        var handler = new EntraTokenHandler
        {
            ExpiresIn = 0
        };
        await using var provider = new DorcApiTokenProvider(Config(), handler);
        await provider.GetTokenAsync();
        await provider.GetTokenAsync();
        Assert.AreEqual(1, handler.MetadataRequestCount);
        Assert.AreEqual(2, handler.TokenRequestCount);
    }

    [TestMethod]
    public async Task ResolvesApiConfigUnderBasePathWithoutTrailingSlash()
    {
        var handler = new EntraTokenHandler { ApiConfigUri = "https://dorc.example.com/subpath/ApiConfig" };
        await using var provider = new DorcApiTokenProvider(
            new TestOAuthClientConfiguration("https://dorc.example.com/subpath", "client", "secret", "api://dorc/.default"), handler);
        Assert.AreEqual("test-access-token", await provider.GetTokenAsync());
    }

    private static TestOAuthClientConfiguration Config(string authority = "https://login.microsoftonline.com/test-tenant/v2.0") =>
        new("https://dorc.example.com", "monitor-client", "client-secret", "api://dorc-api/.default", authority);

    private sealed class EntraTokenHandler : HttpMessageHandler
    {
        public string ApiConfigUri { get; set; } = "https://dorc.example.com/ApiConfig";
        public string ApiAuthority { get; set; } = "https://login.microsoftonline.com/test-tenant/v2.0";
        public string TokenEndpoint { get; set; } = "https://login.microsoftonline.com/test-tenant/oauth2/v2.0/token";
        public bool RedirectTokenRequest { get; set; }
        public int ExpiresIn { get; set; } = 3600;
        public bool UnexpectedRequest { get; private set; }
        public int TokenRequestCount { get; private set; }
        public int MetadataRequestCount { get; private set; }
        public int RequestCount { get; private set; }
        public string? TokenRequestUri { get; private set; }
        public string? TokenRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (request.RequestUri?.AbsoluteUri == ApiConfigUri)
            {
                return JsonResponse(new
                {
                    OAuthAuthority = ApiAuthority
                });
            }

            if (request.RequestUri?.AbsoluteUri ==
                "https://login.microsoftonline.com/test-tenant/v2.0/.well-known/openid-configuration")
            {
                MetadataRequestCount++;
                return JsonResponse(new
                {
                    token_endpoint = TokenEndpoint
                });
            }

            if (request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == TokenEndpoint)
            {
                TokenRequestCount++;
                TokenRequestUri = request.RequestUri.AbsoluteUri;
                TokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                if (RedirectTokenRequest)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                    redirect.Headers.Location = new Uri("https://evil.example/steal");
                    return redirect;
                }
                return JsonResponse(new
                {
                    access_token = "test-access-token",
                    expires_in = ExpiresIn,
                    token_type = "Bearer"
                });
            }

            UnexpectedRequest = true;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse<T>(T value)
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(value)
            };
        }
    }

    private sealed class TestOAuthClientConfiguration : IOAuthClientConfiguration
    {
        public TestOAuthClientConfiguration(string baseUrl, string clientId, string clientSecret, string scope,
            string authority = "https://login.microsoftonline.com/test-tenant/v2.0")
        {
            BaseUrl = baseUrl;
            ClientId = clientId;
            ClientSecret = clientSecret;
            Scope = scope;
            Authority = authority;
        }

        public string BaseUrl { get; }
        public string ClientId { get; }
        public string ClientSecret { get; }
        public string Scope { get; }
        public string Authority { get; }
    }
}
