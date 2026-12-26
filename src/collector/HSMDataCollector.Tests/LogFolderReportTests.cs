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
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #2118 part 4: a module's log folder report travels in a command package of its own, so a server that does not
    /// know the command (it refuses the whole request) loses the report only, never a registration sent around it, and a
    /// report the server does not take is sent again apart from the command queue (<see cref="LogFolderReporter"/>). The
    /// portable behavior is log_folder_contract.hsmtest, and the report cases of session_transport_contract.hsmtest for
    /// what each answer does.
    /// </summary>
    public sealed class LogFolderReportTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        // 400 is what HSMServer answers to a command it does not know from 3.43.0 on: final, said once.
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
            Assert.Contains("HTTP 400", Assert.Single(logger.Errors, e => e.Contains("log folder report")));
        }

        // 500 is what HSMServer before 3.43.0 answers to it, every time. In the command queue such a report came back every
        // cycle and, held ahead of the queue, kept every later sensor from being registered.
        [Fact]
        public async Task A_report_answered_500_for_good_holds_no_registration_and_is_said_once()
        {
            var sender = new OldServerSender { Refusal = HttpStatusCode.InternalServerError };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                collector.CreateIntSensor("logs/before");

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.ReportPackages >= 3, Timeout), sender.Describe());

                collector.CreateIntSensor("logs/later");
                Assert.True(await sender.WaitAsync(() => sender.Accepted("logs/before") && sender.Accepted("logs/later"), Timeout), sender.Describe());

                await collector.Stop();
            }

            Assert.True(sender.EveryReportAlone, sender.Describe());
            Assert.Contains("HTTP 500", Assert.Single(logger.Errors, e => e.Contains("log folder report")));
        }

        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.InternalServerError)]
        public async Task A_report_answered_5xx_is_sent_again_until_the_server_takes_it(HttpStatusCode refusal)
        {
            var sender = new OldServerSender { Refusal = refusal, ReportsRefused = 2 };

            using (var collector = CreateCollector(sender))
            {
                Assert.True(collector.ReportLogFolder("/var/log/api"));

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 1, Timeout), sender.Describe());

                await collector.Stop();
            }

            Assert.Equal(3, sender.ReportPackages);
            Assert.Equal(1, sender.AcceptedReports);
        }

        [Fact]
        public async Task A_report_and_registrations_without_an_answer_are_all_sent_again()
        {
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

        // The request timeout of this test is far beyond its waits, so a report that held the command queue, or a stop that
        // waited for it, would fail it.
        [Fact]
        public async Task A_report_without_an_answer_holds_no_registration_and_no_stop()
        {
            var sender = new OldServerSender { HangReports = true };

            using (var collector = CreateCollector(sender, requestTimeout: TimeSpan.FromMinutes(10)))
            {
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                await collector.Start();
                Assert.True(await sender.WaitAsync(() => sender.ReportPackages >= 1, Timeout), sender.Describe());

                collector.CreateIntSensor("logs/meanwhile");
                Assert.True(await sender.WaitAsync(() => sender.Accepted("logs/meanwhile"), Timeout), sender.Describe());

                var stop = collector.Stop();
                Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMinutes(1))));
                await stop;
            }
        }

        [Fact]
        public async Task A_report_called_right_before_the_stop_is_sent_by_the_drain()
        {
            // A registration the server keeps failing waits in the command queue, and the report lets it go first (for 15 s,
            // far longer than this takes), so it has had no attempt when the stop comes.
            var sender = new OldServerSender { RefuseReports = false, FailRegistrations = true };

            using (var collector = CreateCollector(sender))
            {
                await collector.Start();

                collector.CreateIntSensor("logs/held");
                Assert.True(await sender.WaitAsync(() => sender.Packages >= 1, Timeout), sender.Describe());
                Assert.True(collector.ReportLogFolder("/var/log/api"));

                await collector.Stop();
            }

            Assert.Equal(1, sender.AcceptedReports);
        }

        // The stop cuts the first attempt. One of which nothing was given to the connection is none, so the drain makes it;
        // a request that may have left is not sent again in this stop. Either way the server is asked once.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_attempt_the_stop_cut_is_made_by_the_drain_only_when_it_had_not_left(bool left)
        {
            var sender = new OldServerSender { RefuseReports = false, HangReports = left, HoldReportsUnsent = left ? 0 : 1 };

            using (var collector = CreateCollector(sender, requestTimeout: TimeSpan.FromMinutes(10)))
            {
                await collector.Start();
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                Assert.True(await sender.WaitAsync(() => left ? sender.ReportPackages == 1 : sender.HeldUnsent == 1, Timeout), sender.Describe());

                await collector.Stop();

                Assert.Equal(1, sender.ReportPackages);
                Assert.Equal(left ? 0 : 1, sender.AcceptedReports);
            }
        }

        // The drain's attempt gets no answer within the time of the stop: said like any other failure, with the next Start as
        // the time it is sent again.
        [Fact]
        public async Task A_report_the_drain_sends_without_an_answer_is_said_once_with_the_next_Start()
        {
            // The stop cuts the first attempt before anything of it left, so the drain makes it; that one gets no answer.
            var sender = new OldServerSender { HoldReportsUnsent = 1, HangReports = true };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                AddCollectorErrors(collector);
                await collector.Start();
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                Assert.True(await sender.WaitAsync(() => sender.HeldUnsent == 1, Timeout), sender.Describe());

                await collector.Stop();

                const string said = "The server did not take the log folder report of logs-host/logs-module: no answer. It is sent again at the next Start; ";

                Assert.Equal(1, sender.ReportPackages);
                Assert.StartsWith(said, Assert.Single(logger.Errors, e => e.Contains("log folder report")));

                sender.HangReports = false;
                sender.RefuseReports = false;
                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports == 1 && sender.CollectorErrors.Any(e => e.StartsWith(said)), Timeout), sender.Describe());

                await collector.Stop();
            }

            Assert.Single(sender.CollectorErrors, e => e.Contains("log folder report"));
        }

        // The token source of a run is disposed once the loop of the run has ended: at the stop, or after it when the loop
        // outlives the stop's wait (here a sender that ignores the cancellation), while the next run goes on with its own.
        [Fact]
        public async Task The_token_source_of_a_run_is_disposed_once_its_loop_has_ended()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sender = new OldServerSender { RefuseReports = false, HoldReportUntil = release.Task };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                await collector.Start();
                Assert.True(collector.ReportLogFolder("/var/log/api"));
                Assert.True(await sender.WaitAsync(() => sender.ReportTokens.Count == 1, Timeout), "The report was never sent.");

                await collector.Stop(); // does not see the loop end

                var outlived = sender.ReportTokens[0];
                Assert.True(outlived.IsCancellationRequested);
                Assert.False(IsDisposed(outlived));

                // The next run sends the folder, and its source goes with its stop, whatever the loop of the run before does.
                sender.HoldReportUntil = null;
                await collector.Start();
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports == 1, Timeout), sender.Describe());

                var next = sender.ReportTokens[1];
                Assert.False(IsDisposed(next));
                await collector.Stop();
                Assert.True(await sender.WaitAsync(() => IsDisposed(next), Timeout), "The source of a run whose loop ended was not disposed.");
                Assert.False(IsDisposed(outlived));

                release.SetResult(true);
                Assert.True(await sender.WaitAsync(() => IsDisposed(outlived), Timeout), "The source was not disposed when the loop that outlived its stop ended.");

                // A run that ends with Dispose, its report waiting for a retry: a linked source of the pause is in use.
                sender.RefuseReports = true;
                sender.Refusal = HttpStatusCode.InternalServerError;
                collector.LogFolderReporter.FirstRetryDelay = collector.LogFolderReporter.MaxRetryDelay = TimeSpan.FromHours(1);
                await collector.Start();
                Assert.True(await sender.WaitAsync(() => logger.Errors.Any(e => e.Contains("HTTP 500")), Timeout), sender.Describe());
            }

            Assert.True(await sender.WaitAsync(() => sender.ReportTokens.All(IsDisposed), Timeout), "The source of the disposed collector was not disposed.");
            Assert.DoesNotContain(logger.Errors, e => e.Contains(nameof(ObjectDisposedException)) || e.Contains("The log folder report stopped"));
        }

        // A run that sends no report has a source too.
        [Fact]
        public async Task The_token_source_of_a_run_without_a_report_is_disposed_by_its_stop()
        {
            var reporter = new LogFolderReporter(new OldServerSender(), null, () => false, _ => { });
            var run = typeof(LogFolderReporter).GetField("_run", BindingFlags.Instance | BindingFlags.NonPublic);

            for (var i = 0; i < 2; i++)
            {
                reporter.Start();
                var token = ((CancellationTokenSource)run.GetValue(reporter)).Token;
                Assert.False(IsDisposed(token));

                await reporter.StopAsync(Timeout);
                await reporter.StopAsync(Timeout);
                Assert.True(IsDisposed(token));
            }
        }

        private static bool IsDisposed(CancellationToken token)
        {
            try
            {
                return token.WaitHandle == null;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }

        // The answer to the report of the stop drain comes after the values have gone, when the queues take none: the
        // error is kept for the next Start (#1772). A server names a refusal in the per-path errors of a 200, or in a 400. After
        // a 5xx nothing sends the report again but the next Start, and the error says so.
        [Theory]
        [InlineData(HttpStatusCode.OK, "The server refused the log folder report of logs-host/logs-module: no such kind")]
        [InlineData(HttpStatusCode.BadRequest, "The server refused the log folder report of logs-host/logs-module: HTTP 400.")]
        [InlineData(HttpStatusCode.InternalServerError, "The server did not take the log folder report of logs-host/logs-module: HTTP 500. " +
                                                        "It is sent again at the next Start; HSMServer before 3.43.0 never takes it. ")]
        public async Task A_refusal_of_the_report_the_drain_sends_is_logged_once_and_sent_once_by_the_next_Start(HttpStatusCode answer, string refusal)
        {
            var byPath = answer == HttpStatusCode.OK;

            // The report waits for a connection until the stop, so the drain makes its first attempt, whatever the timing.
            var sender = new SenderNotConnected { RefuseReports = !byPath, Refusal = answer, ReportsRefused = 1, PathError = byPath ? "no such kind" : null };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                AddCollectorErrors(collector);
                await collector.Start();

                Assert.True(collector.ReportLogFolder("/var/log/api"));

                await collector.Stop();

                Assert.Equal(1, sender.ReportPackages);
                Assert.StartsWith(refusal, Assert.Single(logger.Errors, e => e.Contains("log folder report")));
                Assert.DoesNotContain(sender.CollectorErrors, e => e.Contains("log folder report"));

                // The next Start sends the folder again, and this time the server takes it.
                sender.Connected = true;
                sender.PathError = null;
                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.CollectorErrors.Any(e => e.StartsWith(refusal)) && sender.ReportPackages == 2, Timeout),
                            "The refusal never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Single(sender.CollectorErrors, e => e.Contains("log folder report"));
            Assert.Single(logger.Errors, e => e.Contains("log folder report"));
        }

        // A call refused locally while the collector takes no values (#1772).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_call_refused_while_the_collector_does_not_run_is_logged_once_and_sent_once_by_the_next_Start(bool afterARun)
        {
            const string refusal = "The log folder was not reported: the folder is empty.";

            var sender = new OldServerSender();
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                AddCollectorErrors(collector);

                if (afterARun)
                {
                    await collector.Start();
                    await collector.Stop();
                }

                Assert.False(collector.ReportLogFolder(" "));
                Assert.Equal(refusal, Assert.Single(logger.Errors));
                Assert.Empty(sender.CollectorErrors);

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.CollectorErrors.Count > 0, Timeout), "The refusal never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Equal(refusal, Assert.Single(sender.CollectorErrors));
            Assert.Equal(refusal, Assert.Single(logger.Errors));
            Assert.Equal(0, sender.ReportPackages);
        }

        // The native list: native_http_log_folder_retry_delays_match_net.
        [Fact]
        public void The_pause_grows_from_15_s_to_30_min()
        {
            var seconds = Enumerable.Range(1, 9).Select(Pause);

            Assert.Equal(new double[] { 15, 30, 60, 120, 240, 480, 960, 1800, 1800 }, seconds);
            Assert.Equal(1800, Pause(100000));

            double Pause(int failures) =>
                LogFolderReporter.DelayAfter(failures, LogFolderReporter.DefaultFirstRetryDelay, LogFolderReporter.DefaultMaxRetryDelay).TotalSeconds;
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
            Assert.Throws<ArgumentNullException>(() => LogFolderExtensions.ReportLogFolder(null, "/var/log/api", new List<LogKindDeclaration>()));
        }

        // #2118 part 5b: the kinds are the caller's at the call; a later change of the caller's objects or list sends nothing new.
        [Fact]
        public async Task Declared_kinds_are_copied_at_the_call_and_travel_with_the_folder_alone()
        {
            var sender = new OldServerSender { RefuseReports = false };
            var kind = new LogKindDeclaration { Name = "event", Mask = "*.log", StartPattern = @"^\d", Vrl = null };
            var kinds = new List<LogKindDeclaration> { kind };

            using (var collector = CreateCollector(sender))
            {
                IDataCollector asInterface = collector;
                Assert.True(asInterface.ReportLogFolder("/var/log/api", kinds));

                kind.Name = "changed";
                kind.Vrl = ".x = 1";
                kinds.Add(new LogKindDeclaration { Name = "added", Mask = "*.csv" });

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 1, Timeout), sender.Describe());

                await collector.Stop();
            }

            Assert.True(sender.EveryReportAlone, sender.Describe());

            var report = Assert.Single(sender.Reports);
            var sent = Assert.Single(report.Kinds);
            Assert.Equal("event", sent.Name);
            Assert.Equal("*.log", sent.Mask);
            Assert.Equal(@"^\d", sent.StartPattern);
            Assert.Null(sent.Vrl);
            Assert.NotSame(kind, sent);
        }

        [Fact]
        public async Task A_broken_kind_refuses_the_call_and_keeps_the_folder_and_kinds_before()
        {
            var sender = new OldServerSender { RefuseReports = false };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);

                Assert.True(collector.ReportLogFolder("/var/log/api", new[] { new LogKindDeclaration { Name = "event", Mask = "*.log" } }));

                Assert.False(collector.ReportLogFolder("/var/log/other", new LogKindDeclaration[] { null }));
                Assert.False(collector.ReportLogFolder("/var/log/other", new[] { new LogKindDeclaration { Name = null, Mask = "*.log" } }));
                Assert.False(collector.ReportLogFolder("/var/log/other", new[] { new LogKindDeclaration { Name = "event", Mask = " " } }));
                Assert.False(collector.ReportLogFolder("/var/log/other", Throwing()));

                await collector.Start();

                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 1, Timeout), sender.Describe());

                await collector.Stop();
            }

            var report = Assert.Single(sender.Reports);
            Assert.Equal("/var/log/api", report.Folder);
            Assert.Equal("event", Assert.Single(report.Kinds).Name);

            Assert.Contains(logger.Errors, e => e.Contains("The log folder was not reported") && e.Contains("the declared kind 0 is null"));
            Assert.Contains(logger.Errors, e => e.Contains("the declared kind 0 has no name"));
            Assert.Contains(logger.Errors, e => e.Contains("the declared kind 0 (event) has no mask"));
            Assert.Single(logger.Errors, e => e.Contains("enumeration"));
            Assert.Contains(UnreadableKinds, logger.Errors);
        }

        private const string UnreadableKinds = "The log folder was not reported: the kinds could not be read (InvalidOperationException: the caller's enumeration failed).";

        private static IEnumerable<LogKindDeclaration> Throwing()
        {
            yield return new LogKindDeclaration { Name = "event", Mask = "*.log" };
            throw new InvalidOperationException("the caller's enumeration failed");
        }

        // As any refusal: in the log and once on Collector errors, and the folder and kinds before are what the next Start sends.
        [Fact]
        public async Task Kinds_that_cannot_be_read_are_said_on_collector_errors_and_change_nothing()
        {
            var sender = new OldServerSender { RefuseReports = false };
            var logger = new RecordingLogger();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(logger);
                AddCollectorErrors(collector);
                await collector.Start();

                Assert.True(collector.ReportLogFolder("/var/log/api", new[] { new LogKindDeclaration { Name = "event", Mask = "*.log" } }));
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports == 1, Timeout), sender.Describe());

                Assert.False(collector.ReportLogFolder("/var/log/other", Throwing()));
                Assert.True(await sender.WaitAsync(() => sender.CollectorErrors.Contains(UnreadableKinds), Timeout), "The refusal never reached Collector errors.");

                await collector.Stop();
                await collector.Start();
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports == 2, Timeout), sender.Describe());
                await collector.Stop();
            }

            Assert.Equal(new[] { "/var/log/api", "/var/log/api" }, sender.Reports.Select(r => r.Folder));
            Assert.All(sender.Reports, r => Assert.Equal("event", Assert.Single(r.Kinds).Name));
            Assert.Single(sender.CollectorErrors, e => e.Contains("enumeration"));
            Assert.Single(logger.Errors, e => e.Contains("enumeration"));
        }

        [Fact]
        public async Task No_kinds_or_an_empty_list_declares_none_and_takes_back_the_kinds_before()
        {
            var sender = new OldServerSender { RefuseReports = false };

            using (var collector = CreateCollector(sender))
            {
                await collector.Start();

                Assert.True(collector.ReportLogFolder("/var/log/api", new[] { new LogKindDeclaration { Name = "event", Mask = "*.log" } }));
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 1, Timeout), sender.Describe());

                Assert.True(collector.ReportLogFolder("/var/log/api", new List<LogKindDeclaration>()));
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 2, Timeout), sender.Describe());

                Assert.True(collector.ReportLogFolder("/var/log/api", null));
                Assert.True(await sender.WaitAsync(() => sender.AcceptedReports >= 3, Timeout), sender.Describe());

                await collector.Stop();
            }

            var reports = sender.Reports;
            Assert.Equal(3, reports.Count);
            Assert.NotNull(reports[0].Kinds);
            Assert.Null(reports[1].Kinds);
            Assert.Null(reports[2].Kinds);
        }


        private static void AddCollectorErrors(DataCollector collector)
        {
            if (DataCollector.IsWindowsOS)
                collector.Windows.AddCollectorErrors();
            else
                collector.Unix.AddCollectorErrors();
        }

        private static DataCollector CreateCollector(IDataSender sender, string module = "logs-module", TimeSpan? requestTimeout = null)
        {
            var collector = new DataCollector(new CollectorOptions
            {
                AccessKey = "logs-key",
                ClientName = "logs-client",
                ComputerName = "logs-host",
                Module = module,
                DataSender = sender,
                MaxQueueSize = 1000,
                MaxValuesInPackage = 50,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(50),
                RequestTimeout = requestTimeout ?? TimeSpan.FromSeconds(1),
                ExceptionDeduplicatorWindow = TimeSpan.FromMinutes(10),
                MaxDeduplicatedMessages = 100,
            });

            collector.LogFolderReporter.FirstRetryDelay = TimeSpan.FromMilliseconds(20);
            collector.LogFolderReporter.MaxRetryDelay = TimeSpan.FromMilliseconds(40);

            return collector;
        }


        /// <summary>A server before log folder reports: any command package that holds one is refused as a whole.</summary>
        private class OldServerSender : IDataSender
        {
            private readonly object _lock = new object();
            private readonly List<(CommandRequestBase[] Commands, bool Accepted)> _packages = new List<(CommandRequestBase[], bool)>();

            private int _sends;

            private readonly List<string> _collectorErrors = new List<string>();

            // The values of the Collector errors sensor, as they were sent.
            internal List<string> CollectorErrors
            {
                get
                {
                    lock (_lock)
                        return _collectorErrors.ToList();
                }
            }

            internal int UnansweredSends { get; set; }

            internal bool RefuseReports { get; set; } = true;

            internal HttpStatusCode Refusal { get; set; } = HttpStatusCode.BadRequest;

            // How many packages with a report are refused before one is taken.
            internal int ReportsRefused { get; set; } = int.MaxValue;

            // A report gets no answer until its send is cancelled.
            internal bool HangReports { get; set; }

            // While set, a report is answered only once the task ends, cancelled or not.
            internal Task HoldReportUntil { get; set; }

            // The token of every send of a report.
            internal List<CancellationToken> ReportTokens
            {
                get
                {
                    lock (_lock)
                        return _reportTokens.ToList();
                }
            }

            private readonly List<CancellationToken> _reportTokens = new List<CancellationToken>();

            // How many sends of a report are held, as by a busy connection, until they are cancelled: nothing of them leaves.
            internal int HoldReportsUnsent { get; set; }

            private int _heldUnsent;

            internal int HeldUnsent => Volatile.Read(ref _heldUnsent);

            // The per-path error of a report that is taken; null for none.
            internal string PathError { get; set; }

            // Every package without a report is answered 503.
            internal bool FailRegistrations { get; set; }

            internal int Packages
            {
                get
                {
                    lock (_lock)
                        return _packages.Count;
                }
            }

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

            internal List<LogFolderRequest> Reports
            {
                get
                {
                    lock (_lock)
                        return _packages.Where(p => p.Accepted).SelectMany(p => p.Commands.OfType<LogFolderRequest>()).ToList();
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

            public async ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token)
            {
                var list = commands.ToArray();
                var isReport = list.Any(c => c is LogFolderRequest);

                if (isReport)
                {
                    var hold = HoldReportUntil;

                    lock (_lock)
                        _reportTokens.Add(token);

                    if (hold != null)
                    {
                        await hold.ConfigureAwait(false);
                        return new PackageSendingInfo(list.Length, null, "No answer in time");
                    }
                }

                if (isReport && HeldUnsent < HoldReportsUnsent)
                {
                    Interlocked.Increment(ref _heldUnsent);

                    try { await Task.Delay(System.Threading.Timeout.Infinite, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw new SendNotStartedException(token); }
                }

                if ((HangReports && isReport) || (FailRegistrations && !isReport))
                {
                    lock (_lock)
                        _packages.Add((list, false));

                    if (isReport)
                        await Task.Delay(System.Threading.Timeout.Infinite, token).ConfigureAwait(false);

                    return await Answer(HttpStatusCode.ServiceUnavailable).ConfigureAwait(false);
                }

                if (Interlocked.Increment(ref _sends) <= UnansweredSends)
                {
                    lock (_lock)
                        _packages.Add((list, false));

                    return new PackageSendingInfo(list.Length, null, "No connection could be made");
                }

                bool refused;

                lock (_lock)
                {
                    refused = RefuseReports && ReportsRefused > 0 && isReport;

                    if (refused)
                        ReportsRefused--;

                    _packages.Add((list, !refused));
                }

                var answer = await Answer(refused ? Refusal : HttpStatusCode.OK).ConfigureAwait(false);

                return isReport && !refused && PathError != null
                    ? answer.WithPathErrors(new Dictionary<string, string> { [list.OfType<LogFolderRequest>().First().Path] = PathError })
                    : answer;
            }

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
            {
                lock (_lock)
                    _collectorErrors.AddRange(items.OfType<StringSensorValue>().Where(v => v.Path.EndsWith("Collector errors", StringComparison.Ordinal)).Select(v => v.Value));

                return Answer(HttpStatusCode.OK);
            }

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => Answer(HttpStatusCode.OK);

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) => Answer(HttpStatusCode.OK);

            private static ValueTask<PackageSendingInfo> Answer(HttpStatusCode status)
            {
                using (var response = new HttpResponseMessage(status))
                    return new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, response));
            }
        }


        /// <summary>A sender that keeps a connection, and has none until <see cref="Connected"/>; a send goes all the same.</summary>
        private sealed class SenderNotConnected : OldServerSender, ICollectorTransport
        {
            internal bool Connected { get; set; }

            public void Start() { }

            public Task StopAsync(bool terminal) => Task.CompletedTask;

            public Task WaitForConnectionAsync(CancellationToken token) => Connected ? Task.CompletedTask : Task.Delay(System.Threading.Timeout.Infinite, token);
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
