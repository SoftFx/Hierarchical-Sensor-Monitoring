#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HSMDataCollector.Core;
using HSMDataCollector.IntegrationTests.Helpers;
using HSMDataCollector.Logging;
using Xunit;

namespace HSMDataCollector.Tests.Transport
{
    /// <summary>
    /// #2118: a server that takes the log folder report refuses it, or one of its kinds, in the per-path errors of a 200.
    /// The collector says so once, with the server's text, in the log and on its <c>Collector errors</c> sensor, and does
    /// not send the report again; over HTTP and over a session. Native: the case
    /// <c>log_folder_report_refused_in_a_200_answer</c> and <c>native_http_log_folder_refusal_is_final_and_logged</c>.
    ///
    /// Compiled into both collector test projects (net472 and net8.0 builds of the collector).
    /// </summary>
    [Trait("Category", "FakeServerE2E")]
    public sealed class LogFolderRefusalTests
    {
        private const string Node = "refusal-host/refusal-module";
        private const string Sensor = Node + "/refusal/sensor";
        private const string ServerText = "The log folder report is refused: no such kind";
        private const string Refusal = "The server refused the log folder report of " + Node + ": " + ServerText;

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task A_refusal_in_a_200_over_http_is_said_once_and_final()
        {
            using (var server = new FakeHsmServer())
            {
                server.RefuseRegistrationOf(Node, ServerText);
                server.RefuseRegistrationOf(Sensor, "not this one");

                await CheckAsync(server.ServerAddress, server.Port, CollectorTransport.Http,
                                 () => server.CommandRequests.Select(r => r.Body),
                                 () => server.DataRequests.Select(r => r.Body));
            }
        }

        [Fact]
        public async Task A_refusal_in_a_200_over_a_session_is_said_once_and_final()
        {
            using (var server = new ScriptedSessionServer())
            {
                server.RefuseRegistrationOf(Node, ServerText);
                server.RefuseRegistrationOf(Sensor, "not this one");

                await CheckAsync(server.ServerAddress, server.Port, CollectorTransport.Session,
                                 () => server.Requests.Where(r => r.Op == "commands").Select(r => r.Body),
                                 () => server.Requests.Where(r => r.Op == "list").Select(r => r.Body));
            }
        }

        private static async Task CheckAsync(string address, int port, CollectorTransport transport, Func<IEnumerable<string>> commands, Func<IEnumerable<string>> values)
        {
            var logger = new RecordingLogger();

            using (var collector = new DataCollector(new CollectorOptions
            {
                ServerAddress = address,
                Port = port,
                AccessKey = "refusal-key",
                ClientName = "refusal-client",
                ComputerName = "refusal-host",
                Module = "refusal-module",
                AllowPlaintextTransport = true,
                Transport = transport,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
                RequestTimeout = TimeSpan.FromSeconds(10),
                ExceptionDeduplicatorWindow = TimeSpan.FromMinutes(10),
            }))
            {
                collector.AddCustomLogger(logger);
                collector.LogFolderReporter.FirstRetryDelay = TimeSpan.FromMilliseconds(20);
                collector.LogFolderReporter.MaxRetryDelay = TimeSpan.FromMilliseconds(40);

                if (DataCollector.IsWindowsOS)
                    collector.Windows.AddCollectorMonitoringSensors();
                else
                    collector.Unix.AddCollectorMonitoringSensors();

                await collector.Start();
                Assert.True(collector.ReportLogFolder("/var/log/api"));

                Assert.True(await WaitForAsync(() => values().Any(body => body.Contains(Refusal))),
                            "The refusal did not reach the Collector errors sensor. Errors logged: " + string.Join(" | ", logger.Errors));

                // Another command the server refuses: its line is the one it always was, and only in the log.
                collector.CreateIntSensor("refusal/sensor");
                Assert.True(await WaitForAsync(() => logger.Errors.Any(e => e.Contains(Sensor))), "The refused registration was not logged.");

                await collector.Stop();
            }

            Assert.Equal(1, commands().Count(body => body.Contains("/var/log/api")));
            Assert.Equal(1, values().Count(body => body.Contains(ServerText)));
            Assert.DoesNotContain(values(), body => body.Contains("not this one"));
            Assert.Equal(new[] { Refusal, $"Command request for {Sensor} has been faulted. not this one." }, logger.Errors);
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

            internal List<string> Errors
            {
                get
                {
                    lock (_errors)
                        return _errors.ToList();
                }
            }

            public void Debug(string message) { }

            public void Info(string message) { }

            public void Error(string message)
            {
                lock (_errors)
                    _errors.Add(message);
            }

            public void Error(Exception ex) => Error(ex.ToString());
        }
    }
}
