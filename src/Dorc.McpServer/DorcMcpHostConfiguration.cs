using Dorc.McpServer.Tools;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Server;

namespace Dorc.McpServer;

public static class DorcMcpHostConfiguration
{
    public const string McpScopeAuthorizationPolicy = "McpScopeAuthorizationPolicy";

    public static DorcApiOptions ResolveApiOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new DorcApiOptions();
        configuration.GetSection(DorcApiOptions.SectionName).Bind(options);

        var baseUrlEnv = configuration["DORC_API_BASE_URL"];
        if (!string.IsNullOrWhiteSpace(baseUrlEnv))
        {
            options.BaseUrl = baseUrlEnv.Trim();
        }

        var clientIdEnv = configuration["DORC_API_CLIENT_ID"];
        if (!string.IsNullOrWhiteSpace(clientIdEnv))
        {
            options.ClientId = clientIdEnv.Trim();
        }

        var clientSecretEnv = configuration["DORC_API_CLIENT_SECRET"];
        if (!string.IsNullOrWhiteSpace(clientSecretEnv))
        {
            options.ClientSecret = clientSecretEnv.Trim();
        }

        var scopeEnv = configuration["DORC_API_SCOPE"];
        if (!string.IsNullOrWhiteSpace(scopeEnv))
        {
            options.Scope = scopeEnv.Trim();
        }

        return options;
    }

    public static DorcMcpOptions ResolveMcpOptions(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new DorcMcpOptions();
        configuration.GetSection(DorcMcpOptions.SectionName).Bind(options);

        var readOnlyEnv = configuration["DORC_MCP_READ_ONLY"];
        if (bool.TryParse(readOnlyEnv, out var parsedReadOnly))
        {
            options.ReadOnly = parsedReadOnly;
        }

        var allowProdEnv = configuration["DORC_MCP_ALLOW_PROD"];
        if (bool.TryParse(allowProdEnv, out var parsedAllowProd))
        {
            options.AllowProd = parsedAllowProd;
        }

        var transportEnv = configuration["DORC_MCP_TRANSPORT"];
        if (!string.IsNullOrWhiteSpace(transportEnv))
        {
            options.Transport = transportEnv.Trim();
        }

        var endpointPathEnv = configuration["DORC_MCP_ENDPOINT_PATH"];
        if (!string.IsNullOrWhiteSpace(endpointPathEnv))
        {
            options.EndpointPath = endpointPathEnv.Trim();
        }

        var oauthAuthorityEnv = configuration["DORC_OAUTH_AUTHORITY"];
        if (!string.IsNullOrWhiteSpace(oauthAuthorityEnv))
        {
            options.OAuthAuthority = oauthAuthorityEnv.Trim();
        }

        var oauthResourceEnv = configuration["DORC_OAUTH_API_RESOURCE_NAME"];
        if (!string.IsNullOrWhiteSpace(oauthResourceEnv))
        {
            options.OAuthApiResourceName = oauthResourceEnv.Trim();
        }

        var oauthScopeEnv = configuration["DORC_OAUTH_API_GLOBAL_SCOPE"];
        if (!string.IsNullOrWhiteSpace(oauthScopeEnv))
        {
            options.OAuthApiGlobalScope = oauthScopeEnv.Trim();
        }

        return options;
    }

    public static bool IsHttpTransport(string? transport)
    {
        return string.Equals(transport, "Http", StringComparison.OrdinalIgnoreCase);
    }

    public static Uri ValidateHttpsBaseUri(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "DorcApi:BaseUrl (or DORC_API_BASE_URL) must be an absolute HTTPS URL.");
        }

        return uri;
    }

    public static HostApplicationBuilder CreateHostBuilder(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        ConfigureDorcMcpServices(builder.Services, builder.Configuration, useHttpTransport: false);
        return builder;
    }

    public static WebApplication CreateWebApplication(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        var mcpOptions = ConfigureDorcMcpServices(builder.Services, builder.Configuration, useHttpTransport: true);

        var app = builder.Build();
        var endpointPath = string.IsNullOrWhiteSpace(mcpOptions.EndpointPath)
            ? "/mcp"
            : mcpOptions.EndpointPath.Trim();

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMcp(endpointPath).RequireAuthorization(McpScopeAuthorizationPolicy);

        return app;
    }

    public static DorcMcpOptions ConfigureDorcMcpServices(
        IServiceCollection services,
        IConfiguration configuration,
        bool useHttpTransport)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var apiOptions = ResolveApiOptions(configuration);
        var mcpOptions = ResolveMcpOptions(configuration);

        Uri? validatedBaseUri = null;
        if (!string.IsNullOrWhiteSpace(apiOptions.BaseUrl))
        {
            validatedBaseUri = ValidateHttpsBaseUri(apiOptions.BaseUrl);
        }

        services.AddSingleton(apiOptions);
        services.AddSingleton(mcpOptions);
        services.AddSingleton<ProductionEnvironmentGuard>();

        services.AddHttpContextAccessor();
        services.AddTransient<CallerAuthorizationForwardingHandler>();
        services.AddHttpClient(OAuthTokenAcquirer.HttpClientName);
        services.AddSingleton<IOAuthTokenAcquirer>(sp =>
            new OAuthTokenAcquirer(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(OAuthTokenAcquirer.HttpClientName),
                sp.GetRequiredService<DorcApiOptions>()));
        services.AddTransient<BearerTokenRefreshingHandler>();

        var hasOAuthCredentials = !string.IsNullOrWhiteSpace(apiOptions.ClientId) ||
                                  !string.IsNullOrWhiteSpace(apiOptions.ClientSecret);

        var gatewayHttpBuilder = services.AddHttpClient<IDorcApiGateway, DorcApiGateway>((_, client) =>
        {
            if (validatedBaseUri is not null)
            {
                client.BaseAddress = validatedBaseUri;
            }
        });

        if (useHttpTransport)
        {
            gatewayHttpBuilder.AddHttpMessageHandler<CallerAuthorizationForwardingHandler>();
        }
        else if (hasOAuthCredentials)
        {
            gatewayHttpBuilder.AddHttpMessageHandler<BearerTokenRefreshingHandler>();
        }

        var toolJsonOptions = DorcJsonSerialization.CreateOptions();

        var mcpBuilder = services
            .AddMcpServer()
            .WithTools<DeploymentRequestTools>(toolJsonOptions)
            .WithTools<ProjectArtifactTools>(toolJsonOptions)
            .WithTools<EnvironmentCatalogTools>(toolJsonOptions)
            .WithTools<PropertyResolutionTools>(toolJsonOptions)
            .WithTools<TerraformCatalogTools>(toolJsonOptions)
            .WithTools<DaemonOperationsTools>(toolJsonOptions)
            .WithTools<DeploymentAnalyticsTools>(toolJsonOptions)
            .WithTools<DeploymentDefinitionTools>(toolJsonOptions)
            .WithTools<InfrastructureAuditTools>(toolJsonOptions)
            .WithTools<InfrastructureTopologyTools>(toolJsonOptions);

        if (useHttpTransport)
        {
            if (string.IsNullOrWhiteSpace(mcpOptions.OAuthAuthority) ||
                string.IsNullOrWhiteSpace(mcpOptions.OAuthApiResourceName) ||
                string.IsNullOrWhiteSpace(mcpOptions.OAuthApiGlobalScope))
            {
                throw new InvalidOperationException(
                    "HTTP MCP transport requires 'DorcMcp:OAuthAuthority', 'DorcMcp:OAuthApiResourceName', and 'DorcMcp:OAuthApiGlobalScope' to be configured.");
            }

            mcpBuilder.WithHttpTransport(options =>
            {
                options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
            });

            ConfigureMcpOAuth(services, mcpBuilder, mcpOptions);
        }
        else
        {
            mcpBuilder.WithStdioServerTransport();
        }

        if (mcpOptions.ReadOnly)
        {
            services.PostConfigure<McpServerOptions>(options =>
            {
                var mutatingTools = options.ToolCollection!
                    .Where(t => t.ProtocolTool.Annotations!.ReadOnlyHint != true)
                    .ToList();

                foreach (var tool in mutatingTools)
                {
                    options.ToolCollection!.Remove(tool);
                }
            });
        }

        return mcpOptions;
    }

    private static void ConfigureMcpOAuth(
        IServiceCollection services,
        IMcpServerBuilder mcpBuilder,
        DorcMcpOptions mcpOptions)
    {
        var authority = mcpOptions.OAuthAuthority.Trim();
        var trimmedAuthority = authority.TrimEnd('/');
        var resourceName = mcpOptions.OAuthApiResourceName.Trim();
        var requiredScope = mcpOptions.OAuthApiGlobalScope.Trim();

        mcpBuilder.AddAuthorizationFilters();

        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.Authority = authority;
                options.TokenValidationParameters = new()
                {
                    ValidateIssuer = true,
                    ValidIssuers = [authority, trimmedAuthority],
                    ValidateAudience = true,
                    ValidAudience = resourceName,
                    ValidateLifetime = true,
                    RoleClaimType = "role",
                    NameClaimType = "name"
                };
                options.MapInboundClaims = false;
            })
            .AddMcp(options =>
            {
                options.ResourceMetadata = new ProtectedResourceMetadata
                {
                    AuthorizationServers = { authority },
                    ScopesSupported = [requiredScope]
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(McpScopeAuthorizationPolicy, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                    context.User.FindAll("scope").Any(c =>
                        c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Contains(requiredScope, StringComparer.Ordinal)));
            });
        });
    }
}
