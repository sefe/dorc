using AspNetCoreRateLimit;
using Dorc.Api.Events;
using Dorc.Api.Interfaces;
using Dorc.Api.Security;
using Dorc.Api.Services;
using Dorc.Core.AzureStorageAccount;
using Dorc.Core.BuildServer;
using Dorc.Core.Configuration;
using Dorc.Core.Interfaces;
using Dorc.Core.Lamar;
using Dorc.Core.Security;
using Dorc.Core.VariableResolution;
using Dorc.Kafka.Client.DependencyInjection;
using Dorc.Kafka.ErrorLog.DependencyInjection;
using Dorc.Kafka.Events.DependencyInjection;
using Dorc.OpenSearchData;
using Dorc.PersistentData;
using Dorc.PersistentData.Contexts;
using Lamar.Microsoft.DependencyInjection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Serilog;
using Serilog.Extensions.Logging;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Serialization;

const string dorcCorsRefDataPolicy = "DOrcCORSRefData";
const string apiScopeAuthorizationPolicy = "ApiGlobalScopeAuthorizationPolicy";
const string signalRHubAuthorizationPolicy = "SignalRHubAuthorizationPolicy";
const string apiApplicationRole = "Dorc.Api.Access";
const string monitorPublisherApplicationRole = "Dorc.Monitor.Publish";

if (args.Length >= 2 && string.Equals(args[0], "--export-swagger", StringComparison.OrdinalIgnoreCase))
{
    var swaggerConfig = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSettings:OAuth2:Authority"] = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0",
            ["AppSettings:OAuth2:UiRequestedScopes"] = "openid profile email offline_access api://22222222-2222-2222-2222-222222222222/dorc.manage",
            ["AppSettings:OAuth2:ApiGlobalScope"] = "dorc.manage"
        })
        .Build();
    var swaggerSettings = new ConfigurationSettings(swaggerConfig);
    var swaggerBuilder = WebApplication.CreateBuilder();
    swaggerBuilder.Services
        .AddControllers(opts =>
        {
            opts.OutputFormatters.RemoveType<StringOutputFormatter>();
        })
        .AddJsonOptions(opts =>
        {
            opts.JsonSerializerOptions.PropertyNamingPolicy = null;
            opts.JsonSerializerOptions.MaxDepth = 64;
            opts.JsonSerializerOptions.IncludeFields = true;
            opts.JsonSerializerOptions.Converters.Add(new ExceptionJsonConverter());
            opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            opts.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        });
    swaggerBuilder.Services.AddEndpointsApiExplorer();
    AddSwaggerGen(swaggerBuilder.Services, swaggerSettings);

    await using var swaggerApp = swaggerBuilder.Build();
    var swaggerProvider = swaggerApp.Services.GetRequiredService<Swashbuckle.AspNetCore.Swagger.ISwaggerProvider>();
    var doc = swaggerProvider.GetSwagger("v1");
    await using var stringWriter = new StringWriter();
    var jsonWriter = new Microsoft.OpenApi.Writers.OpenApiJsonWriter(stringWriter);
    doc.SerializeAsV3(jsonWriter);
    var json = stringWriter.ToString().Replace("\r\n", "\n");
    if (!json.EndsWith('\n'))
    {
        json += "\n";
    }
    var outputPath = Path.GetFullPath(args[1]);
    var outputDir = Path.GetDirectoryName(outputPath);
    if (!string.IsNullOrEmpty(outputDir) && !Directory.Exists(outputDir) && !Path.IsPathRooted(args[1]))
    {
        var siblingWebPath = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", "dorc-web", args[1]));
        var siblingWebDir = Path.GetDirectoryName(siblingWebPath);
        if (!string.IsNullOrEmpty(siblingWebDir) && Directory.Exists(siblingWebDir))
        {
            outputPath = siblingWebPath;
        }
    }
    await File.WriteAllTextAsync(outputPath, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTransient<Dorc.PersistentData.Sources.DeploymentDefinitions>();
builder.Services.AddTransient<Dorc.PersistentData.Sources.Interfaces.IDeploymentDefinitions, Dorc.PersistentData.Sources.DeploymentDefinitions>();
var configBuilder = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")
    .AddJsonFile("loggerSettings.json", optional:false, reloadOnChange: true)
    .AddConfiguration(builder.Configuration)
    .Build();

var configurationSettings = new ConfigurationSettings(configBuilder);

#region Logging Configuration
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
Log.Logger = new LoggerConfiguration()
    .Enrich.WithThreadId()
    .ReadFrom.Configuration(configBuilder)
    .CreateLogger();
builder.Logging.AddSerilog(Log.Logger);

var otlpEndpoint = configBuilder.GetValue<string>("OpenTelemetry:OtlpEndpoint");
if (!string.IsNullOrEmpty(otlpEndpoint))
{
    builder.Logging.AddOpenTelemetry(logging =>
    {
        logging.SetResourceBuilder(ResourceBuilder.CreateDefault()
            .AddService("Dorc.Api", serviceVersion: Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0")
            .AddAttributes(new Dictionary<string, object>
            {
                ["service.namespace"] = "DOrc",
                ["deployment.environment"] = configurationSettings.GetEnvironment(),
                ["host.name"] = Environment.MachineName
            }));

        logging.AddOtlpExporter(options =>
        {
            options.Endpoint = new Uri(otlpEndpoint);
        });
    });

    // Export the Kafka consumer lag/state meter alongside logs. Operators
    // wiring an OTLP collector get consumer lag dashboards for free.
    builder.Services.AddOpenTelemetry().WithMetrics(metrics =>
    {
        metrics.SetResourceBuilder(ResourceBuilder.CreateDefault()
            .AddService("Dorc.Api", serviceVersion: Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0")
            .AddAttributes(new Dictionary<string, object>
            {
                ["service.namespace"] = "DOrc",
                ["deployment.environment"] = configurationSettings.GetEnvironment(),
                ["host.name"] = Environment.MachineName
            }));

        metrics.AddMeter(Dorc.Kafka.Client.Observability.KafkaConsumerMetrics.MeterName);
        metrics.AddOtlpExporter(options =>
        {
            options.Endpoint = new Uri(otlpEndpoint);
        });
    });
}
#endregion

// Create logger factory early for secrets reader
var secretsReaderLogger = new SerilogLoggerFactory()
        .CreateLogger<OnePasswordSecretsReader>();
var secretsReader = new OnePasswordSecretsReader(configurationSettings, secretsReaderLogger);

builder.Services.AddSingleton<IConfigurationSecretsReader>(secretsReader);

var allowedCorsLocations = configurationSettings.GetAllowedCorsLocations();

builder.Services.AddCors(options =>
{
    options.AddPolicy(dorcCorsRefDataPolicy,
        policy =>
        {
            if (allowedCorsLocations != null)
            {
                policy.WithOrigins(allowedCorsLocations)
                    .AllowAnyMethod()
                    .AllowAnyHeader().AllowCredentials();
            }
        });
});

string? authenticationScheme = configurationSettings.GetAuthenticationScheme();
switch (authenticationScheme)
{
    case ConfigAuthScheme.OAuth:
        ConfigureOAuth(builder, configurationSettings, secretsReader);
        break;
    case ConfigAuthScheme.WinAuth:
        ConfigureWinAuth(builder);
        break;
    case ConfigAuthScheme.Both:
        ConfigureBoth(builder, configurationSettings, secretsReader);
        break;
    default:
        ConfigureWinAuth(builder);
        break;
}

static void ConfigureWinAuth(WebApplicationBuilder builder, bool registerOwnReader = true)
{
    if (registerOwnReader)
    {
        builder.Services.AddTransient<IClaimsPrincipalReader, WinAuthClaimsPrincipalReader>();
    }

    builder.Services
        .AddSingleton<IHttpContextAccessor, HttpContextAccessor>()
        .AddTransient<IClaimsTransformation, ClaimsTransformer>()
        .AddAuthentication(NegotiateDefaults.AuthenticationScheme)
        .AddNegotiate();
}

static void ConfigureOAuth(WebApplicationBuilder builder, IConfigurationSettings configurationSettings, IConfigurationSecretsReader secretsReader, bool registerOwnReader = true)
{
    if (registerOwnReader)
    {
        builder.Services.AddTransient(ctx => ctx.GetService<IUserGroupsReaderFactory>().GetOAuthUserGroupsReader());
        builder.Services.AddTransient<IClaimsPrincipalReader, OAuthClaimsPrincipalReader>();
    }

    string? authority = configurationSettings.GetOAuthAuthority();
    string dorcApiResourceName = configurationSettings.GetOAuthApiResourceName();
    string dorcApiGlobalScope = configurationSettings.GetOAuthApiGlobalScope();

    // Get DORC API secret from secrets manager
    string dorcApiSecret = secretsReader.GetDorcApiSecret();

    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Authority = authority;
            options.TokenValidationParameters = new()
            {
                ValidateIssuer = true,
                ValidIssuer = authority,
                ValidateAudience = true,
                ValidAudience = dorcApiResourceName,
                ValidateLifetime = true,
                RoleClaimType = "role",
                NameClaimType = "name"
            };
            options.MapInboundClaims = false;
            options.ForwardDefaultSelector = ReferenceTokenSelector.ForwardReferenceToken();

            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    // Support SignalR WebSocket / SSE where token is passed as query string
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;
                    if (!string.IsNullOrEmpty(accessToken) &&
                        path.StartsWithSegments("/hubs"))
                    {
                        context.Token = accessToken;
                    }
                    return Task.CompletedTask;
                }
            };
        })
        // Enabling Reference tokens
        .AddOAuth2Introspection("introspection", options =>
        {
            options.Authority = authority;
            // this maps to the "API resource" name and secret
            options.ClientId = dorcApiResourceName;
            options.ClientSecret = dorcApiSecret;
            options.NameClaimType = "name";
            options.TokenRetriever = request =>
            {
                var headerToken = IdentityModel.AspNetCore.OAuth2Introspection.TokenRetrieval.FromAuthorizationHeader()(request);
                if (!string.IsNullOrEmpty(headerToken))
                {
                    return headerToken;
                }

                if (request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase))
                {
                    return IdentityModel.AspNetCore.OAuth2Introspection.TokenRetrieval.FromQueryString("access_token")(request);
                }

                return null;
            };
        });

    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy(apiScopeAuthorizationPolicy, policy =>
        {
            policy.RequireAuthenticatedUser();

            policy.RequireAssertion(context =>
            {
                return IsWindowsAuthenticatedRequest(context, registerOwnReader) ||
                       HasDelegatedApiScope(context.User, dorcApiGlobalScope) ||
                       context.User.FindAll("roles").Any(c => c.Value == apiApplicationRole);
            });
        });

        options.AddPolicy(signalRHubAuthorizationPolicy, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context =>
            {
                return IsWindowsAuthenticatedRequest(context, registerOwnReader) ||
                       HasDelegatedApiScope(context.User, dorcApiGlobalScope) ||
                       context.User.FindAll("roles").Any(c =>
                           c.Value == apiApplicationRole || c.Value == monitorPublisherApplicationRole);
            });
        });
    });

    static bool IsWindowsAuthenticatedRequest(AuthorizationHandlerContext context, bool registerOwnReader)
    {
        return !registerOwnReader &&
               context.Resource is HttpContext httpContext &&
               httpContext.GetAuthenticationScheme() != JwtBearerDefaults.AuthenticationScheme;
    }

    static bool HasDelegatedApiScope(ClaimsPrincipal user, string requiredScope)
    {
        return user.FindAll("scp").Any(claim =>
            claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(requiredScope));
    }
}

static void ConfigureBoth(WebApplicationBuilder builder, IConfigurationSettings configurationSettings, IConfigurationSecretsReader secretsReader)
{
    builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
    builder.Services.AddTransient<IClaimsPrincipalReader, ClaimsPrincipalReaderFactory>();

    ConfigureWinAuth(builder, false);
    ConfigureOAuth(builder, configurationSettings, secretsReader, false);

    // Add a Policy Scheme to dynamically select the authentication scheme
    builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = "DynamicScheme";
        options.DefaultChallengeScheme = "DynamicScheme";
    })
    .AddPolicyScheme("DynamicScheme", "Dynamic Authentication Scheme", options =>
    {
        options.ForwardDefaultSelector = context => context.GetAuthenticationScheme();
    });
}

static void AddSwaggerGen(IServiceCollection services, IConfigurationSettings configurationSettings)
{
    string? authority = configurationSettings.GetOAuthAuthority();
    if (string.IsNullOrWhiteSpace(authority))
    {
        throw new InvalidOperationException("OAuth2:Authority must be configured for Swagger.");
    }
    var configuredScopes = GetOAuthUiScopes(configurationSettings);
    var globalScope = configurationSettings.GetOAuthApiGlobalScope();
    if (string.IsNullOrWhiteSpace(globalScope))
    {
        throw new InvalidOperationException("OAuth2:ApiGlobalScope must be configured for Swagger.");
    }

    var apiScope = configuredScopes.FirstOrDefault(scope =>
        scope.Equals(globalScope, StringComparison.Ordinal) ||
        scope.EndsWith($"/{globalScope}", StringComparison.Ordinal));
    if (apiScope == null)
    {
        throw new InvalidOperationException(
            $"OAuth2:UiRequestedScopes must include the configured API scope ending in '/{globalScope}'.");
    }

    var scopeDescriptions = configuredScopes.ToDictionary(
        scope => scope,
        scope => scope.Equals(apiScope, StringComparison.Ordinal)
            ? "Access to DORC API"
            : "OpenID Connect sign-in");

    services.AddSwaggerGen(options =>
    {
        options.EnableAnnotations();
        // Always configure OAuth2 for Swagger UI regardless of auth scheme
        options.AddSecurityDefinition("oauth2", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.OAuth2,
            Flows = new OpenApiOAuthFlows
            {
                AuthorizationCode = new OpenApiOAuthFlow
                {
                    AuthorizationUrl = BuildEntraOAuthEndpoint(authority, "authorize"),
                    TokenUrl = BuildEntraOAuthEndpoint(authority, "token"),
                    Scopes = scopeDescriptions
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
                new[] { apiScope }
            }
        });

        // Ensure enums are serialized as strings in OpenAPI spec to match JsonStringEnumConverter behavior
        options.SchemaFilter<EnumSchemaFilter>();
    });
}

static string[] GetOAuthUiScopes(IConfigurationSettings configurationSettings)
{
    return (configurationSettings.GetOAuthUiRequestedScopes() ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

static Uri BuildEntraOAuthEndpoint(string authority, string endpoint)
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

builder.Services
    .AddControllers(opts =>
    {
        opts.OutputFormatters.RemoveType<StringOutputFormatter>(); // never return plain text
        //opts.Filters.Add(new RequireHttpsAttribute());
    })
    .AddJsonOptions(opts =>
    {
        opts.JsonSerializerOptions.PropertyNamingPolicy = null;
        opts.JsonSerializerOptions.MaxDepth = 64;
        opts.JsonSerializerOptions.IncludeFields = true;
        opts.JsonSerializerOptions.Converters.Add(new ExceptionJsonConverter());
        opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opts.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddEndpointsApiExplorer();
AddSwaggerGen(builder.Services, configurationSettings);
builder.Services.AddExceptionHandler<DefaultExceptionHandler>()
    .ConfigureHttpJsonOptions(opts => opts.SerializerOptions.PropertyNamingPolicy = null);

// SignalR configuration
var signalRService = builder.Services.AddSignalR();
if (configBuilder.GetValue<bool>("Azure:SignalR:IsUseAzureSignalR"))
{
    signalRService.AddAzureSignalR(conf =>
    {
        conf.ApplicationName = configurationSettings.GetEnvironment(true);
    });
}
// Direct (SignalR-only) publisher: registered as a concrete service so the
// S-007 fallback adapter can inject it, AND exposed as IDeploymentEventsPublisher
// (backcompat default). The Kafka-substrate extension below will Replace the
// interface mapping when Kafka mode is active.
// Singletons throughout this cluster: all underlying dependencies
// (IHubContext, group tracker) are singletons, and the Kafka-substrate
// publisher that injects IFallbackDeploymentEventPublisher is itself a
// singleton — a scoped registration here would be a captive dependency
// (and fails ValidateOnBuild in Development).
builder.Services.AddSingleton<DirectDeploymentEventPublisher>();
builder.Services.AddSingleton<IDeploymentEventsPublisher>(sp =>
    sp.GetRequiredService<DirectDeploymentEventPublisher>());
builder.Services.AddSingleton<Dorc.Core.Interfaces.IFallbackDeploymentEventPublisher,
    Dorc.Api.Events.FallbackDeploymentEventPublisher>();
builder.Services.AddSingleton<IDeploymentSubscriptionsGroupTracker, DeploymentSubscriptionsGroupTracker>();

// Terraform stock-template catalog. Manifest YAMLs are published from the
// private dorc-terraform-modules repository and delivered at install time to
// the directory named by Terraform:Catalog:ManifestsDirectory (MSI property
// DORC.TERRAFORM.CATALOG.MANIFESTS.DIRECTORY). When unset the API falls back
// to a stock-modules-manifests/ directory beside the binaries. The runner
// also reads its own catalog binding; this binding is for
// the API surface that exposes templates to the dorc-web UI.
builder.Services.AddSingleton<Dorc.Terraform.Catalog.IParameterValidator, Dorc.Terraform.Catalog.ParameterValidator>();
builder.Services.AddSingleton<Dorc.Terraform.Catalog.ITemplateCatalog>(sp =>
{
    var configured = configBuilder.GetValue<string>("Terraform:Catalog:ManifestsDirectory");
    var dir = string.IsNullOrWhiteSpace(configured)
        ? Path.Join(AppContext.BaseDirectory, "stock-modules-manifests")
        : configured;
    var logger = sp.GetRequiredService<ILogger<Dorc.Terraform.Catalog.GitTemplateCatalog>>();
    if (!Directory.Exists(dir))
    {
        logger.LogWarning(
            "Terraform catalog manifests directory '{ManifestsDirectory}' does not exist; the module catalog will be empty until manifests are delivered there.",
            dir);
    }
    return new Dorc.Terraform.Catalog.GitTemplateCatalog(dir, logger);
});
// Master Kafka switch. When false, the API skips Kafka producer / consumer
// wiring and IDeploymentEventsPublisher resolves to the
// DirectDeploymentEventPublisher registered above (SignalR-only path).
// Default true per the migration intent (this PR replaces RabbitMQ with
// Kafka). Operators upgrading an existing install can either ship a
// Kafka:Enabled=false override or rely on the empty-BootstrapServers
// startup-validation fallback below to skip Kafka without crashing.
// Upgrade-safety gate shared with the Monitor host (Dorc.Kafka.Client KafkaStartupGate):
// if Kafka is enabled but a required setting is missing, fall back cleanly rather
// than crash at DI resolution. Runs in SignalR-only fallback mode when false.
// The fallback report goes through Serilog (configured above), NOT the
// console: under IIS/Windows-service hosting there is no attached console,
// so a Console.WriteLine here is discarded and operators get no trace of
// why the Kafka substrate is off.
var kafkaEnabledApi = Dorc.Kafka.Client.Configuration.KafkaStartupGate.IsKafkaEnabled(
    builder.Configuration, "SignalR-only fallback mode",
    message => Log.Warning("{KafkaStartupGateMessage}", message));
if (kafkaEnabledApi)
{
    builder.Services.AddSingleton<Dorc.Kafka.Events.Publisher.IDeploymentResultBroadcaster,
        Dorc.Api.Events.SignalRDeploymentResultBroadcaster>();
    builder.Services.AddDorcKafkaClient(builder.Configuration);
    builder.Services.AddDorcKafkaAvro(builder.Configuration);
    builder.Services.AddDorcKafkaErrorLog(builder.Configuration);
    // Azure SignalR Service delivers hub sends service-wide, so the
    // per-replica fan-out consumer design would broadcast every event
    // N× per client. Shared/competing consumer group in that mode.
    builder.Services.AddDorcKafkaResultsStatusSubstrate(
        builder.Configuration,
        useSharedConsumerGroup: builder.Configuration.GetValue("Azure:SignalR:IsUseAzureSignalR", false));
}

builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddTransient<GitHubRetryHandler>();
builder.Services.AddHttpClient("GitHubActions", client =>
{
    client.DefaultRequestHeaders.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("DORC", "1.0"));
    client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<GitHubRetryHandler>();
builder.Services.AddTransient<IConfigurationRoot>(_ => configBuilder);
builder.Services.AddTransient<IConfigurationSettings, ConfigurationSettings>(_ => configurationSettings);
builder.Services.AddTransient<IAzureStorageAccountWorker, AzureStorageAccountWorker>();

builder.Host.UseLamar((context, registry) =>
{
    registry.IncludeRegistry<OpenSearchDataRegistry>();
    registry.IncludeRegistry<PersistentDataRegistry>();
    registry.IncludeRegistry<CoreRegistry>();
    registry.IncludeRegistry<ApiRegistry>();

    registry.AddScoped<IBundledRequestVariableLoader, BundledRequestVariableLoader>();
    registry.AddKeyedTransient<IVariableResolver, VariableResolver>("VariableResolver");
    registry.AddKeyedTransient<IVariableResolver, BundledRequestVariableResolver>("BundledRequestVariableResolver");

    registry.AddControllers();
});

var cxnString = configurationSettings.GetDorcConnectionString();
builder.Services.AddScoped<DeploymentContext>(_ => new DeploymentContext(cxnString));

// Enable throttling
builder.Services.AddOptions();
builder.Services.Configure<IpRateLimitOptions>(builder.Configuration.GetSection("IpRateLimiting"));
builder.Services.Configure<IpRateLimitPolicies>(builder.Configuration.GetSection("IpRateLimitPolicies"));
builder.Services.AddSingleton<IIpPolicyStore, MemoryCacheIpPolicyStore>();
builder.Services.AddSingleton<IRateLimitCounterStore, MemoryCacheRateLimitCounterStore>();
builder.Services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();
builder.Services.AddInMemoryRateLimiting();

//builder.Services.AddHttpsRedirection(options =>
//{
//    options.RedirectStatusCode = (int)HttpStatusCode.PermanentRedirect;
//    options.HttpsPort = 7159;
//});

//builder.Services.AddHsts(options =>
//{
//    options.Preload = true;
//    options.IncludeSubDomains = true;
//    options.MaxAge = TimeSpan.FromDays(60);
//});

var app = builder.Build();

app.UseIpRateLimiting();

app.UseStaticFiles();
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.InjectStylesheet("/swagger-dark.css?v=2");
    c.InjectJavascript("/swagger-theme.js?v=2");
    c.OAuthClientId(configurationSettings.GetOAuthUiClientId());
    c.OAuthAppName("DORC API");
    c.OAuthUsePkce();
    c.OAuthScopes(GetOAuthUiScopes(configurationSettings));
});
app.UseExceptionHandler(_ => { }); // empty lambda is required until https://github.com/dotnet/aspnetcore/issues/51888 is fixed
app.UseCors(dorcCorsRefDataPolicy);

//app.UseHsts();
//app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<WinAuthLoggingMiddleware>();

var endpointConventionBuilder = app.MapControllers();
var hubEndpointBuilder = app.MapHub<DeploymentsHub>("/hubs/deployments");
// Enforce Authorization Policy [see constant 'apiScopeAuthorizationPolicy'] on all the
// Controllers and SignalR Hubs. This must cover ConfigAuthScheme.Both as well as OAuth: Both is the distinct
// string "OAuth+WinAuth", so an exact match against OAuth alone silently skipped the policy
// and left bearer tokens unchecked for scope in combined mode. The policy itself exempts
// Windows-authenticated requests, so applying it in Both mode does not deny them. This only
// attaches authorization to an already configured mode; it does not register or enable
// Windows authentication.
if (authenticationScheme is ConfigAuthScheme.OAuth or ConfigAuthScheme.Both)
{
    endpointConventionBuilder.RequireAuthorization(apiScopeAuthorizationPolicy);
    hubEndpointBuilder.RequireAuthorization(signalRHubAuthorizationPolicy);
}
else
{
    hubEndpointBuilder.RequireAuthorization();
}

app.Run();

public partial class Program { }