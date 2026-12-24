using Dorc.Core.Configuration;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dorc.Core
{
    public sealed class DorcApiTokenProvider : IAsyncDisposable
    {
        private readonly IOAuthClientConfiguration _config;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        private Uri? _tokenEndpoint;
        private string? _accessToken;
        private DateTime _expiresAtUtc;

        public DorcApiTokenProvider(IOAuthClientConfiguration config, HttpMessageHandler? handler = null)
        {
            _config = config;
            handler ??= new HttpClientHandler();
            DisableRedirects(handler);
            _http = new HttpClient(handler);
        }

        private static void DisableRedirects(HttpMessageHandler handler)
        {
            if (handler is DelegatingHandler { InnerHandler: not null } delegatingHandler)
                DisableRedirects(delegatingHandler.InnerHandler);
            else if (handler is HttpClientHandler clientHandler)
                clientHandler.AllowAutoRedirect = false;
            else if (handler is SocketsHttpHandler socketsHandler)
                socketsHandler.AllowAutoRedirect = false;
        }

        public async Task<string> GetTokenAsync()
        {
            if (!Uri.TryCreate(_config.BaseUrl, UriKind.Absolute, out var apiUri) ||
                apiUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("DOrc API base URL must be an absolute HTTPS URL.");
            }

            if (_accessToken != null && DateTime.UtcNow < _expiresAtUtc)
            {
                return _accessToken;
            }

            await _lock.WaitAsync();
            try
            {
                if (_accessToken != null && DateTime.UtcNow < _expiresAtUtc)
                {
                    return _accessToken;
                }

                if (!_config.Scope.EndsWith("/.default", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("DOrc API client-credentials scope must be an Entra application scope ending in '/.default'.");
                }

                await EnsureTokenEndpointAsync(_config.BaseUrl);

                if (_tokenEndpoint is null)
                {
                    throw new InvalidOperationException("OAuth token endpoint could not be resolved from RefData API.");
                }

                using var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string,string>("grant_type", "client_credentials"),
                    new KeyValuePair<string,string>("client_id", _config.ClientId),
                    new KeyValuePair<string,string>("client_secret", _config.ClientSecret),
                    new KeyValuePair<string,string>("scope", _config.Scope)
                });

                HttpResponseMessage response;
                try
                {
                    response = await _http.PostAsync(_tokenEndpoint, form);
                }
                catch (Exception ex)
                {
                    throw new ApplicationException($"Network error calling token endpoint '{_tokenEndpoint}'", ex);
                }

                using var responseToDispose = response;
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync();
                    throw new ApplicationException($"Token request failed at '{_tokenEndpoint}' ({(int)response.StatusCode}) body='{body}'");
                }

                var json = await response.Content.ReadAsStringAsync();
                TokenResponse? token;
                try
                {
                    token = JsonSerializer.Deserialize<TokenResponse>(json);
                }
                catch (Exception ex)
                {
                    throw new ApplicationException("Failed to deserialize token response JSON.", ex);
                }

                if (token == null || string.IsNullOrWhiteSpace(token.AccessToken))
                {
                    throw new InvalidOperationException("Token response missing access_token.");
                }

                _accessToken = token.AccessToken;
                var expiresIn = token.ExpiresIn > 120 ? token.ExpiresIn - 60 : token.ExpiresIn; // renew 60s early if possible
                _expiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn);
                return _accessToken;
            }
            finally
            {
                _lock.Release();
            }
        }

        private async Task EnsureTokenEndpointAsync(string dorcBaseApiUrl)
        {
            if (_tokenEndpoint is not null)
                return;

            var baseUri = new Uri(dorcBaseApiUrl.TrimEnd('/') + "/", UriKind.Absolute);
            var refDataUrl = new Uri(baseUri, "ApiConfig").ToString();
            try
            {
                var trustedAuthority = ParseTrustedAuthority(_config.Authority);
                using var req = new HttpRequestMessage(HttpMethod.Get, refDataUrl);
                using var resp = await _http.SendAsync(req);
                resp.EnsureSuccessStatusCode();

                var root = await resp.Content.ReadFromJsonAsync<RefDataRoot>();
                if (root == null || string.IsNullOrWhiteSpace(root.OAuthAuthority))
                {
                    throw new InvalidOperationException("RefData root response did not contain OAuthAuthority.");
                }

                var discoveredAuthority = ParseTrustedAuthority(root.OAuthAuthority);
                if (!SameOriginAndTenant(trustedAuthority, discoveredAuthority) ||
                    !string.Equals(trustedAuthority.AbsolutePath.TrimEnd('/'), discoveredAuthority.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("DOrc API OAuth authority does not match the locally configured trusted authority.");

                var metadataUrl = new Uri(
                    $"{trustedAuthority.AbsoluteUri.TrimEnd('/')}/.well-known/openid-configuration",
                    UriKind.Absolute);
                using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, metadataUrl);
                using var metadataResponse = await _http.SendAsync(metadataRequest);
                metadataResponse.EnsureSuccessStatusCode();

                var metadata = await metadataResponse.Content.ReadFromJsonAsync<OpenIdConfiguration>();
                if (metadata == null || string.IsNullOrWhiteSpace(metadata.TokenEndpoint))
                {
                    throw new InvalidOperationException("OpenID configuration did not contain token_endpoint.");
                }

                var tokenEndpoint = new Uri(metadata.TokenEndpoint, UriKind.Absolute);
                if (!SameOriginAndTenant(trustedAuthority, tokenEndpoint) ||
                    !string.IsNullOrEmpty(tokenEndpoint.UserInfo) ||
                    !string.IsNullOrEmpty(tokenEndpoint.Query) ||
                    !string.IsNullOrEmpty(tokenEndpoint.Fragment) ||
                    !tokenEndpoint.AbsolutePath.Equals($"/{Tenant(trustedAuthority)}/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Discovered token endpoint does not match the locally configured trusted authority.");

                _tokenEndpoint = tokenEndpoint;
            }
            catch (Exception ex)
            {
                throw new ApplicationException(
                    $"Failed to discover OAuth token endpoint using DOrc API config at '{refDataUrl}'.",
                    ex);
            }
        }

        private static Uri ParseTrustedAuthority(string value)
        {
            var uri = new Uri(value, UriKind.Absolute);
            var segments = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
                segments.Length != 2 || string.IsNullOrWhiteSpace(segments[0]) ||
                segments[0].Contains('%') || segments[0].Equals("common", StringComparison.OrdinalIgnoreCase) ||
                segments[0].Equals("organizations", StringComparison.OrdinalIgnoreCase) ||
                segments[0].Equals("consumers", StringComparison.OrdinalIgnoreCase) ||
                !segments[1].Equals("v2.0", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("OAuth authority must be an HTTPS v2.0 URL for a specific tenant.");
            return uri;
        }

        private static string Tenant(Uri uri) => uri.AbsolutePath.Trim('/').Split('/')[0];

        private static bool SameOriginAndTenant(Uri authority, Uri endpoint) =>
            endpoint.Scheme == Uri.UriSchemeHttps &&
            string.Equals(authority.IdnHost, endpoint.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            authority.Port == endpoint.Port &&
            string.Equals(Tenant(authority), Tenant(endpoint), StringComparison.OrdinalIgnoreCase);

        public async ValueTask DisposeAsync()
        {
            _lock.Dispose();
            _http.Dispose();
            await Task.CompletedTask;
        }

        private sealed class RefDataRoot
        {
            public string? OAuthAuthority { get; set; }
        }

        private sealed class OpenIdConfiguration
        {
            [JsonPropertyName("token_endpoint")]
            public string? TokenEndpoint { get; set; }
        }

        private sealed class TokenResponse
        {
            [JsonPropertyName("access_token")]
            public string AccessToken { get; set; } = string.Empty;

            [JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }

            [JsonPropertyName("token_type")]
            public string TokenType { get; set; } = string.Empty;

            [JsonPropertyName("scope")]
            public string Scope { get; set; } = string.Empty;

        }
    }
}


