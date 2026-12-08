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
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Serilog;
using Serilog.Extensions.Logging;
using System.Reflection;
using System.Text.Json.Serialization;

const string dorcCorsRefDataPolicy = "DOrcCORSRefData";
const string apiScopeAuthorizationPolicy = "ApiGlobalScopeAuthorizationPolicy";

if (args.Length >= 2 && string.Equals(args[0], "--export-swagger", StringComparison.OrdinalIgnoreCase))
{
    var swaggerConfig = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AppSettings:OAuth2:Authority"] = "https://identityserver:5200",
            ["AppSettings:OAuth2:ApiGlobalScope"] = "dorc-api-np.manage"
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
    .AddEnvironmentVariables()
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

// Post-S-007 (HLPS Scope E): only OAuth is supported. Legacy Negotiate / WinAuth
// has been removed along with System.DirectoryServices (S-001). Customers must
// migrate AuthenticationScheme to "OAuth" in appsettings.json before upgrading;
// see docs/api-split/ for the Entra ID setup guide that S-010 publishes.
string? authenticationScheme = configurationSettings.GetAuthenticationScheme();
// Accept ONLY OAuth. The previous form rejected the two known-bad literals and let
// everything else through, so a null/blank/mis-cased value silently configured OAuth
// with a null Authority and failed on the first request instead of at startup — the
// very outcome this guard exists to prevent.
if (!string.Equals(authenticationScheme, ConfigAuthScheme.OAuth, StringComparison.Ordinal))
{
    var message =
        $"AuthenticationScheme '{authenticationScheme ?? "(not set)"}' is not supported. " +
        "Negotiate/WinAuth was removed in S-007 of the API-split work (issue #423). " +
        "Set AppSettings:AuthenticationScheme to 'OAuth' and configure an Entra ID app registration. " +
        "See docs/api-split/ for migration guidance.";

    // Serilog is configured above but this throws before builder.Build(), outside any
    // handler — under ANCM in-process hosting an unlogged throw surfaces only as a
    // generic 500.30, so the migration message never reaches the operator.
    Log.Fatal(message);
    Log.CloseAndFlush();
    throw new InvalidOperationException(message);
}

ConfigureOAuth(builder, configurationSettings, secretsReader);

builder.Services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();

static void ConfigureOAuth(WebApplicationBuilder builder, IConfigurationSettings configurationSettings, IConfigurationSecretsReader secretsReader, bool registerOwnReader = true)
{
    if (registerOwnReader)
    {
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
                },
                OnTokenValidated = context =>
                {
                    // Entra ID v2 tokens emit app roles in the "roles" claim whereas IdentityServer
                    // emits "role". Mirror "roles" into "role" so User.IsInRole(...) works with
                    // MapInboundClaims = false for both issuers.
                    if (context.Principal?.Identity is System.Security.Claims.ClaimsIdentity identity)
                    {
                        var entraRoles = identity.FindAll("roles").Select(c => c.Value).ToList();
                        foreach (var r in entraRoles)
                        {
                            if (!identity.HasClaim("role", r))
                            {
                                identity.AddClaim(new System.Security.Claims.Claim("role", r));
                            }
                        }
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
        // Define Authorization Policy (check for required scope [see 'dorcApiScope' constant])
        options.AddPolicy(apiScopeAuthorizationPolicy, policy =>
        {
            policy.RequireAuthenticatedUser();

            // In OAuth-only mode (Negotiate/WinAuth removed in S-007) every request is bearer.
            // Accept both IdentityServer ("scope") and Entra ID v2 ("scp") scope claims.
            policy.RequireAssertion(context =>
                context.User.FindAll("scope")
                    .Concat(context.User.FindAll("scp"))
                    .Any(c =>
                        c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(dorcApiGlobalScope)));
        });
    });
}

static void AddSwaggerGen(IServiceCollection services, IConfigurationSettings configurationSettings)
{
    string? authority = configurationSettings.GetOAuthAuthority();
    if (string.IsNullOrWhiteSpace(authority))
    {
        authority = "https://identityserver:5200";
    }
    string dorcApiGlobalScope = configurationSettings.GetOAuthApiGlobalScope();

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
                    AuthorizationUrl = new Uri($"{authority}/connect/authorize"),
                    TokenUrl = new Uri($"{authority}/connect/token"),
                    Scopes = new Dictionary<string, string>
                    {
                        { dorcApiGlobalScope, "Access to DORC API" }
                    }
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
                new[] { dorcApiGlobalScope }
            }
        });

        // Ensure enums are serialized as strings in OpenAPI spec to match JsonStringEnumConverter behavior
        options.SchemaFilter<EnumSchemaFilter>();
    });
}

// Windows-worker client (HLPS-api-split D-1/D-3, SPEC-S-003). Enabled flag controls
// which IWindowsWorkerClient implementation is registered. On Linux installs (or any
// install where the worker isn't deployed) the null impl throws WorkerUnavailableException
// from every method, and WorkerUnavailableExceptionFilter renders the documented 503 body.
var workerEnabled = builder.Configuration.GetValue<bool>("WindowsWorker:Enabled");
if (workerEnabled)
{
    var sharedKey = builder.Configuration["WindowsWorker:SharedKey"];
    if (string.IsNullOrWhiteSpace(sharedKey))
    {
        throw new InvalidOperationException(
            "WindowsWorker:Enabled=true but WindowsWorker:SharedKey is missing or blank.");
    }

    var url = builder.Configuration["WindowsWorker:Url"];
    if (string.IsNullOrWhiteSpace(url))
    {
        throw new InvalidOperationException("WindowsWorker:Enabled=true but WindowsWorker:Url is missing");
    }

    if (!Uri.TryCreate(url, UriKind.Absolute, out var workerUri)
        || (workerUri.Scheme != Uri.UriSchemeHttp && workerUri.Scheme != Uri.UriSchemeHttps)
        || !workerUri.IsLoopback
        || workerUri.HostNameType == UriHostNameType.IPv6)
    {
        throw new InvalidOperationException(
            $"WindowsWorker:Url must be an IPv4 loopback http(s) address (got '{url}').");
    }

    var workerBaseAddress = new Uri(workerUri.GetLeftPart(UriPartial.Authority) + "/");

    builder.Services.AddTransient<WorkerKeyDelegatingHandler>();
    builder.Services
        .AddHttpClient<IWindowsWorkerClient, HttpWindowsWorkerClient>(client =>
        {
            client.BaseAddress = workerBaseAddress;
            // Daemon restart waits up to 30s for Stop plus 30s for Start before re-probing,
            // so the worker client timeout must exceed 60s to avoid returning 503 mid-restart.
            client.Timeout = TimeSpan.FromSeconds(90);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false
        })
        .RedactLoggedHeaders(new[] { WorkerKeyDelegatingHandler.HeaderName })
        .AddHttpMessageHandler<WorkerKeyDelegatingHandler>();
}
else
{
    builder.Services.AddSingleton<IWindowsWorkerClient, WorkerUnavailableClient>();
}

builder.Services
    .AddControllers(opts =>
    {
        opts.OutputFormatters.RemoveType<StringOutputFormatter>(); // never return plain text
        opts.Filters.Add<WorkerUnavailableExceptionFilter>();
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
    c.OAuthScopes(configurationSettings.GetOAuthApiGlobalScope());
});
app.UseExceptionHandler(_ => { }); // empty lambda is required until https://github.com/dotnet/aspnetcore/issues/51888 is fixed
app.UseCors(dorcCorsRefDataPolicy);

//app.UseHsts();
//app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }))
    .AllowAnonymous();

// All controllers and SignalR hubs require the OAuth scope. Negotiate/WinAuth was removed in S-007.
app.MapControllers().RequireAuthorization(apiScopeAuthorizationPolicy);
app.MapHub<DeploymentsHub>("/hubs/deployments").RequireAuthorization(apiScopeAuthorizationPolicy);

app.Run();

public partial class Program { }