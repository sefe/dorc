using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Dorc.McpServer;

[ExcludeFromCodeCoverage]
internal static class Program
{
    public static async Task Main(string[] args)
    {
        var envProbe = new ConfigurationBuilder()
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();
        var environmentName =
            envProbe["environment"] ??
            envProbe["ASPNETCORE_ENVIRONMENT"] ??
            envProbe["DOTNET_ENVIRONMENT"] ??
            Environments.Production;

        var probeConfig = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile($"appsettings.{environmentName}.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();

        var effectiveArgs = args.Concat([$"--environment={environmentName}"]).ToArray();

        var mcpOptions = DorcMcpHostConfiguration.ResolveMcpOptions(probeConfig);
        if (DorcMcpHostConfiguration.IsHttpTransport(mcpOptions.Transport))
        {
            await using var webApp = DorcMcpHostConfiguration.CreateWebApplication(effectiveArgs);
            await webApp.RunAsync().ConfigureAwait(false);
            return;
        }

        using var host = DorcMcpHostConfiguration.CreateHostBuilder(effectiveArgs).Build();
        await host.RunAsync().ConfigureAwait(false);
    }
}
