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

    private sealed class EntraTokenHandler : HttpMessageHandler
    {
        public string? TokenRequestUri { get; private set; }
        public string? TokenRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == "https://dorc.example.com/ApiConfig")
            {
                return JsonResponse(new
                {
                    OAuthAuthority = "https://login.microsoftonline.com/test-tenant/v2.0"
                });
            }

            if (request.RequestUri?.AbsoluteUri ==
                "https://login.microsoftonline.com/test-tenant/v2.0/.well-known/openid-configuration")
            {
                return JsonResponse(new
                {
                    token_endpoint = "https://login.microsoftonline.com/test-tenant/oauth2/v2.0/token"
                });
            }

            if (request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri ==
                "https://login.microsoftonline.com/test-tenant/oauth2/v2.0/token")
            {
                TokenRequestUri = request.RequestUri.AbsoluteUri;
                TokenRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return JsonResponse(new
                {
                    access_token = "test-access-token",
                    expires_in = 3600,
                    token_type = "Bearer"
                });
            }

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
        public TestOAuthClientConfiguration(string baseUrl, string clientId, string clientSecret, string scope)
        {
            BaseUrl = baseUrl;
            ClientId = clientId;
            ClientSecret = clientSecret;
            Scope = scope;
        }

        public string BaseUrl { get; }
        public string ClientId { get; }
        public string ClientSecret { get; }
        public string Scope { get; }
    }
}
