#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client;
using HSMDataCollector.Client.HttpsClient;
using HSMDataCollector.Client.Session;
using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMDataCollector.Tables;
using Xunit;

namespace HSMDataCollector.Tests.Transport
{
    /// <summary>
    /// #2017: what the lines of a collector session say about the server. The address of the
    /// session is built from <see cref="CollectorOptions.ServerAddress"/> and keeps its userinfo
    /// (https://user:password@host), as the HTTP routes do; no line that names the session carries
    /// it, as the line of Start does not (#2006). A reported line matters twice: it is in the log,
    /// and it is a value of the Collector errors sensor on the server.
    ///
    /// The tests but the first run a real collector against <see cref="ScriptedSessionServer"/> with
    /// a server address that carries a user name and a password. The password is made up.
    /// Compiled into both collector test projects (net472 and net8.0 builds of the collector).
    /// </summary>
    [Trait("Category", "FakeServerE2E")]
    public sealed class SessionAddressLogTests
    {
        private const string User = "qauser";
        private const string Password = "S3cr3tQaPass";

        private const string SessionUpLine = "The collector session is up: ";
        private const string CannotOpenLine = "Cannot open a collector session to ";
        private const string TableRefusedLine = "The server refused the table connection with 404:";

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);


        // The address as the lines must name it: the host, the port and the path as they were.
        // A userinfo the host wrote plain, one with a character of its own, a user name without a password.
        [Theory]
        [InlineData("wss://localhost/api/sensors/session", "wss://localhost/api/sensors/session")]
        [InlineData("ws://qauser:S3cr3tQaPass@localhost:4499/api/sensors/session", "ws://localhost:4499/api/sensors/session")]
        [InlineData("ws://us%40er:p%3Ass@hsm.example.com:4433/api/sensors/session", "ws://hsm.example.com:4433/api/sensors/session")]
        [InlineData("https://qauser@hsm.example.com/api/sensors", "https://hsm.example.com/api/sensors")]
        public void Address_for_a_line_keeps_the_host_the_port_and_the_path_and_not_the_userinfo(string address, string expected)
        {
            Assert.Equal(expected, Endpoints.WithoutUserInfo(new Uri(address)));
        }

        [Fact]
        public async Task Session_up_line_names_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();
            int port;

            using (var server = new ScriptedSessionServer())
            {
                port = server.Port;

                using (var collector = new DataCollector(OptionsFor(server)))
                {
                    collector.AddCustomLogger(logger);

                    await collector.Start();

                    Assert.True(await WaitForAsync(() => server.Sessions >= 1), "The session never came up.");

                    await collector.Stop();
                }
            }

            // The session connected with the userinfo in its address, and says the host alone.
            Assert.StartsWith(SessionUpLine + SessionAddress(port) + ", frame limit ", Assert.Single(SessionUpLines(logger)));
            AssertNoUserInfo(logger.Infos);
            AssertNoUserInfo(logger.Errors);

            // The line of Start (#2006) names the same server, over its own scheme.
            Assert.Contains($"The collector sends to http://localhost:{port}/api/sensors over the collector session.", logger.Infos);
        }

        [Fact]
        public async Task Refused_upgrade_is_reported_with_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();
            int port;

            using (var server = new ScriptedSessionServer())
            {
                port = server.Port;
                server.RefuseUpgrades(406);

                using (var collector = new DataCollector(OptionsFor(server)))
                {
                    collector.AddCustomLogger(logger);
                    var sensor = collector.CreateIntSensor("session/address-refused");

                    await collector.Start();

                    sensor.AddValue(1);

                    Assert.True(await WaitForAsync(() => server.RefusedUpgrades >= 3), "The collector did not keep trying.");

                    await collector.Stop();
                }
            }

            // Refused again on every attempt, with the same words: one report.
            Assert.StartsWith(CannotOpenLine + SessionAddress(port) + ": ", Assert.Single(logger.Errors.Where(e => e.StartsWith(CannotOpenLine, StringComparison.Ordinal))));
            AssertNoUserInfo(logger.Errors);
        }

        [Fact]
        public async Task Session_that_ends_early_is_reported_with_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();
            int port;

            using (var server = new ScriptedSessionServer())
            {
                port = server.Port;

                var options = OptionsFor(server);
                options.RequestTimeout = TimeSpan.FromMilliseconds(200);

                // Every session comes up, gets no ack, and is closed at once.
                server.StaySilentFor(int.MaxValue);

                using (var collector = new DataCollector(options))
                {
                    collector.AddCustomLogger(logger);
                    var sensor = collector.CreateIntSensor("session/address-early");

                    await collector.Start();

                    sensor.AddValue(1);

                    Assert.True(await WaitForAsync(() => server.Sessions >= 3), "The session was not reopened.");

                    await collector.Stop();
                }
            }

            Assert.StartsWith($"The collector session to {SessionAddress(port)} ended early: ", Assert.Single(logger.Errors.Where(e => e.Contains("ended early"))));
            AssertNoUserInfo(logger.Errors);
        }

        [Fact]
        public async Task Session_that_was_reset_is_reported_with_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();
            int port;

            using (var server = new ScriptedSessionServer())
            {
                port = server.Port;

                var options = OptionsFor(server);
                options.RequestTimeout = TimeSpan.FromMilliseconds(200);

                // Every session counts as one that had lived long: what a request timeout of a
                // minute or more makes of each session that ends for a missing ack.
                options.SessionTimings.StableSession = TimeSpan.Zero;

                server.StaySilentFor(int.MaxValue);

                using (var collector = new DataCollector(options))
                {
                    collector.AddCustomLogger(logger);
                    var sensor = collector.CreateIntSensor("session/address-reset");

                    await collector.Start();

                    sensor.AddValue(1);

                    Assert.True(await WaitForAsync(() => server.Sessions >= 3), "The session was not reopened.");

                    await collector.Stop();
                }
            }

            Assert.StartsWith($"The collector session to {SessionAddress(port)} was reset: ", Assert.Single(logger.Errors.Where(e => e.Contains("was reset"))));
            AssertNoUserInfo(logger.Errors);
        }

        // The table connection goes to the address of the session under another subprotocol,
        // and its lines name that address too.
        [Fact]
        public async Task Refused_table_connection_is_reported_with_the_host_and_not_the_userinfo()
        {
            var logger = new RecordingLogger();
            int port;

            using (var server = new ScriptedSessionServer())
            {
                port = server.Port;
                server.RefuseTableUpgrades(404);

                var options = OptionsFor(server);
                options.ManualTableTick = true;
                options.SessionTimings.TableConnectionWait = TimeSpan.FromMilliseconds(300);

                // A 404 is asked again on this period, not with the session's backoff.
                options.SessionTimings.TableRefusedRetry = TimeSpan.FromMilliseconds(200);

                using (var collector = new DataCollector(options))
                {
                    collector.AddCustomLogger(logger);

                    var table = collector.CreateTableSensor("quotes/address", new TableSensorOptions
                    {
                        SensorLocation = SensorLocation.Product,
                        Columns = { TableColumn.Double("bid"), TableColumn.Double("ask") },
                    });

                    await collector.Start();

                    // Ticks until the table is registered: a registration needs the session, which comes up in the background.
                    var clock = Stopwatch.StartNew();

                    while (table.State == TableSensorState.Pending)
                    {
                        Assert.True(clock.Elapsed < Timeout, "The table sensor was not registered.");

                        await collector.TickTablesAsync();
                        await Task.Delay(10);
                    }

                    Assert.True(table.AddRow(new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Utc), 1.0, 2.0), "The row was not taken.");
                    await collector.TickTablesAsync();

                    Assert.True(await WaitForAsync(() => server.RefusedTableUpgrades >= 3), "The table upgrade was not asked again.");

                    await collector.Stop();
                }
            }

            var report = Assert.Single(logger.Errors.Where(e => e.StartsWith(TableRefusedLine, StringComparison.Ordinal)));

            Assert.Contains($"table connections are switched off on {SessionAddress(port)} ", report);
            AssertNoUserInfo(logger.Errors);
            AssertNoUserInfo(logger.Infos);
        }


        private static List<string> SessionUpLines(RecordingLogger logger) =>
            logger.Infos.Where(m => m.StartsWith(SessionUpLine, StringComparison.Ordinal)).ToList();

        private static string SessionAddress(int port) => $"ws://localhost:{port}/api/sensors/session";

        private static CollectorOptions OptionsFor(ScriptedSessionServer server)
        {
            return new CollectorOptions
            {
                // The userinfo stays in the address the collector connects to; it is the lines that must not have it.
                ServerAddress = $"http://{User}:{Password}@localhost",
                Port = server.Port,
                AccessKey = "address-key",
                ClientName = "address-client",
                AllowPlaintextTransport = true,
                Transport = CollectorTransport.Session,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
                RequestTimeout = TimeSpan.FromSeconds(10),
                ExceptionDeduplicatorWindow = TimeSpan.FromMinutes(10),
                SessionTimings = new SessionTimings
                {
                    MinBackoff = TimeSpan.FromMilliseconds(20),
                    MaxBackoff = TimeSpan.FromMilliseconds(100),
                },
            };
        }

        // Every line: neither the user name nor the password, by themselves, so that a part of the userinfo is caught too.
        private static void AssertNoUserInfo(IEnumerable<string> lines)
        {
            foreach (var line in lines)
            {
                Assert.DoesNotContain(User, line);
                Assert.DoesNotContain(Password, line);
            }
        }

        private static async Task<bool> WaitForAsync(Func<bool> done)
        {
            var deadline = DateTime.UtcNow + Timeout;

            while (!done())
            {
                if (DateTime.UtcNow >= deadline)
                    return false;

                await Task.Delay(20).ConfigureAwait(false);
            }

            return true;
        }

        private sealed class RecordingLogger : ICollectorLogger
        {
            private readonly List<string> _errors = new List<string>();
            private readonly List<string> _infos = new List<string>();

            internal List<string> Errors
            {
                get
                {
                    lock (_errors)
                        return _errors.ToList();
                }
            }

            internal List<string> Infos
            {
                get
                {
                    lock (_infos)
                        return _infos.ToList();
                }
            }

            public void Debug(string message) { }

            public void Info(string message)
            {
                lock (_infos)
                    _infos.Add(message);
            }

            public void Error(string message)
            {
                lock (_errors)
                    _errors.Add(message);
            }

            public void Error(Exception ex)
            {
                lock (_errors)
                    _errors.Add(ex.ToString());
            }
        }
    }
}
