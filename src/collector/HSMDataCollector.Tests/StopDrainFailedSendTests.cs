#if NET5_0_OR_GREATER
#nullable disable
#endif

using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.Options;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #1747: the first failed value send ends the drain of a stop. What the value queues still
    /// hold is discarded and counted, and no queue behind the one that failed tries the same
    /// server again. The rule is the queues', so these tests use a host's own
    /// <see cref="IDataSender"/>: nothing here depends on the built-in HTTP client.
    ///
    /// Nothing is timed: a send that should not happen is seen as a recorded send, not as a
    /// stop that took long. Neither are the stop's clocks (#2131): the stop waits for the queue
    /// loops however long they take, and the drain's budget is never spent, unless a test sets
    /// them itself. Compiled into both collector test projects (net472 and net8.0).
    /// </summary>
    public sealed class StopDrainFailedSendTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Stop_with_a_sender_that_fails_makes_one_value_attempt_and_counts_the_rest()
        {
            var sender = new ScriptedSender { Mode = SenderMode.Down };
            var log = new InfoLog();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(log);

                var data = collector.CreateIntSensor("failed-send/data");
                var file = collector.CreateFileSensor("failed-send/file", "drain");
                await collector.Start();

                // Refused while the server is down; both wait in their queues for a next cycle
                // that the hour-long collect period never reaches.
                Assert.True(await sender.WaitForAsync(SendKind.Command, 1, Timeout), "The registration was never attempted.");

                file.AddValue("content");
                Assert.True(await sender.WaitForAsync(SendKind.File, 1, Timeout), "The file value was never attempted.");

                // Three packages of values (MaxValuesInPackage is 50).
                for (var i = 0; i < 120; i++)
                    data.AddValue(i);

                sender.Mode = SenderMode.DownAtStop;

                await collector.Stop();
            }

            var drained = sender.SendsIn(SenderMode.DownAtStop);
            var summary = "Sends inside the drain: " + string.Join(", ", drained);

            // One data package of three, and nothing from the file queue behind it.
            Assert.Equal(1, drained.Count(kind => kind == SendKind.Data));
            Assert.False(drained.Contains(SendKind.File), summary);

            // The remainder is counted as a discarded remainder always was.
            Assert.Contains("Data queue discarded 120 item(s) during collector shutdown.", log.Infos);
            Assert.Contains("File queue discarded 1 item(s) during collector shutdown.", log.Infos);
        }

        [Fact]
        public async Task Failed_priority_send_ends_the_drain_for_the_value_queues_behind_it()
        {
            var sender = new ScriptedSender { Mode = SenderMode.Down };
            var log = new InfoLog();

            using (var collector = CreateCollector(sender))
            {
                collector.AddCustomLogger(log);

                var priority = collector.CreateIntSensor("failed-send/priority", new InstantSensorOptions { IsPrioritySensor = true });
                var data = collector.CreateIntSensor("failed-send/data");
                var file = collector.CreateFileSensor("failed-send/file", "drain");
                await collector.Start();

                Assert.True(await sender.WaitForAsync(SendKind.Command, 1, Timeout), "The registration was never attempted.");

                priority.AddValue(1);
                Assert.True(await sender.WaitForAsync(SendKind.Priority, 1, Timeout), "The priority value was never attempted.");

                file.AddValue("content");
                Assert.True(await sender.WaitForAsync(SendKind.File, 1, Timeout), "The file value was never attempted.");

                data.AddValue(2);

                sender.Mode = SenderMode.DownAtStop;

                await collector.Stop();
            }

            // The registrations are tried once, then the first value queue once; that send
            // fails and is the last send of the stop.
            Assert.Equal(new[] { SendKind.Command, SendKind.Priority }, sender.SendsIn(SenderMode.DownAtStop));

            Assert.Contains("Priority data queue discarded 1 item(s) during collector shutdown.", log.Infos);
            Assert.Contains("Data queue discarded 1 item(s) during collector shutdown.", log.Infos);
            Assert.Contains("File queue discarded 1 item(s) during collector shutdown.", log.Infos);
        }

        [Fact]
        public async Task Failed_registration_send_does_not_end_the_drain_of_the_values()
        {
            var sender = new ScriptedSender { Mode = SenderMode.CommandsDown };

            using (var collector = CreateCollector(sender))
            {
                var data = collector.CreateIntSensor("failed-send/registration");
                await collector.Start();

                Assert.True(await sender.WaitForAsync(SendKind.Command, 1, Timeout), "The registration was never attempted.");

                data.AddValue(4242);

                sender.Mode = SenderMode.CommandsDownAtStop;

                await collector.Stop();
            }

            // As in the native drain: the pending registrations are posted once, and the values
            // are drained whatever that post returned.
            Assert.Equal(new[] { SendKind.Command, SendKind.Data }, sender.SendsIn(SenderMode.CommandsDownAtStop));
            Assert.Contains(4242, sender.DeliveredInts);
        }

        // #2131: on a busy host the continuation of a queue's loop can wait for a thread longer than the stop's bound
        // for that loop (1 s here), and the stop gives the loop up. The registrations of a command loop given up were
        // left out of the drain, and the stop sent the values only. The hold below keeps the command loop past its
        // bound in the log call that follows its failed send, as a thread-starved continuation would.
        [Fact]
        public async Task Registrations_of_a_loop_the_stop_gave_up_are_drained_once_it_has_ended()
        {
            var sender = new ScriptedSender { Mode = SenderMode.CommandsDown };
            var hold = new CommandLoopHold();

            try
            {
                using (var collector = CreateCollector(sender))
                {
                    collector.AddCustomLogger(hold);

                    // The loops' real bound, which the held loop misses; let go once the stop has given the loop up: the
                    // drain's budget is made after the loops' stop. The budget is held, so the end of the loop is not
                    // raced against a clock.
                    collector.QueueLoopStopWaitForTests = wait => wait;
                    collector.StopDrainBudgetForTests = budget =>
                    {
                        hold.Release();
                        return new CancellationTokenSource();
                    };

                    var data = collector.CreateIntSensor("failed-send/held-registration");
                    await collector.Start();

                    Assert.True(hold.WaitHeld(Timeout), "The command loop never logged its failed registration.");

                    data.AddValue(4242);

                    sender.Mode = SenderMode.CommandsDownAtStop;

                    await collector.Stop();
                }
            }
            finally
            {
                hold.Release();
            }

            // As if the loop had stopped in time: the registrations first, then the values.
            Assert.Equal(new[] { SendKind.Command, SendKind.Data }, sender.SendsIn(SenderMode.CommandsDownAtStop));
            Assert.Contains(4242, sender.DeliveredInts);

            Assert.Contains("Command queue processor did not stop within 00:00:01. IDataSender may ignore cancellation.", hold.Errors);
            Assert.Contains("Command queue processor stopped after the stop had given it up; its queue is drained within the stop budget.", hold.Infos);
        }

        // #2131, rule 8: a loop that does not end within the drain's budget keeps its queue out of the drain, and what
        // that queue still holds when the collector is disposed is lost with it, said with its count.
        [Fact]
        public async Task Registrations_of_a_loop_that_did_not_end_within_the_budget_are_counted_at_dispose()
        {
            var sender = new ScriptedSender { Mode = SenderMode.CommandsDown };
            var hold = new CommandLoopHold();

            try
            {
                using (var collector = CreateCollector(sender))
                {
                    collector.AddCustomLogger(hold);

                    // The loops' real bound, which the held loop misses. The budget is spent before the drain begins, and
                    // the loop is still held.
                    collector.QueueLoopStopWaitForTests = wait => wait;
                    collector.StopDrainBudgetForTests = budget =>
                    {
                        var spent = new CancellationTokenSource();
                        spent.Cancel();
                        return spent;
                    };

                    collector.CreateIntSensor("failed-send/lost-registration");
                    await collector.Start();

                    Assert.True(hold.WaitHeld(Timeout), "The command loop never logged its failed registration.");

                    sender.Mode = SenderMode.CommandsDownAtStop;

                    await collector.Stop();
                }
            }
            finally
            {
                hold.Release();
            }

            Assert.Empty(sender.SendsIn(SenderMode.CommandsDownAtStop));
            Assert.DoesNotContain(hold.Infos, info => info.StartsWith("Command queue processor stopped after the stop had given it up"));
            Assert.Contains("Command queue discarded 1 item(s) during collector shutdown.", hold.Infos);
        }


        private static DataCollector CreateCollector(IDataSender sender)
        {
            // The stop's clocks are out of the way (#2131): on a busy host a loop's continuation can wait past its
            // bound for a thread, and the drain behind it past its budget.
            var collector = new DataCollector(new CollectorOptions
            {
                AccessKey = "failed-send-key",
                ClientName = "failed-send-client",
                ComputerName = "failed-send-host",
                Module = "failed-send-module",
                DataSender = sender,
                MaxQueueSize = 1000,
                MaxValuesInPackage = 50,
                PackageCollectPeriod = TimeSpan.FromHours(1),
                RequestTimeout = TimeSpan.FromSeconds(1),
                ExceptionDeduplicatorWindow = TimeSpan.FromMinutes(10),
                MaxDeduplicatedMessages = 100,
            });

            collector.QueueLoopStopWaitForTests = _ => System.Threading.Timeout.InfiniteTimeSpan;
            collector.StopDrainBudgetForTests = _ => new CancellationTokenSource();

            return collector;
        }


        private enum SendKind
        {
            Data,
            Priority,
            Command,
            File,
        }

        private enum SenderMode
        {
            /// <summary>Every send fails at once, with no answer.</summary>
            Down,

            /// <summary>As <see cref="Down"/>; a name of its own for the sends of the stop.</summary>
            DownAtStop,

            /// <summary>Registrations fail at once, with no answer; values are accepted.</summary>
            CommandsDown,

            /// <summary>As <see cref="CommandsDown"/>; a name of its own for the sends of the stop.</summary>
            CommandsDownAtStop,
        }

        private sealed class ScriptedSender : IDataSender
        {
            private readonly object _lock = new object();
            private readonly List<KeyValuePair<SenderMode, SendKind>> _sends = new List<KeyValuePair<SenderMode, SendKind>>();
            private readonly List<int> _deliveredInts = new List<int>();

            private int _mode;

            internal SenderMode Mode
            {
                get => (SenderMode)Volatile.Read(ref _mode);
                set => Volatile.Write(ref _mode, (int)value);
            }

            internal List<int> DeliveredInts
            {
                get
                {
                    lock (_lock)
                        return _deliveredInts.ToList();
                }
            }

            internal List<SendKind> SendsIn(SenderMode mode)
            {
                lock (_lock)
                    return _sends.Where(s => s.Key == mode).Select(s => s.Value).ToList();
            }

            internal async Task<bool> WaitForAsync(SendKind kind, int count, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;

                while (true)
                {
                    lock (_lock)
                        if (_sends.Count(s => s.Value == kind) >= count)
                            return true;

                    if (DateTime.UtcNow >= deadline)
                        return false;

                    await Task.Delay(10).ConfigureAwait(false);
                }
            }

            public void Dispose() { }

            public ValueTask<ConnectionResult> TestConnectionAsync() => new ValueTask<ConnectionResult>(ConnectionResult.Ok);

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
                Send(SendKind.Data, items.ToList());

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
                Send(SendKind.Priority, items.ToList());

            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) =>
                Send(SendKind.Command, null);

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) =>
                Send(SendKind.File, null);

            private ValueTask<PackageSendingInfo> Send(SendKind kind, List<SensorValueBase> values)
            {
                var mode = Mode;

                lock (_lock)
                    _sends.Add(new KeyValuePair<SenderMode, SendKind>(mode, kind));

                var commandsOnly = mode == SenderMode.CommandsDown || mode == SenderMode.CommandsDownAtStop;

                if (!commandsOnly || kind == SendKind.Command)
                    return new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, null, "No connection could be made"));

                if (values != null)
                    lock (_lock)
                        _deliveredInts.AddRange(values.OfType<IntSensorValue>().Select(v => v.Value));

                return new ValueTask<PackageSendingInfo>(new PackageSendingInfo(1, 200, null));
            }
        }

        /// <summary>
        /// Holds the command queue's loop in the log call that follows its first failed send, until
        /// <see cref="Release"/>. Records the Info and Error lines.
        /// </summary>
        private sealed class CommandLoopHold : ICollectorLogger
        {
            private readonly ManualResetEventSlim _held = new ManualResetEventSlim();
            private readonly ManualResetEventSlim _released = new ManualResetEventSlim();
            private readonly List<string> _infos = new List<string>();
            private readonly List<string> _errors = new List<string>();

            private int _holds;

            internal List<string> Infos
            {
                get
                {
                    lock (_infos)
                        return _infos.ToList();
                }
            }

            internal List<string> Errors
            {
                get
                {
                    lock (_errors)
                        return _errors.ToList();
                }
            }

            internal bool WaitHeld(TimeSpan timeout) => _held.Wait(timeout);

            internal void Release() => _released.Set();

            public void Debug(string message) => HoldOnce(message);

            public void Info(string message)
            {
                lock (_infos)
                    _infos.Add(message);
            }

            public void Error(string message)
            {
                lock (_errors)
                    _errors.Add(message);

                HoldOnce(message);
            }

            public void Error(Exception ex) { }

            private void HoldOnce(string message)
            {
                if (!message.StartsWith("Queue: Command,", StringComparison.Ordinal) || Interlocked.Exchange(ref _holds, 1) == 1)
                    return;

                _held.Set();
                _released.Wait();
            }
        }

        private sealed class InfoLog : ICollectorLogger
        {
            private readonly List<string> _infos = new List<string>();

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

            public void Error(string message) { }

            public void Error(Exception ex) { }
        }
    }
}
