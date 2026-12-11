#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.DefaultSensors;
using HSMDataCollector.DefaultSensors.Windows;
using Xunit;

namespace HSMDataCollector.Tests
{
    /// <summary>
    /// #1102-E1: multi-instance performance-counter resolution. The legacy logic bound the first
    /// instance whose name CONTAINS the filter, once, forever — so "App" could bind to "AppService"
    /// (another process), and an instance-index reshuffle after a neighbor process exit silently
    /// switched the counter to another process's data. Per-process categories must bind by PID and
    /// re-validate the binding on every read; name-only categories must prefer an exact name match.
    /// </summary>
    public sealed class PerformanceCounterInstanceResolutionTests
    {
        private const string Category = "Process";
        private const string PidCounter = "ID Process";
        private const string ValueCounter = "% Processor Time";
        private const int OwnPid = 4242;

        [Fact]
        public void Pid_category_binds_to_instance_with_matching_pid_not_first_name_match()
        {
            // "App" (another process) sorts before "App#1" (ours) and contains the filter.
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: 999, value: 11.0)
                .WithInstance("AppService", pid: 1000, value: 22.0)
                .WithInstance("App#1", pid: OwnPid, value: 33.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.NotNull(counter);
                Assert.Equal(33.0, counter.NextValue());
            }
        }

        [Fact]
        public void Pid_category_returns_null_when_no_instance_has_matching_pid()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: 999, value: 11.0)
                .WithInstance("AppService", pid: 1000, value: 22.0);

            var counter = CreateProcessAwareCounter(source, "App");

            Assert.Null(counter);
        }

        [Fact]
        public void Instance_reshuffle_rebinds_to_the_instance_that_now_hosts_our_pid()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: 999, value: 11.0)
                .WithInstance("App#1", pid: OwnPid, value: 33.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.Equal(33.0, counter.NextValue());

                // Neighbor "App" exits -> Windows renames "App#1" to "App" (index reshuffle).
                // The old binding "App#1" no longer exists; reading it returns ANOTHER process's data
                // unless the binding is re-validated.
                source.Reset()
                    .WithInstance("App", pid: OwnPid, value: 55.0);

                Assert.Equal(55.0, counter.NextValue());
            }
        }

        [Fact]
        public void Reshuffle_that_reuses_the_bound_instance_name_for_another_process_is_detected()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 33.0)
                .WithInstance("App#1", pid: 999, value: 11.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.Equal(33.0, counter.NextValue());

                // Our instance got renamed to "App#1" while a NEW process took the name "App":
                // the bound name still exists, but it now belongs to someone else.
                source.Reset()
                    .WithInstance("App", pid: 999, value: 11.0)
                    .WithInstance("App#1", pid: OwnPid, value: 77.0);

                Assert.Equal(77.0, counter.NextValue());
            }
        }

        [Fact]
        public void Name_resolution_prefers_exact_match_over_contains()
        {
            var instances = new[] { "AppService", "App" };

            Assert.Equal("App", PerformanceCounterInstanceResolver.ResolveByName(instances, "App"));
        }

        [Fact]
        public void Name_resolution_falls_back_to_contains_match()
        {
            var instances = new[] { "C: D:", "E:" };

            Assert.Equal("C: D:", PerformanceCounterInstanceResolver.ResolveByName(instances, "C:"));
        }

        [Fact]
        public void Name_resolution_returns_null_when_nothing_matches()
        {
            Assert.Null(PerformanceCounterInstanceResolver.ResolveByName(new[] { "X", "Y" }, "App"));
        }

        [Fact]
        public void Process_and_clr_categories_are_pid_resolvable()
        {
            Assert.True(PerformanceCounterInstanceResolver.TryGetPidCounterName("Process", out var processPid));
            Assert.Equal("ID Process", processPid);

            Assert.True(PerformanceCounterInstanceResolver.TryGetPidCounterName(".NET CLR Memory", out var clrPid));
            Assert.Equal("Process ID", clrPid);

            Assert.False(PerformanceCounterInstanceResolver.TryGetPidCounterName("Processor", out _));
            Assert.False(PerformanceCounterInstanceResolver.TryGetPidCounterName("LogicalDisk", out _));
        }

        [Fact]
        public void Pid_binding_applies_only_when_the_filter_targets_the_current_process()
        {
            // The current-process sensors (Process CPU/Memory/Threads, process time-in-GC) bind by PID.
            Assert.True(PerformanceCounterInstanceResolver.ShouldBindByPid("Process", "myservice", "myservice", out var pidCounter));
            Assert.Equal("ID Process", pidCounter);

            Assert.True(PerformanceCounterInstanceResolver.ShouldBindByPid(".NET CLR Memory", "MyService", "myservice", out _));

            // The SYSTEM-wide time-in-GC sensor uses the "_Global_" pseudo-instance of
            // ".NET CLR Memory" — it has no PID and must resolve by name, or the sensor
            // silently fails to initialize.
            Assert.False(PerformanceCounterInstanceResolver.ShouldBindByPid(".NET CLR Memory", "_Global_", "myservice", out _));

            // A filter naming a DIFFERENT process must not bind to the current process's PID.
            Assert.False(PerformanceCounterInstanceResolver.ShouldBindByPid("Process", "otherproc", "myservice", out _));

            // Non-process categories never bind by PID.
            Assert.False(PerformanceCounterInstanceResolver.ShouldBindByPid("Processor", "_Total", "myservice", out _));
        }

        [Fact]
        public void Repeated_reshuffles_never_return_another_process_value()
        {
            // Churn scenario: neighbor processes start and exit, so our PID keeps migrating between
            // instance names while foreign instances always match the filter too. Every single read
            // must return OUR value (42), never a neighbor's (13).
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 42.0)
                .WithInstance("App#1", pid: 901, value: 13.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                var ownInstanceNames = new[] { "App", "App#1", "App#2" };

                for (var round = 0; round < 100; round++)
                {
                    var ownName = ownInstanceNames[round % ownInstanceNames.Length];

                    source.Reset();
                    source.WithInstance(ownName, pid: OwnPid, value: 42.0);

                    foreach (var name in ownInstanceNames)
                    {
                        if (name != ownName)
                            source.WithInstance(name, pid: 900 + round, value: 13.0);
                    }

                    Assert.Equal(42.0, counter.NextValue());
                }
            }
        }

        [Fact]
        public void Rebinding_failure_throws_instead_of_returning_foreign_data()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 42.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.Equal(42.0, counter.NextValue());

                // Our process's instance disappears entirely (e.g. counters break); a foreign
                // instance still matches the name filter. The read must fail loudly, not silently
                // bind to the neighbor.
                source.Reset()
                    .WithInstance("App", pid: 999, value: 13.0);

                Assert.Throws<InvalidOperationException>(() => counter.NextValue());
            }
        }

        [Fact]
        public void Read_after_failed_rebinding_recovers_once_our_instance_returns()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 42.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.Equal(42.0, counter.NextValue());

                source.Reset().WithInstance("App", pid: 999, value: 13.0);
                Assert.Throws<InvalidOperationException>(() => counter.NextValue());

                // The instance comes back (counters repaired / process re-registered).
                source.Reset().WithInstance("App#1", pid: OwnPid, value: 77.0);

                Assert.Equal(77.0, counter.NextValue());
            }
        }

        /// <summary>
        /// #2154: a rebind that found our instance but could not create its value counter (the
        /// performance data is being rebuilt while a process starts or stops) used to leave the PID
        /// counter behind as if bound. A released counter still answers, so the next read found the
        /// binding "still ours" and dereferenced a value counter that never was.
        /// </summary>
        [Fact]
        public void Read_recovers_after_a_rebind_failed_to_create_the_value_counter()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 42.0);

            using (var counter = CreateProcessAwareCounter(source, "App"))
            {
                Assert.Equal(42.0, counter.NextValue());

                // A second "App" starts: ours is renamed to "App#1", the name "App" is the newcomer's.
                source.Reset()
                    .WithInstance("App", pid: 999, value: 13.0)
                    .WithInstance("App#1", pid: OwnPid, value: 77.0);

                source.CannotCreateValueCounter = true;

                Assert.Throws<InvalidOperationException>(() => counter.NextValue());

                // The failed candidate is not half bound.
                Assert.Equal(0, source.LiveCounters);

                source.CannotCreateValueCounter = false;

                Assert.Equal(77.0, counter.NextValue());
            }
        }

        /// <summary>
        /// #2154: the sensor's stop disposes its counter before it stops the collect loop, so a read
        /// can be in flight when the counters are released. It goes on with the counters it has
        /// validated: it must not find the value counter gone after its PID check.
        /// </summary>
        [Fact]
        public void Read_in_flight_when_the_sensor_stops_returns_the_value_of_the_pair_it_validated()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 42.0);

            var counter = CreateProcessAwareCounter(source, "App");

            using (var pidReadEntered = new ManualResetEventSlim(false))
            using (var releasePidRead = new ManualResetEventSlim(false))
            {
                source.HoldPidReads(pidReadEntered, releasePidRead);

                try
                {
                    var read = Task.Run(() => counter.NextValue());

                    Assert.True(pidReadEntered.Wait(TimeSpan.FromSeconds(10)), "The read never reached its PID check.");

                    counter.Dispose();
                    releasePidRead.Set();

                    Assert.Equal(42.0, read.Result);
                }
                finally
                {
                    // However this ends, the read must not stay parked on the gate: disposing the
                    // event does not wake a waiter.
                    releasePidRead.Set();
                }
            }
        }

        [Fact]
        public void Disposing_the_counter_disposes_underlying_counters()
        {
            var source = new FakeCounterSource(OwnPid)
                .WithInstance("App", pid: OwnPid, value: 33.0);

            var counter = CreateProcessAwareCounter(source, "App");
            counter.NextValue();
            counter.Dispose();

            Assert.Equal(0, source.LiveCounters);
        }

        private static ProcessAwarePerformanceCounter CreateProcessAwareCounter(FakeCounterSource source, string filter) =>
            ProcessAwarePerformanceCounter.TryCreate(source, Category, ValueCounter, PidCounter, filter, OwnPid);


        // Shared with PerformanceCounterIsolationTests, which stops a sensor on one of these counters.
        internal sealed class FakeCounterSource : IPerformanceCounterSource
        {
            private readonly Dictionary<string, (int Pid, double Value)> _instances = new Dictionary<string, (int, double)>(StringComparer.Ordinal);
            private int _liveCounters;

            // Set up by HoldPidReads: a PID read reports itself and waits to be released.
            private ManualResetEventSlim _pidReadEntered;
            private ManualResetEventSlim _releasePidRead;

            internal FakeCounterSource(int ownPid)
            {
                _ = ownPid;
            }

            internal int LiveCounters => _liveCounters;

            /// <summary>What the OS does to a counter creation while the performance data is rebuilt.</summary>
            internal bool CannotCreateValueCounter { get; set; }

            internal FakeCounterSource WithInstance(string name, int pid, double value)
            {
                _instances[name] = (pid, value);
                return this;
            }

            internal FakeCounterSource Reset()
            {
                _instances.Clear();
                return this;
            }

            /// <summary>
            /// From now on every PID read signals <paramref name="entered"/> and waits for
            /// <paramref name="release"/>: the stand-in for an OS read that is still running when
            /// the sensor's stop disposes the counter.
            /// </summary>
            internal FakeCounterSource HoldPidReads(ManualResetEventSlim entered, ManualResetEventSlim release)
            {
                _pidReadEntered = entered;
                _releasePidRead = release;
                return this;
            }

            public string[] GetInstanceNames(string category) => _instances.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray();

            public IPerformanceCounter Create(string category, string counter, string instance)
            {
                if (counter == ValueCounter && CannotCreateValueCounter)
                    throw new InvalidOperationException($"Counter '{counter}' cannot be created while the performance data is rebuilt.");

                return new FakeCounter(this, counter, instance);
            }


            private sealed class FakeCounter : IPerformanceCounter
            {
                private readonly FakeCounterSource _source;
                private readonly string _counter;
                private readonly string _instance;
                private bool _disposed;

                internal FakeCounter(FakeCounterSource source, string counter, string instance)
                {
                    _source = source;
                    _counter = counter;
                    _instance = instance;
                    System.Threading.Interlocked.Increment(ref source._liveCounters);
                }

                public double NextValue()
                {
                    // No disposed check: like the real PerformanceCounter on both runtimes, a released
                    // counter still answers (#2154 depends on it).
                    if (_counter == PidCounter && _source._releasePidRead != null)
                    {
                        _source._pidReadEntered.Set();
                        _source._releasePidRead.Wait();
                    }

                    if (!_source._instances.TryGetValue(_instance, out var data))
                        throw new InvalidOperationException($"Instance '{_instance}' does not exist (the real PerformanceCounter throws once the instance disappears).");

                    return _counter == PidCounter ? data.Pid : data.Value;
                }

                public void Dispose()
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    System.Threading.Interlocked.Decrement(ref _source._liveCounters);
                }
            }
        }
    }
}
