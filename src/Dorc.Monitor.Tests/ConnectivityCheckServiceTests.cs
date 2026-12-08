using Dorc.ApiModel;
using Dorc.Core.Connectivity;
using Dorc.Monitor.Connectivity;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Dorc.Monitor.Tests
{
    [TestClass]
    public class ConnectivityCheckServiceTests
    {
        [TestMethod]
        public async Task ExecuteAsync_WhenDisabled_ExitsWithoutProbingOrQuerying()
        {
            var serversSource = Substitute.For<IServersPersistentSource>();
            var databasesSource = Substitute.For<IDatabasesPersistentSource>();
            var checker = Substitute.For<IConnectivityChecker>();
            var config = Substitute.For<IMonitorConfiguration>();
            config.EnableConnectivityCheck.Returns(false);

            using var provider = BuildServiceProvider(serversSource, databasesSource);
            using var service = new ConnectivityCheckService(
                NullLogger<ConnectivityCheckService>.Instance,
                provider,
                checker,
                config,
                TimeSpan.Zero);

            await service.StartAsync(CancellationToken.None);
            await service.ExecuteTask!;

            serversSource.DidNotReceiveWithAnyArgs().GetServersForConnectivityCheckBatchAfter(default, default);
            databasesSource.DidNotReceiveWithAnyArgs().GetDatabasesForConnectivityCheckBatchAfter(default, default);
            await checker.DidNotReceiveWithAnyArgs().CheckServerConnectivityAsync(default!, default);
            await checker.DidNotReceiveWithAnyArgs().CheckDatabaseConnectivityAsync(default!, default!, default);
        }

        [TestMethod]
        public async Task ExecuteAsync_WhenEnabled_ProbesServersAndSqlDatabases_AndIsolatesPerItemErrors()
        {
            var serversSource = Substitute.For<IServersPersistentSource>();
            var databasesSource = Substitute.For<IDatabasesPersistentSource>();
            var checker = Substitute.For<IConnectivityChecker>();
            var config = Substitute.For<IMonitorConfiguration>();
            config.EnableConnectivityCheck.Returns(true);
            config.ConnectivityCheckIntervalMinutes.Returns(60);

            serversSource.GetServersForConnectivityCheckBatchAfter(0, 100).Returns(new[]
            {
                new Server { Id = 1, Name = "srv-ok" },
                new Server { Id = 2, Name = "   " },
                new Server { Id = 3, Name = "srv-throws" }
            });

            using var cycleDoneCts = new CancellationTokenSource();
            databasesSource.GetDatabasesForConnectivityCheckBatchAfter(0, 100).Returns(new[]
            {
                new Database { Id = 10, Name = "AppDb", ServerName = "sql01", DatabaseType = DatabaseType.SqlServer },
                new Database { Id = 11, Name = "PgDb", ServerName = "pg01", DatabaseType = DatabaseType.PostgreSql },
                new Database { Id = 12, Name = "", ServerName = "sql02", DatabaseType = DatabaseType.SqlServer }
            });

            checker.CheckServerConnectivityAsync("srv-ok", Arg.Any<CancellationToken>()).Returns(true);
            checker.CheckServerConnectivityAsync("srv-throws", Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("probe boom"));
            checker.CheckDatabaseConnectivityAsync("sql01", "AppDb", Arg.Any<CancellationToken>()).Returns(true);

            serversSource.When(s => s.UpdateServerConnectivityStatus(1, true, Arg.Any<DateTime>()))
                .Do(_ => throw new InvalidOperationException("transient db write error"));
            databasesSource.When(d => d.UpdateDatabaseConnectivityStatus(10, true, Arg.Any<DateTime>()))
                .Do(_ => cycleDoneCts.Cancel());

            using var provider = BuildServiceProvider(serversSource, databasesSource);
            using var service = new ConnectivityCheckService(
                NullLogger<ConnectivityCheckService>.Instance,
                provider,
                checker,
                config,
                TimeSpan.Zero);

            await service.StartAsync(CancellationToken.None);
            await Task.Delay(500, cycleDoneCts.Token).ContinueWith(_ => { });
            await service.StopAsync(CancellationToken.None);

            serversSource.Received(1).UpdateServerConnectivityStatus(1, true, Arg.Any<DateTime>());
            serversSource.DidNotReceive().UpdateServerConnectivityStatus(2, Arg.Any<bool>(), Arg.Any<DateTime>());
            serversSource.Received(1).UpdateServerConnectivityStatus(3, false, Arg.Any<DateTime>());

            databasesSource.Received(1).UpdateDatabaseConnectivityStatus(10, true, Arg.Any<DateTime>());
            await checker.DidNotReceive().CheckDatabaseConnectivityAsync("pg01", "PgDb", Arg.Any<CancellationToken>());
            databasesSource.DidNotReceive().UpdateDatabaseConnectivityStatus(11, Arg.Any<bool>(), Arg.Any<DateTime>());
            databasesSource.DidNotReceive().UpdateDatabaseConnectivityStatus(12, Arg.Any<bool>(), Arg.Any<DateTime>());
        }

        private static ServiceProvider BuildServiceProvider(
            IServersPersistentSource serversSource,
            IDatabasesPersistentSource databasesSource)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => serversSource);
            services.AddScoped(_ => databasesSource);
            return services.BuildServiceProvider();
        }
    }
}
