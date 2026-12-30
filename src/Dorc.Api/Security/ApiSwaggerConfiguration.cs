using Dorc.Core.Configuration;
using Dorc.Core.Security;
using Dorc.Api.Services;
using Microsoft.OpenApi.Models;

namespace Dorc.Api.Security;

internal static class ApiSwaggerConfiguration
{
    internal static bool ShouldConfigureOAuth(string? authenticationScheme)
    {
        return authenticationScheme is ConfigAuthScheme.OAuth or ConfigAuthScheme.Both;
    }

    internal static void AddSwaggerGen(IServiceCollection services, IConfigurationSettings configurationSettings, bool configureOAuth)
    {
        string? authority = null;
        string[] configuredScopes = [];
        string? apiScope = null;
        Dictionary<string, string>? scopeDescriptions = null;

        if (configureOAuth)
        {
            authority = configurationSettings.GetOAuthAuthority();
            if (string.IsNullOrWhiteSpace(authority))
            {
                throw new InvalidOperationException("OAuth2:Authority must be configured for Swagger.");
            }

            configuredScopes = GetOAuthUiScopes(configurationSettings);
            var globalScope = configurationSettings.GetOAuthApiGlobalScope();
            if (string.IsNullOrWhiteSpace(globalScope))
            {
                throw new InvalidOperationException("OAuth2:ApiGlobalScope must be configured for Swagger.");
            }

            apiScope = configuredScopes.FirstOrDefault(scope =>
                scope.Equals(globalScope, StringComparison.Ordinal) ||
                scope.EndsWith($"/{globalScope}", StringComparison.Ordinal));
            if (apiScope == null)
            {
                throw new InvalidOperationException(
                    $"OAuth2:UiRequestedScopes must include the configured API scope ending in '/{globalScope}'.");
            }

            scopeDescriptions = configuredScopes.ToDictionary(
                scope => scope,
                scope => scope.Equals(apiScope, StringComparison.Ordinal)
                    ? "Access to DORC API"
                    : "OpenID Connect sign-in");
        }

        services.AddSwaggerGen(options =>
        {
            options.EnableAnnotations();
            if (configureOAuth)
            {
                options.AddSecurityDefinition("oauth2", new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.OAuth2,
                    Flows = new OpenApiOAuthFlows
                    {
                        AuthorizationCode = new OpenApiOAuthFlow
                        {
                            AuthorizationUrl = BuildEntraOAuthEndpoint(authority!, "authorize"),
                            TokenUrl = BuildEntraOAuthEndpoint(authority!, "token"),
                            Scopes = scopeDescriptions!
                        }
                    }
                });

                options.AddSecurityRequirement(new OpenApiSecurityRequirement
                {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "oauth2"
                            }
                        },
                        new[] { apiScope! }
                    }
                });
            }

            options.SchemaFilter<EnumSchemaFilter>();
        });
    }

    internal static string[] GetOAuthUiScopes(IConfigurationSettings configurationSettings)
    {
        return (configurationSettings.GetOAuthUiRequestedScopes() ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static Uri BuildEntraOAuthEndpoint(string authority, string endpoint)
    {
        var authorityUri = new Uri(authority, UriKind.Absolute);
        var tenantPath = authorityUri.AbsolutePath.TrimEnd('/');
        const string versionSuffix = "/v2.0";
        if (tenantPath.EndsWith(versionSuffix, StringComparison.OrdinalIgnoreCase))
        {
            tenantPath = tenantPath[..^versionSuffix.Length];
        }

        var endpointUri = new UriBuilder(authorityUri)
        {
            Path = $"{tenantPath}/oauth2/v2.0/{endpoint}",
            Query = string.Empty,
            Fragment = string.Empty
        };
        return endpointUri.Uri;
    }
}
