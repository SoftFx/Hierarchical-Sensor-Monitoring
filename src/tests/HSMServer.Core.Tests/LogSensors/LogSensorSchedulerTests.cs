using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using Xunit;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>
    /// The scheduler of the sensors from logs (#2041) over a fake store, clock and products' queues: the windows it asks
    /// for, the cursors it keeps and a restart catches up from, the backoff of a class and tenant and of a refused job, the
    /// busy store asked again, the limits of concurrency and of the tick's budget, and what it posts.
    /// </summary>
    public sealed class LogSensorSchedulerTests
    {
        // 10:07:30: the latest settled 5-minute window ends at 10:05, the latest 15-minute one at 10:00.
        private static readonly DateTime T0 = new(2026, 12, 5, 10, 7, 30, DateTimeKind.Utc);

        private readonly Guid _gateway = Guid.NewGuid();
        private readonly FakeStore _client = new();
        private readonly FakeValues _values = new();
        private readonly MemoryState _stateStore = new();
        private DateTime _now = T0;


        private LogSensorScheduler Scheduler(LogStoreOptions store = null, LogSensorInputs inputs = null, LogSensorOptions options = null) =>
            new(store ?? Store(Target(ui: "https://logs.example.com/vmui")), _client, null,
                () => inputs ?? Inputs([Product(_gateway, "gw", "gateway")]), _values, _stateStore, options, () => _now);

        private static string StreamsJob => LogSensorPlanner.StreamsKey("standard", Tenant);


        [Fact]
        public async Task TheFirstTick_ReadsTheLatestSettledWindows_HalfOpen_ScopedToTheProductsNames()
        {
            var scheduler = Scheduler();

            await scheduler.TickAsync();

            var streams = Assert.Single(_client.Calls, c => c.Query.Contains("count() lines, sum_len(_msg) bytes, max(_time) last"));
            Assert.StartsWith("_time:[2026-12-05T10:00:00Z,2026-12-05T10:05:00Z)", streams.Query);
            Assert.Equal("{product in (\"gw\")}", streams.Scope.ExtraStreamFilters);

            var credentials = Assert.Single(_client.Calls, c => c.Query.Contains("extract_regexp"));
            Assert.StartsWith("_time:[2026-12-05T09:00:00Z,2026-12-05T10:00:00Z)", credentials.Query);

            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), scheduler.CursorOf(StreamsJob));
            Assert.NotNull(_stateStore.Entity);
        }

        [Fact]
        public async Task Values_ArePostedToTheirProducts_AndTheDiagnosticOnlyWhenItChanges()
        {
            _client.Answer = (query, _) => query.Contains("max(_time) last")
                ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z"))
                : Rows();
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            var paths = _values.Posted(_gateway).Select(v => v.Value.Path).ToList();
            Assert.Contains(".logs/gateway/main/Lines", paths);
            Assert.Contains(".logs/gateway/main/Last line", paths);
            Assert.Contains(".logs/Log sensors", paths);
            Assert.True(((BoolSensorValue)_values.Posted(_gateway).Single(v => v.Value.Path == ".logs/Log sensors").Value).Value);

            _values.Clear();
            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.DoesNotContain(_values.Posted(_gateway), v => v.Value.Path == ".logs/Log sensors");
            Assert.Contains(_values.Posted(_gateway), v => v.Value.Path == ".logs/gateway/main/Last line");
        }

        [Fact]
        public async Task ARestart_CatchesUpItsDowntime_FromTheSavedCursors_OldestFirst_AFewWindowsPerTick()
        {
            await Scheduler().TickAsync();
            _client.Calls.Clear();

            // Down for an hour; a new scheduler over the same saved state.
            _now += TimeSpan.FromHours(1);
            var restarted = Scheduler();
            await restarted.TickAsync();

            var ends = _client.Calls.Where(c => c.Query.Contains("max(_time) last")).Select(c => c.Query[..49]).ToList();
            Assert.Equal(
                [
                    "_time:[2026-12-05T10:05:00Z,2026-12-05T10:10:00Z)",
                    "_time:[2026-12-05T10:10:00Z,2026-12-05T10:15:00Z)",
                    "_time:[2026-12-05T10:15:00Z,2026-12-05T10:20:00Z)",
                    "_time:[2026-12-05T10:20:00Z,2026-12-05T10:25:00Z)",
                ], ends);
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(25), restarted.CursorOf(StreamsJob));

            _client.Calls.Clear();
            await restarted.TickAsync();
            Assert.Equal("_time:[2026-12-05T10:25:00Z,2026-12-05T10:30:00Z)", _client.Calls.First(c => c.Query.Contains("max(_time) last")).Query[..49]);
        }

        [Fact]
        public async Task WindowsBeyondTheHorizon_AreSkipped_AndCounted()
        {
            await Scheduler().TickAsync();

            _now += TimeSpan.FromHours(3);
            var restarted = Scheduler(options: LogSensorOptions.Default with { CatchUpHorizon = TimeSpan.FromHours(1) });
            await restarted.TickAsync();

            var counters = restarted.TakeCounters();
            Assert.True(counters.SkippedWindows > 0);
            Assert.Equal(0, restarted.TakeCounters().SkippedWindows);
        }

        [Fact]
        public async Task ASkipWhileWindowsAreInFlight_IsNotUndoneByTheirPosts_NorCountedAgain()
        {
            var gate = new TaskCompletionSource();
            _values.Gate = gate.Task;
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();
            var scheduler = Scheduler(options: LogSensorOptions.Default with { CatchUpHorizon = TimeSpan.FromHours(1), TickBudget = TimeSpan.FromMilliseconds(50) });

            // The window ending 10:05 is in flight: its product's queue does not answer.
            await scheduler.TickAsync();
            Assert.Null(scheduler.CursorOf(StreamsJob));

            // Three hours on, the windows beyond the horizon are skipped while it is still in flight; the store refuses the
            // streams query (backing off only that job), so no later window is in flight behind it.
            var answer = _client.Answer;
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Refused, "busy") : Rows();
            _now += TimeSpan.FromHours(3);
            await scheduler.TickAsync();
            _client.Answer = answer;
            var skipped = scheduler.TakeCounters().SkippedWindows;
            Assert.True(skipped > 0);

            gate.SetResult();
            await scheduler.WhenPosted();

            // Its post does not take the cursor back before the skip (12:00, an hour before the latest window), so the next
            // tick skips nothing again.
            Assert.Equal(T0.Date.AddHours(12), scheduler.CursorOf(StreamsJob));

            // A minute on (past the job's 30 s backoff, the same latest windows): the windows after the skip are read.
            _now += TimeSpan.FromMinutes(1);
            await scheduler.TickAsync();
            Assert.Equal(0, scheduler.TakeCounters().SkippedWindows);
            Assert.Contains(_client.Calls, c => c.Query.StartsWith("_time:[2026-12-05T12:00:00Z,2026-12-05T12:05:00Z)", StringComparison.Ordinal));
        }

        [Fact]
        public async Task AClassAndTenantThatCannotBeRead_BacksOff_From30SecondsUpTo15Minutes()
        {
            _client.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "connection refused");
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            Assert.Single(_client.Calls);
            Assert.Equal(1, scheduler.TakeCounters().FailedQueries);

            _now += TimeSpan.FromSeconds(20);
            await scheduler.TickAsync();
            Assert.Single(_client.Calls);

            _now += TimeSpan.FromSeconds(15);
            await scheduler.TickAsync();
            Assert.Equal(2, _client.Calls.Count);

            // The second failure waits a minute.
            _now += TimeSpan.FromSeconds(45);
            await scheduler.TickAsync();
            Assert.Equal(2, _client.Calls.Count);

            var status = Assert.Single(scheduler.Targets());
            Assert.Contains("connection refused", status.LastError);
            Assert.Equal(_now.AddSeconds(15), status.NextAttempt);

            // It answers again: the cursor did not move while it was away, so the windows are read now.
            _client.Answer = null;
            _now += TimeSpan.FromMinutes(1);
            await scheduler.TickAsync();
            Assert.Null(Assert.Single(scheduler.Targets()).LastError);
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), scheduler.CursorOf(StreamsJob));
        }

        [Theory]
        [InlineData(LogStoreCallStatus.MissingSecret)]
        [InlineData(LogStoreCallStatus.Unauthorized)]
        public async Task AMissingOrRefusedLogin_WaitsTheLongestBackoffAtOnce(LogStoreCallStatus status)
        {
            _client.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(status, "login");
            var scheduler = Scheduler();

            await scheduler.TickAsync();

            Assert.Equal(_now + TimeSpan.FromMinutes(15), Assert.Single(scheduler.Targets()).NextAttempt);
        }

        [Fact]
        public async Task ABusyStore_IsAskedAgainAtTheNextTick_WithoutBackoff()
        {
            _client.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Busy, "429");
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            var first = _client.Calls.Count;

            _now += TimeSpan.FromSeconds(1);
            await scheduler.TickAsync();

            Assert.True(_client.Calls.Count > first);
            Assert.Null(scheduler.CursorOf(StreamsJob));
        }

        [Fact]
        public async Task ARefusedQuery_BacksOffOnlyItsJob()
        {
            var inputs = Inputs([Product(_gateway, "gw", "gateway")], ("gateway", [Definition("Broken")]));
            _client.Answer = (query, _) => query.Contains("(level:error)")
                ? LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Refused, "cannot parse")
                : Rows();
            var scheduler = Scheduler(inputs: inputs);

            await scheduler.TickAsync();
            Assert.Contains(_client.Calls, c => c.Query.Contains("max(_time) last"));
            Assert.Null(Assert.Single(scheduler.Targets()).LastError);

            // Within its 30 s the job is not asked again; the class and tenant are not held back by it.
            _client.Calls.Clear();
            _now += TimeSpan.FromSeconds(20);
            await scheduler.TickAsync();
            Assert.DoesNotContain(_client.Calls, c => c.Query.Contains("(level:error)"));

            _now += TimeSpan.FromSeconds(15);
            await scheduler.TickAsync();
            Assert.Contains(_client.Calls, c => c.Query.Contains("(level:error)"));
            Assert.Null(scheduler.CursorOf(LogSensorPlanner.DefinitionKey("standard", Tenant, "gateway", "broken")));

            await scheduler.WhenPosted();
            var diagnostic = _values.Posted(_gateway).Last(v => v.Value.Path == ".logs/Log sensors");
            Assert.False(((BoolSensorValue)diagnostic.Value).Value);
            Assert.Contains("Broken", diagnostic.Value.Comment);
        }

        [Fact]
        public async Task AtMostTwoQueriesRunAtATime_AndOnePerClass()
        {
            var store = Store(Target("short"), Target("standard"), Target("long"));
            var inputs = Inputs([Product(_gateway, "gw", "gateway")], ("gateway", [Definition("A"), Definition("B")]));
            _client.Delay = TimeSpan.FromMilliseconds(30);

            await Scheduler(store, inputs).TickAsync();

            Assert.Equal(12, _client.Calls.Count);
            Assert.Equal(2, _client.MaxInFlight);
            Assert.Equal(1, _client.MaxInFlightPerClass);
        }

        [Fact]
        public async Task NoQueryStarts_AfterTheTicksBudget()
        {
            _client.Answer = (_, _) =>
            {
                _now += TimeSpan.FromSeconds(30);
                return Rows();
            };

            await Scheduler(inputs: Inputs([Product(_gateway, "gw", "gateway")], ("gateway", [Definition("A"), Definition("B"), Definition("C")]))).TickAsync();

            // Five jobs; the second query starts at 30 s, the third would at 60 s: past the 50-s budget.
            Assert.Equal(2, _client.Calls.Count);
        }

        [Fact]
        public async Task ValuesTheProductsQueueDidNotAdd_AreCounted_AndTheCursorStillMoves()
        {
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();
            _values.Refuse = path => path.EndsWith("/Lines") ? "The sensor rejected the value." : null;
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.Equal(1, scheduler.TakeCounters().ValuesNotPosted);
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), scheduler.CursorOf(StreamsJob));
        }

        [Fact]
        public async Task ARowWithoutBytes_PostsItsLines_AndCountsTheBytesNotPosted()
        {
            _client.Answer = (query, _) => query.Contains("sum_len(_msg) bytes")
                ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z", bytes: null))
                : Rows();
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            var paths = _values.Posted(_gateway).Select(v => v.Value.Path).ToList();
            Assert.Contains(".logs/gateway/main/Lines", paths);
            Assert.DoesNotContain(".logs/gateway/main/Bytes", paths);
            Assert.Equal(1, scheduler.TakeCounters().ValuesNotPosted);
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), scheduler.CursorOf(StreamsJob));
        }

        [Fact]
        public async Task ValuesForABlockedSensor_AreNotLost_ButCountedApart()
        {
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();
            _values.Refuse = path => path == ".logs/gateway/main/Lines" ? ServerValueAnswers.Blocked : null;
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            var counters = scheduler.TakeCounters();
            Assert.Equal((0L, 1L), (counters.ValuesNotPosted, counters.ValuesBlocked));
            Assert.Contains(_values.Posted(_gateway), v => v.Value.Path == ".logs/gateway/main/Last line");
        }

        [Fact]
        public async Task AValueAtAPathOfAnotherType_IsNamedByTheProductsDiagnostic_UntilItIsAddedAgain()
        {
            const string path = ".logs/gateway/main/Lines";
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();
            _values.Refuse = p => p == path ? "The path holds a Double sensor, the value is Integer; it is left as it is." : null;
            var scheduler = Scheduler();

            await scheduler.TickAsync();
            await scheduler.WhenPosted();
            Assert.Equal(0, scheduler.TakeCounters().ValuesNotPosted);

            // The next tick's diagnostic names the path and what to do.
            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            var diagnostic = _values.Posted(_gateway).Last(v => v.Value.Path == ".logs/Log sensors");
            Assert.False(((BoolSensorValue)diagnostic.Value).Value);
            Assert.Contains(path + " is not posted: The path holds a Double sensor, the value is Integer", diagnostic.Value.Comment);
            Assert.Contains("rename the log-based sensor", diagnostic.Value.Comment);

            // Fixed at the path: the value is added, and the diagnostic is clear again.
            _values.Refuse = null;
            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();
            await scheduler.WhenPosted();
            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.True(((BoolSensorValue)_values.Posted(_gateway).Last(v => v.Value.Path == ".logs/Log sensors").Value).Value);
        }

        [Fact]
        public async Task ATickThatThrows_IsLogged_AndTheNextGoesOn()
        {
            var calls = 0;
            var scheduler = new LogSensorScheduler(Store(), _client, null, () => ++calls == 1 ? throw new InvalidOperationException("model") : Inputs([Product(_gateway, "gw")]),
                _values, _stateStore, null, () => _now);

            await scheduler.TickAsync();
            await scheduler.TickAsync();

            Assert.NotEmpty(_client.Calls);
        }

        [Fact]
        public async Task TheStreamsAndCursors_SurviveARestart()
        {
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();
            await Scheduler().TickAsync();

            var restarted = Scheduler();
            var stream = Assert.Single(restarted.StreamsOf(_gateway));

            Assert.Equal(("gateway", "main", "standard", "0:0"), (stream.Application, stream.Log, stream.Class, stream.Tenant));
            Assert.Equal(new DateTime(2026, 12, 5, 10, 4, 0, DateTimeKind.Utc), stream.LastLine);
        }


        [Fact]
        public async Task TheLinksOfTheBundledStore_OpenVmuiBehindTheReadGate()
        {
            var plain = Target();
            var bundled = new LogStoreTarget
            {
                ClassName = plain.ClassName,
                WriteUri = new Uri("https://hsm.example.com/logs/standard"),
                AccountId = 0,
                ProjectId = 0,
                StreamFields = plain.StreamFields,
                NameField = plain.NameField,
                ReadUri = plain.ReadUri,
                IsBundled = true,
            };
            var store = new LogStoreOptions { Mode = LogStoreMode.Bundled, Targets = [bundled] };
            _client.Answer = (query, _) => query.Contains("max(_time) last") ? Rows(StreamRow("gw", "gateway", "main", 7, "2026-12-05T10:04:00Z")) : Rows();

            var scheduler = new LogSensorScheduler(store, _client, new LogGateQueryAddresses(store),
                () => Inputs([Product(_gateway, "gw", "gateway")]), _values, _stateStore, null, () => _now);

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            var lines = _values.Posted(_gateway).Single(v => v.Value.Path == ".logs/gateway/main/Lines");
            Assert.Contains("https://hsm.example.com/logs/standard/select/vmui/#/?query=", lines.Value.Comment);
        }

        [Fact]
        public async Task AChurnOfProductsTypesAndDefinitions_KeepsTheStateBounded_AndTheRowRoundTrips()
        {
            var options = LogSensorOptions.Default with { StreamForgetAfter = TimeSpan.FromMinutes(30), CatchUpHorizon = TimeSpan.FromHours(1) };
            var round = 0;
            var churned = Guid.Empty;

            // Every query with lines: a stream per product, and 3 lines for every definition (count, so posted from then on).
            _client.Answer = (query, _) =>
            {
                if (query.Contains("max(_time) last"))
                    return Rows(StreamRow("gw", "gateway", "main", 1, "2026-12-05T10:04:00Z"), StreamRow($"p{round}", "app", "main", 1, "2026-12-05T10:04:00Z"));

                return query.Contains("level:error")
                    ? Rows(Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("v", "3")),
                           Row(("product", $"p{round}"), ("application", "app"), ("log", "main"), ("v", "3")))
                    : Rows();
            };

            // Each round: a new product of a new type with new definitions (the last round's are deleted), and the gateway's
            // type flips between two types that both have a definition "x".
            LogSensorInputs inputs = null;
            var scheduler = new LogSensorScheduler(Store(Target()), _client, null, () => inputs, _values, _stateStore, options, () => _now);
            var sizes = new List<(int Targets, int Jobs, int Diagnostics, int Cursors, int Streams, int ProductPostings, int StreamPostings)>();

            for (round = 0; round < 40; round++)
            {
                churned = Guid.NewGuid();
                var flip = round % 2 == 0 ? "a" : "b";

                inputs = Inputs([Product(_gateway, "gw", flip), Product(churned, $"p{round}", $"t{round}")],
                    ("a", [Definition("X", group: LogSensorGroup.Product, id: "x"), Definition("Y", id: "y")]),
                    ("b", [Definition("X", group: LogSensorGroup.Product, id: "x"), Definition("Y", id: "y")]),
                    ($"t{round}", [Definition("Errors", group: LogSensorGroup.Product, id: $"e{round}"), Definition("Warnings", id: $"w{round}")]));

                await scheduler.TickAsync();
                await scheduler.WhenPosted();

                sizes.Add(scheduler.Sizes());
                _now += TimeSpan.FromMinutes(5);
            }

            // The churned product posted its sensors: the rounds did create what is to be pruned.
            Assert.Contains(_values.Posted(churned), v => v.Value.Path.EndsWith("/Errors", StringComparison.Ordinal));
            Assert.Contains(_values.Posted(churned), v => v.Value.Path.EndsWith("/Warnings", StringComparison.Ordinal));

            // Steady once the time bounds (streams 30 min, cursors of gone jobs 1 h) are reached.
            Assert.Equal(sizes[20], sizes[39]);

            var last = sizes[39];
            Assert.Equal(1, last.Targets);
            Assert.Equal(2, last.Diagnostics);
            Assert.True(last.Jobs <= 2 + 4, $"jobs {last.Jobs}");
            Assert.True(last.ProductPostings <= 2, $"product postings {last.ProductPostings}");

            // The gateway keeps only the posting of its current type.
            var entity = _stateStore.Entity;
            Assert.Equal(["d/b/x"], entity.Products.Where(p => p.ProductId == _gateway).Select(p => p.Key));
            Assert.Equal(["d/b/y"], entity.Streams.Single(s => s.ProductId == _gateway).Posting);

            // The row round-trips.
            var json = System.Text.Json.JsonSerializer.Serialize(entity);
            Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(LogSensorState.FromEntity(_stateStore.Read()).ToEntity()));

            var restarted = new LogSensorScheduler(Store(Target()), _client, null, () => inputs, _values, _stateStore, options, () => _now);
            Assert.Single(restarted.StreamsOf(_gateway));
        }

        [Fact]
        public void AProductTypeWhoseSensorsCannotBeRead_KeepsItsPostings_AndAnotherTypesAreDropped()
        {
            var state = new LogSensorState();
            state.ProductPosting.Add((_gateway, LogSensorState.DefinitionKey("gateway", "x")));
            state.ProductPosting.Add((_gateway, LogSensorState.DefinitionKey("other", "x")));
            state.ProductPosting.Add((_gateway, LogSensorState.CredentialsKey));

            var products = new[] { Product(_gateway, "gw", "gateway") };
            var none = new Dictionary<string, LogTypeSensors>();

            Assert.Equal(1, state.Prune(products, none, ["gateway"]));
            Assert.Equal([LogSensorState.CredentialsKey, "d/gateway/x"], state.ProductPosting.Select(p => p.Key).Order(StringComparer.Ordinal));

            // Readable again, without the definition: it goes; a product whose logs are not in use loses them all.
            Assert.Equal(1, state.Prune(products, none, []));
            Assert.Equal(1, state.Prune([], none, []));
            Assert.Empty(state.ProductPosting);
        }

        [Fact]
        public async Task AStateRowOverItsLimit_ForgetsTheStreamsSeenLongestAgo_AndCountsThem()
        {
            var options = LogSensorOptions.Default with { MaxStateBytes = 2_000 };
            var names = Enumerable.Range(0, 30).Select(i => $"log{i:00}").ToList();

            _client.Answer = (query, _) => query.Contains("max(_time) last")
                ? Rows([.. names.Select(n => StreamRow("gw", "gateway", n, 1, "2026-12-05T10:04:00Z"))])
                : Rows();

            var scheduler = Scheduler(options: options);
            await scheduler.TickAsync();

            Assert.True(LogSensorState.Size(_stateStore.Entity) <= options.MaxStateBytes, $"{LogSensorState.Size(_stateStore.Entity)} bytes");
            Assert.InRange(_stateStore.Entity.Streams.Count, 1, names.Count - 1);

            var counters = scheduler.TakeCounters();
            Assert.Equal(names.Count - _stateStore.Entity.Streams.Count, counters.StreamsForgotten);
            Assert.Equal(0, scheduler.TakeCounters().StreamsForgotten);
        }


        [Fact]
        public async Task AStateRowOverItsLimit_WithCursorsOfGoneJobs_ForgetsThemOldestFirst_UntilItFits()
        {
            // 100 cursors of jobs that no longer exist, all within the catch-up horizon, so only the size limit can drop them.
            var gone = Enumerable.Range(0, 100).Select(i => (Job: $"gone/{i:000}", End: T0.AddMinutes(-100 + i))).ToList();
            _stateStore.Write(new LogSensorStateEntity
            {
                Cursors = [.. gone.Select(g => new LogSensorCursorEntity { Job = g.Job, EndTicks = g.End.Ticks })],
            });

            var options = LogSensorOptions.Default with { MaxStateBytes = 1_500 };
            _client.Answer = (_, _) => Rows();
            var scheduler = Scheduler(options: options);

            await scheduler.TickAsync();

            var entity = _stateStore.Entity;
            Assert.True(LogSensorState.Size(entity) <= options.MaxStateBytes, $"{LogSensorState.Size(entity)} bytes");

            // The live jobs keep theirs; of the gone ones, the newest are left.
            Assert.Contains(entity.Cursors, c => c.Job == StreamsJob);
            var left = entity.Cursors.Where(c => c.Job.StartsWith("gone/", StringComparison.Ordinal)).Select(c => c.Job).Order(StringComparer.Ordinal).ToList();
            Assert.InRange(left.Count, 1, gone.Count - 1);
            Assert.Equal(gone.Select(g => g.Job).TakeLast(left.Count), left);

            // Nothing a live sensor needs was lost, and the row fits.
            var counters = scheduler.TakeCounters();
            Assert.Equal((0L, 0L), (counters.StreamsForgotten, counters.StateOverLimit));
        }

        [Fact]
        public async Task AStateRowThatLiveCursorsAloneKeepOverItsLimit_IsWrittenWhole_AndReportedAtEverySave()
        {
            var options = LogSensorOptions.Default with { MaxStateBytes = 50 };
            _client.Answer = (_, _) => Rows();
            var scheduler = Scheduler(options: options);

            await scheduler.TickAsync();

            var entity = _stateStore.Entity;
            Assert.True(LogSensorState.Size(entity) > options.MaxStateBytes);
            Assert.Contains(entity.Cursors, c => c.Job == StreamsJob);
            Assert.Equal(1, scheduler.TakeCounters().StateOverLimit);

            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();

            Assert.Equal(T0.Date.AddHours(10).AddMinutes(10), scheduler.CursorOf(StreamsJob));
            Assert.Equal(1, scheduler.TakeCounters().StateOverLimit);
        }


        [Fact]
        public async Task JobsOf_AProduct_AreTheJobsThatReadItsNames_WithTheirCursorAndLastError()
        {
            var other = Guid.NewGuid();
            var inputs = Inputs([Product(_gateway, "gw", "gateway"), Product(other, "plain")], ("gateway", [Definition("Errors")]));
            var scheduler = Scheduler(inputs: inputs);

            Assert.All(scheduler.JobsOf(_gateway), j => Assert.Null(j.PostedUpTo));

            await scheduler.TickAsync();

            var jobs = scheduler.JobsOf(_gateway);
            Assert.Equal([LogSensorJobKind.Streams, LogSensorJobKind.Credentials, LogSensorJobKind.Definition], jobs.Select(j => j.Kind));
            Assert.All(jobs, j => Assert.Equal(["gw"], j.Names));
            Assert.Equal(("gateway", "errors"), (jobs[2].ProductType, jobs[2].DefinitionId));
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), jobs[0].PostedUpTo);
            Assert.All(jobs, j => Assert.Null(j.LastError));

            // A product of no type has no definition job.
            Assert.DoesNotContain(scheduler.JobsOf(other), j => j.Kind == LogSensorJobKind.Definition);
            Assert.Equal(["plain"], scheduler.JobsOf(other)[0].Names);

            _client.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "connection refused");
            _now += TimeSpan.FromMinutes(5);
            await scheduler.TickAsync();

            var failed = scheduler.JobsOf(_gateway)[0];
            Assert.Contains("connection refused", failed.LastError);
            Assert.Equal(_now.AddSeconds(30), failed.NextAttempt);
            Assert.Equal(T0.Date.AddHours(10).AddMinutes(5), failed.PostedUpTo);
        }


        private static LogStoreResult<LogStoreRows> Rows(params IReadOnlyDictionary<string, string>[] rows) =>
            LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, false));


        private sealed record Call(string Class, string Query, LogStoreScope Scope);


        private sealed class FakeStore : ILogStoreClient
        {
            private readonly ConcurrentDictionary<string, int> _perClass = new();
            private int _inFlight;

            public List<Call> Calls { get; } = [];

            public Func<string, LogStoreScope, LogStoreResult<LogStoreRows>> Answer { get; set; }

            public TimeSpan Delay { get; set; }

            public int MaxInFlight { get; private set; }

            public int MaxInFlightPerClass { get; private set; }


            public async Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                lock (Calls)
                {
                    Calls.Add(new Call(target.ClassName, query, scope));
                    MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
                    MaxInFlightPerClass = Math.Max(MaxInFlightPerClass, _perClass.AddOrUpdate(target.ClassName, 1, (_, n) => n + 1));
                }

                try
                {
                    if (Delay > TimeSpan.Zero)
                        await Task.Delay(Delay, token);

                    return Answer?.Invoke(query, scope) ?? Rows();
                }
                finally
                {
                    lock (Calls)
                    {
                        _inFlight--;
                        _perClass.AddOrUpdate(target.ClassName, 0, (_, n) => n - 1);
                    }
                }
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token) =>
                throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) =>
                throw new NotSupportedException();
        }


        private sealed class FakeValues : IServerSensorValues
        {
            private readonly ConcurrentQueue<(Guid Product, ServerSensorValue Value)> _posted = new();

            public Func<string, string> Refuse { get; set; }

            public IReadOnlyList<ServerSensorValue> Posted(Guid product) => [.. _posted.Where(p => p.Product == product).Select(p => p.Value)];

            public void Clear() => _posted.Clear();

            // While set, the products' queues do not answer: the windows stay in flight.
            public Task Gate { get; set; }

            public async Task<Dictionary<string, string>> AddServerValuesAsync(Guid productId, IReadOnlyList<ServerSensorValue> values, CancellationToken token = default)
            {
                if (Gate is { } gate)
                    await gate;

                var answer = new Dictionary<string, string>();

                foreach (var value in values)
                {
                    if (Refuse?.Invoke(value.Value.Path) is { } reason)
                        answer[value.Value.Path] = reason;
                    else
                        _posted.Enqueue((productId, value));
                }

                return answer;
            }
        }


        private sealed class MemoryState : ILogSensorStateStore
        {
            public LogSensorStateEntity Entity { get; private set; }

            // Through JSON, as the database keeps it.
            public LogSensorStateEntity Read() =>
                Entity is null ? null : System.Text.Json.JsonSerializer.Deserialize<LogSensorStateEntity>(System.Text.Json.JsonSerializer.Serialize(Entity));

            public void Write(LogSensorStateEntity entity) => Entity = entity;
        }
    }
}
