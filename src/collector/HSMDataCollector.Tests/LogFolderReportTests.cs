using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #2118 part 4: a module's log folder report travels in a command package of its own, so a server that does not
    /// know the command (it refuses the whole request with 400, which is final for the command queue) loses the report
    /// only, never a registration sent around it. The portable behavior is log_folder_contract.hsmtest.
    /// </summary>
    public sealed class LogFolderReportTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task An_older_server_refuses_the_report_alone_and_keeps_the_registrations()
        {
            var sender = new OldServerSender();
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                collector.CreateIntSensor("logs/before");
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                collector.CreateIntSensor("logs/after");

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.Accepted("logs/before") && sender.Accepted("logs/after") && sender.ReportPackages >= 1, Timeout),
                            "The registrations were not delivered or the report was never sent: " + sender.Describe());

                // A sensor created after the refusal still registers: the queue was not held up by the report.
                collector.CreateIntSensor("logs/later");
                Assert.True(await sender.WaitAsync(() => sender.Accepted("logs/later"), Timeout), sender.Describe());

                await collector.Stop();
            }

            Assert.True(sender.EveryReportAlone, "A report shared a package with other commands: " + sender.Describe());
            Assert.Equal(1, sender.ReportPackages);

            var reports = logger.Errors.Where(e => e.Contains("log folder report")).ToList();
            Assert.True(reports.Count == 1, "Expected one report of the refusal, got: " + string.Join(" | ", logger.Errors));
            Assert.Contains("400", reports[0]);
        }

        [Fact]
        public async Task A_report_held_with_registrations_after_a_failed_send_still_goes_alone()
        {
            // The first two command sends get no answer: the registrations and the report around them are held ahead of
            // the queue, in the order they were issued, and the report leaves the held items in a package of its own.
            var sender = new OldServerSender { UnansweredSends = 2, RefuseReports = false };

            using (var collector = CreateCollector(sender))
            {
                await collector.Start();

                collector.CreateIntSensor("held/first");
                Assert.True(collector.ReportLogFolder(@"D:\Logs\Api"));
                collector.CreateIntSensor("held/second");

                Assert.True(await sender.WaitAsync(() => sender.Accepted("held/first") && sender.Accepted("held/second") && sender.AcceptedReports >= 1, Timeout),
                            sender.Describe());

                await collector.Stop();
            }

            Assert.True(sender.EveryReportAlone, sender.Describe());
        }

        [Fact]
        public void A_collector_without_a_module_refuses_the_call_and_says_why()
        {
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(new OldServerSender(), module: null))
            {
                collector.AddCustomLogger(logger);

                Assert.False(collector.ReportLogFolder("/var/log/api"));
            }

            Assert.Contains(logger.Errors, e => e.Contains("The log folder was not reported") && e.Contains("no module"));
        }

        [Fact]
        public void A_disposed_collector_refuses_the_call()
        {
            var collector = CreateCollector(new OldServerSender());
            collector.Dispose();

            Assert.False(collector.ReportLogFolder("/var/log/api"));
        }

        [Fact]
        public void Another_implementation_of_the_interface_is_told_it_cannot_report()
        {
            Assert.Throws<ArgumentNullException>(() => LogFolderExtensions.ReportLogFolder(null, "/var/log/api"));
        }


        private static DataCollector CreateCollector(IDataSender sender, string module = "logs-module") =>
            new DataCollector(new CollectorOptions
            {
                AccessKey = "logs-key",
                ClientName = "logs-client",
                ComputerName = "logs-host",
                Module = module,
                DataSender = sender,
                MaxQueueSize = 1000,
                MaxValuesInPackage = 50,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
                RequestTimeout = TimeSpan.FromSeconds(1),
                ExceptionDeduplicatorWindow = TimeSpan.FromMinutes(10),
                MaxDeduplicatedMessages = 100,
            });


        /// <summary>A server before log folder reports: any command package that holds one is answered 400 as a whole.</summary>
        private sealed class OldServerSender : IDataSender
        {
            private readonly object _lock = new object();
            private readonly List<(CommandRequestBase[] Commands, bool Accepted)> _packages = new List<(CommandRequestBase[], bool)>();

            private int _sends;

            internal int UnansweredSends { get; set; }

            internal bool RefuseReports { get; set; } = true;

            internal int ReportPackages
            {
                get
                {
                    lock (_lock)
                        return _packages.Count(p => p.Commands.Any(c => c is LogFolderRequest));
                }
            }

            internal int AcceptedReports
            {
                get
                {
                    lock (_lock)
                        return _packages.Count(p => p.Accepted && p.Commands.Any(c => c is LogFolderRequest));
                }
            }

            internal bool EveryReportAlone
            {
                get
                {
                    lock (_lock)
                        return _packages.Where(p => p.Commands.Any(c => c is LogFolderRequest)).All(p => p.Commands.Length == 1);
                }
            }

            internal bool Accepted(string sensorPath)
            {
                lock (_lock)
                    return _packages.Any(p => p.Accepted && p.Commands.Any(c => c is AddOrUpdateSensorRequest && c.Path.EndsWith(sensorPath, StringComparison.Ordinal)));
            }

            internal string Describe()
            {
                lock (_lock)
                    return string.Join(" | ", _packages.Select(p => $"{(p.Accepted ? "ok" : "no")}[{string.Join(",", p.Commands.Select(c => $"{c.Type}:{c.Path}"))}]"));
            }

            internal async Task<bool> WaitAsync(Func<bool> done, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;

                while (!done())
                {
                    if (DateTime.UtcNow >= deadline)
                        return false;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return true;
            }

            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token)
            {
                var list = commands.ToArray();

                if (Interlocked.Increment(ref _sends) <= UnansweredSends)
                {
                    lock (_lock)
                        _packages.Add((list, false));

                    return new ValueTask<PackageSendingInfo>(new PackageSendingInfo(list.Length, null, "No connection could be made"));
                }

                var refused = RefuseReports && list.Any(c => c is LogFolderRequest);

                lock (_lock)
                    _packages.Add((list, !refused));

                return Answer(refused ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
            }

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => Answer(HttpStatusCode.OK);

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => Answer(HttpStatusCode.OK);

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) => Answer(HttpStatusCode.OK);

            private static ValueTask<PackageSendingInfo> Answer(HttpStatusCode status)
            {
                using (var response = new HttpResponseMessage(status))
                    return new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, response));
            }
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

            public void Error(Exception ex)
            {
                lock (_errors)
                    _errors.Add(ex.ToString());
            }
        }
    }
}
