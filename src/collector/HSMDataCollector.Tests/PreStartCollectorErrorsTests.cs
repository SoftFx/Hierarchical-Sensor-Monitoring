#if NET5_0_OR_GREATER
#nullable disable
#endif

using HSMDataCollector.Core;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #1772: an error reported while the collector takes no values (a configuration mistake before Start, or one
    /// between a Stop and the next Start) reaches the <c>Collector errors</c> sensor when the collector runs, once,
    /// with the number of times it was reported, and the store that keeps it is bounded. Asserted on the sensor's
    /// values as the sender received them; no logger is installed, as for a host that has none.
    /// </summary>
    public sealed class PreStartCollectorErrorsTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Error_reported_before_Start_reaches_Collector_errors_after_Start()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            {
                AddCollectorErrors(collector);

                Storage(collector).ReportError("pre-start configuration error");

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.Contains("pre-start configuration error"), Timeout),
                            "The error reported before Start never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Single(sender.Errors, v => v.Contains("pre-start configuration error"));
        }

        [Fact]
        public async Task Errors_repeated_before_Start_are_one_value_with_their_count()
        {
            var sender = new ErrorRecordingSender();

            // Without a deduplication window every report is let through: the store coalesces them.
            using (var collector = CreateCollector(sender, o => o.ExceptionDeduplicatorWindow = TimeSpan.Zero))
            {
                AddCollectorErrors(collector);

                var storage = Storage(collector);

                storage.ReportError("repeated configuration error");
                storage.ReportError("repeated configuration error");
                storage.ReportError("repeated configuration error");

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.StartsWith("repeated configuration error"), Timeout),
                            "The repeated error never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Equal(new[] { "repeated configuration error 3 times" }, sender.Errors.Where(v => v.StartsWith("repeated configuration error")));
        }

        [Fact]
        public async Task Collector_errors_added_after_the_error_and_before_Start_still_gets_it()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            {
                Storage(collector).ReportError("reported before the errors sensor");

                AddCollectorErrors(collector);

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.Contains("reported before the errors sensor"), Timeout),
                            "The error reported before Collector errors was added never reached it.");

                await collector.Stop();
            }

            Assert.Single(sender.Errors, v => v.Contains("reported before the errors sensor"));
        }

        [Fact]
        public async Task Without_Collector_errors_the_kept_errors_are_dropped_at_Start()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            {
                Storage(collector).ReportError("nobody listens");

                Assert.Equal(1, Processor(collector).PendingErrors.Count);

                await collector.Start();

                Assert.Equal(0, Processor(collector).PendingErrors.Count);

                await collector.Stop();
            }

            Assert.Empty(sender.Errors);
        }

        [Fact]
        public async Task The_store_is_bounded_and_says_how_many_it_dropped()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender, o => o.MaxDeduplicatedMessages = 3))
            {
                AddCollectorErrors(collector);

                var storage = Storage(collector);

                for (var i = 0; i < 5; i++)
                    storage.ReportError($"distinct error {i}");

                Assert.Equal(3, Processor(collector).PendingErrors.Count);

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.StartsWith("2 more collector error(s)"), Timeout),
                            "The number of dropped errors never reached Collector errors.");

                await collector.Stop();
            }

            var errors = sender.Errors;

            // The oldest two were dropped; the newest three are sent.
            Assert.DoesNotContain(errors, v => v == "distinct error 0" || v == "distinct error 1");
            Assert.Contains("distinct error 2", errors);
            Assert.Contains("distinct error 3", errors);
            Assert.Contains("distinct error 4", errors);
        }

        [Fact]
        public void A_collector_never_started_keeps_no_more_than_the_bound_and_disposes_quietly()
        {
            var collector = CreateCollector(new ErrorRecordingSender(), o => { o.MaxDeduplicatedMessages = 10; o.ExceptionDeduplicatorWindow = TimeSpan.Zero; });

            AddCollectorErrors(collector);

            var storage = Storage(collector);
            var pending = Processor(collector).PendingErrors;

            for (var i = 0; i < 1000; i++)
                storage.ReportError($"never started {i}");

            Assert.Equal(10, pending.Count);

            collector.Dispose();

            Assert.Equal(0, pending.Count);

            // A report after Dispose is not kept and does not throw.
            storage.ReportError("after dispose");

            Assert.Equal(0, pending.Count);
        }

        [Fact]
        public async Task Error_reported_while_stopped_after_a_Stop_reaches_Collector_errors_at_the_next_Start()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            {
                AddCollectorErrors(collector);

                await collector.Start();
                await collector.Stop();

                Storage(collector).ReportError("between two runs");

                Assert.Equal(1, Processor(collector).PendingErrors.Count);

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.Contains("between two runs"), Timeout),
                            "The error reported between two runs never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Single(sender.Errors, v => v.Contains("between two runs"));
        }

        [Fact]
        public async Task Error_reported_while_running_is_sent_at_once_and_not_kept()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            {
                AddCollectorErrors(collector);

                await collector.Start();

                Storage(collector).ReportError("while running");

                Assert.Equal(0, Processor(collector).PendingErrors.Count);
                Assert.True(await sender.WaitForAsync(v => v.Contains("while running"), Timeout),
                            "The error reported while running never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Single(sender.Errors, v => v.Contains("while running"));
        }

        [Fact]
        public async Task Errors_reported_from_many_threads_across_Start_arrive_once_each()
        {
            const int threads = 8;
            const int capPerThread = 2000;

            for (var round = 0; round < 5; round++)
            {
                var sender = new ErrorRecordingSender();
                var reported = new int[threads];
                long kept, sent;

                using (var collector = CreateCollector(sender, o => o.MaxDeduplicatedMessages = threads * capPerThread))
                {
                    AddCollectorErrors(collector);

                    var storage = Storage(collector);
                    var pending = Processor(collector).PendingErrors;
                    var done = 0;

                    // Each reporter reports until told to stop: before Start, while it is held in Starting, across
                    // the switch to Running, and after it.
                    var reporters = Enumerable.Range(0, threads).Select(t => Task.Run(() =>
                    {
                        for (var i = 0; i < capPerThread && Volatile.Read(ref done) == 0; i++)
                        {
                            storage.ReportError($"race {t}/{i}");
                            reported[t] = i + 1;
                            Thread.Sleep(1);
                        }
                    })).ToArray();

                    // Some reports are kept: the collector is stopped.
                    Assert.True(await WaitUntilAsync(() => pending.KeptReports >= threads), $"Round {round}: no report was kept before Start.");

                    // The start is held in Starting (its custom starting task), where reports are sent at once.
                    var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var start = collector.Start(hold.Task);

                    Assert.Equal(CollectorStatus.Starting, collector.Status);

                    var sentWhileStarting = pending.SentReports;

                    Assert.True(await WaitUntilAsync(() => pending.SentReports >= sentWhileStarting + threads), $"Round {round}: no report was sent while starting.");

                    // The switch to Running and the delivery of the kept reports race the reporters.
                    hold.SetResult(true);
                    await start;

                    Assert.Equal(CollectorStatus.Running, collector.Status);

                    var sentAtRunning = pending.SentReports;

                    Assert.True(await WaitUntilAsync(() => pending.SentReports >= sentAtRunning + threads), $"Round {round}: no report was sent while running.");

                    Volatile.Write(ref done, 1);
                    await Task.WhenAll(reporters);

                    kept = pending.KeptReports;
                    sent = pending.SentReports;

                    // The stop drains the data queue: every value accepted until then is sent.
                    await collector.Stop();
                }

                var total = reported.Sum();
                var raced = sender.Errors.Where(v => v.StartsWith("race ")).ToList();

                Assert.True(kept > 0 && sent > 0, $"Round {round}: kept {kept}, sent {sent}: both paths must be taken.");
                Assert.True(kept + sent >= total, $"Round {round}: kept {kept} + sent {sent} for {total} reports.");
                Assert.True(total == raced.Count, $"Round {round}: {raced.Count} values for {total} errors.");
                Assert.Equal(total, raced.Distinct().Count());
            }
        }

        [Fact]
        public async Task Error_refused_because_a_Stop_ended_between_check_and_send_is_kept_for_the_next_Start()
        {
            var sender = new ErrorRecordingSender();

            using (var collector = CreateCollector(sender))
            using (var reached = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                AddCollectorErrors(collector);

                await collector.Start();

                var pending = Processor(collector).PendingErrors;

                // The report finds the collector running, then waits right before its send.
                pending.BetweenCheckAndSendForTests = () => { reached.Set(); release.Wait(Timeout); };

                var report = Task.Run(() => Storage(collector).ReportError("raced with a stop"));

                Assert.True(reached.Wait(Timeout), "The report never reached its send.");

                pending.BetweenCheckAndSendForTests = null;

                // The whole stop runs there: the send that follows finds the collector stopped.
                await collector.Stop();

                release.Set();
                await report;

                Assert.Equal(1, pending.Count);
                Assert.DoesNotContain(sender.Errors, v => v.Contains("raced with a stop"));

                await collector.Start();

                Assert.True(await sender.WaitForAsync(v => v.Contains("raced with a stop"), Timeout),
                            "The error refused by the stopped collector never reached Collector errors.");

                await collector.Stop();
            }

            Assert.Single(sender.Errors, v => v.Contains("raced with a stop"));
        }


        private static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + Timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                    return true;

                await Task.Delay(5).ConfigureAwait(false);
            }

            return condition();
        }

        // The collection the processor reads its Collector errors sensor from is the one of the OS it runs on.
        private static void AddCollectorErrors(DataCollector collector)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                collector.Windows.AddCollectorErrors();
            else
                collector.Unix.AddCollectorErrors();
        }

        internal static SensorsStorage Storage(DataCollector collector) =>
            (SensorsStorage)typeof(DataCollector).GetField("_sensorsStorage", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(collector);

        internal static DataProcessor Processor(DataCollector collector) =>
            (DataProcessor)typeof(DataCollector).GetField("_dataProcessor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(collector);

        private static DataCollector CreateCollector(IDataSender sender, Action<CollectorOptions> configure = null)
        {
            var options = new CollectorOptions
            {
                AccessKey = "pre-start-errors-key",
                ClientName = "pre-start-errors-client",
                ComputerName = "pre-start-errors-host",
                Module = "pre-start-errors-module",
                DataSender = sender,
                PackageCollectPeriod = TimeSpan.FromMilliseconds(20),
                RequestTimeout = TimeSpan.FromSeconds(1),
            };

            configure?.Invoke(options);

            return new DataCollector(options);
        }

        /// <summary>Keeps the values of the <c>Collector errors</c> sensor it was sent.</summary>
        internal sealed class ErrorRecordingSender : IDataSender
        {
            private readonly object _lock = new object();
            private readonly List<string> _errors = new List<string>();

            internal List<string> Errors
            {
                get
                {
                    lock (_lock)
                        return _errors.ToList();
                }
            }

            internal async Task<bool> WaitForAsync(Func<string, bool> match, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow < deadline)
                {
                    if (Errors.Any(match))
                        return true;

                    await Task.Delay(10).ConfigureAwait(false);
                }

                return Errors.Any(match);
            }

            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
            {
                lock (_lock)
                    _errors.AddRange(items.OfType<StringSensorValue>()
                                          .Where(v => v.Path != null && v.Path.EndsWith("Collector errors", StringComparison.Ordinal))
                                          .Select(v => v.Value));

                return Accepted();
            }

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) => SendDataAsync(items, token);

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) => Accepted();

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) => Accepted();

            private static ValueTask<PackageSendingInfo> Accepted() =>
                new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, 200, null));
        }
    }
}
