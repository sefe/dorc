using Dorc.Api.WindowsWorker;
using Dorc.Api.WindowsWorker.Authentication;
using Dorc.Api.WindowsWorker.Services;

var app = Program.BuildWorkerApp(args);
app.Run();

// Exposed as partial so WebApplicationFactory<Program> and real-Kestrel tests can exercise startup.
public partial class Program
{
    public static WebApplication BuildWorkerApp(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        // U-12 decision (S-008): the worker is hosted as a Windows Service — matching the DOrc
        // Monitor model, no IIS dependency. No-op when launched from a console.
        builder.Host.UseWindowsService(options => options.ServiceName = "DorcApiWindowsWorker");

        var port = builder.Configuration.GetValue<int?>("WindowsWorker:Port") ?? 5005;
        // Clear ASPNETCORE_URLS, ignore HTTP_PORTS/HTTPS_PORTS via PreferHostingUrls(false), and replace
        // Kestrel's default configuration loader so Kestrel:Endpoints cannot add an off-host listener.
        builder.WebHost.UseUrls();
        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(opts =>
        {
            opts.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            // Loopback-only bind — the security boundary in HLPS D-3's threat model.
            opts.Listen(System.Net.IPAddress.Loopback, port);
        });

        builder.Services.AddControllers();
        builder.Services.AddHealthChecks();
        builder.Services.AddSingleton<IDaemonServiceOperations, DaemonServiceOperations>();
        builder.Services.AddSingleton<IRemoteServerOperatingSystemReader, RemoteRegistryOperatingSystemReader>();
        builder.Services.AddSingleton<ServiceAccountImpersonator>();
        builder.Services.AddSingleton<Dorc.Core.Interfaces.ISqlUserPasswordReset, Dorc.Core.SqlUserPasswordReset>();

        builder.Services
            .AddAuthentication(WorkerKeyAuthenticationOptions.SchemeName)
            .AddScheme<WorkerKeyAuthenticationOptions, WorkerKeyAuthenticationHandler>(
                WorkerKeyAuthenticationOptions.SchemeName, _ => { });

        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(WorkerKeyAuthorizationPolicies.FromPrimary, policy =>
            {
                policy.AddAuthenticationSchemes(WorkerKeyAuthenticationOptions.SchemeName);
                policy.RequireAuthenticatedUser();
            });
        });

        var app = builder.Build();

        app.UseAuthentication();
        app.UseAuthorization();

        // Health is intentionally unauthenticated — the primary uses it to detect liveness,
        // and the loopback bind already prevents off-host access.
        app.MapHealthChecks("/health");
        app.MapControllers().RequireAuthorization(WorkerKeyAuthorizationPolicies.FromPrimary);

        return app;
    }
}
