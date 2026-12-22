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
            _http = handler == null ? new HttpClient() : new HttpClient(handler);
        }

        public async Task<string> GetTokenAsync()
        {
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

                using HttpResponseMessage response;
                try
                {
                    response = await _http.PostAsync(_tokenEndpoint, form);
                }
                catch (Exception ex)
                {
                    throw new ApplicationException($"Network error calling token endpoint '{_tokenEndpoint}'", ex);
                }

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

            var baseUri = new Uri(dorcBaseApiUrl, UriKind.Absolute);
            var refDataUrl = new Uri(baseUri, "ApiConfig").ToString();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, refDataUrl);
                using var resp = await _http.SendAsync(req);
                resp.EnsureSuccessStatusCode();

                var root = await resp.Content.ReadFromJsonAsync<RefDataRoot>();
                if (root == null || string.IsNullOrWhiteSpace(root.OAuthAuthority))
                {
                    throw new InvalidOperationException("RefData root response did not contain OAuthAuthority.");
                }

                var authority = new Uri(root.OAuthAuthority, UriKind.Absolute);
                var metadataUrl = new Uri(
                    $"{authority.AbsoluteUri.TrimEnd('/')}/.well-known/openid-configuration",
                    UriKind.Absolute);
                using var metadataRequest = new HttpRequestMessage(HttpMethod.Get, metadataUrl);
                using var metadataResponse = await _http.SendAsync(metadataRequest);
                metadataResponse.EnsureSuccessStatusCode();

                var metadata = await metadataResponse.Content.ReadFromJsonAsync<OpenIdConfiguration>();
                if (metadata == null || string.IsNullOrWhiteSpace(metadata.TokenEndpoint))
                {
                    throw new InvalidOperationException("OpenID configuration did not contain token_endpoint.");
                }

                _tokenEndpoint = new Uri(metadata.TokenEndpoint, UriKind.Absolute);
            }
            catch (Exception ex)
            {
                throw new ApplicationException(
                    $"Failed to discover OAuth token endpoint using DOrc API config at '{refDataUrl}'.",
                    ex);
            }
        }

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


