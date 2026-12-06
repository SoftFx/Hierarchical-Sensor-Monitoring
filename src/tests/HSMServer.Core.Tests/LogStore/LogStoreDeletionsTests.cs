using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    /// <summary>
    /// Deletion of stored lines by filter (#2043, step 8.7, D4): the server builds the filter (names AND application AND log
    /// AND window AND (extra)), an extra filter cannot widen it, a run needs the preview's token for exactly that deletion,
    /// that caller, within 10 minutes and once, and a stop reaches only a running task of the class's own tenants. Store
    /// failures are named by tenant and status, never by the store's message.
    /// </summary>
    public sealed class LogStoreDeletionsTests
    {
        private static readonly DateTime Now = new(2026, 12, 6, 10, 30, 15, 500, DateTimeKind.Utc);

        private const string StoresOwnWords = "cannot parse filter: password=hunter2 near 'a stored line'";

        private static readonly LogTenant Zero = new(0, 0);
        private static readonly LogTenant Seven = new(7, 0);

        private DateTime _now = Now;


        // === The filter the server builds ===

        [Fact]
        public void TheFilter_IsTheNamesAndTheApplicationAndTheLogAndTheWindowAndTheExtraInParentheses_PerClassAndTenant()
        {
            var plan = Deletions().Plan(Request(names: [(Zero, ["gateway", "gate\"way"]), (Seven, ["legacy"])], application: "app 1", log: "main",
                from: new DateTime(2026, 12, 1, 0, 0, 0, 900, DateTimeKind.Utc), to: new DateTime(2026, 12, 2, 0, 0, 0, 100, DateTimeKind.Utc),
                extra: " level:debug OR level:trace "));

            Assert.True(plan.Success);
            Assert.Equal([("short", Zero), ("short", Seven), ("long", Zero), ("long", Seven)], plan.Value.Tasks.Select(t => (t.ClassName, t.Tenant)));
            Assert.Equal("{product in (\"gate\\\"way\",\"gateway\")} AND application:=\"app 1\" AND log:=\"main\" " +
                         "AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z) AND (level:debug OR level:trace)", plan.Value.Tasks[0].Filter);
            Assert.Equal("{product in (\"legacy\")} AND application:=\"app 1\" AND log:=\"main\" " +
                         "AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z) AND (level:debug OR level:trace)", plan.Value.Tasks[1].Filter);
        }

        [Fact]
        public void WithoutAWindow_EverythingUpToNowGoes_AndAnEndAfterNowIsNow_RoundedDownToTheSecond()
        {
            var open = Deletions().Plan(Request(storageClass: "short"));

            Assert.Equal((DateTime.UnixEpoch, new DateTime(2026, 12, 6, 10, 30, 15, DateTimeKind.Utc)), (open.Value.From, open.Value.To));
            Assert.Equal("{product in (\"gateway\")} AND _time:[1970-01-01T00:00:00Z,2026-12-06T10:30:15Z)", open.Value.Tasks[0].Filter);

            var future = Deletions().Plan(Request(storageClass: "short", to: Now.AddDays(1)));
            Assert.Equal(open.Value.To, future.Value.To);

            Assert.Equal(["from"], Deletions().Plan(Request(from: Now.AddDays(-1), to: Now.AddDays(-2))).Errors.Keys);
        }

        [Fact]
        public void WithoutAProductOrAStoreName_NothingIsPlanned()
        {
            foreach (var names in new IReadOnlyDictionary<LogTenant, IReadOnlyList<string>>[]
                     {
                         new Dictionary<LogTenant, IReadOnlyList<string>>(),
                         new Dictionary<LogTenant, IReadOnlyList<string>> { [Zero] = [] },
                         null,
                     })
            {
                var plan = Deletions().Plan(new LogDeletionRequest { Names = names });

                Assert.Equal(LogDeletionOutcome.Invalid, plan.Outcome);
                Assert.Equal(["name"], plan.Errors.Keys);
            }

            Assert.Equal(["name"], Deletions().Plan(Request(names: [(Zero, [""])])).Errors.Keys);
        }

        [Theory]
        // A pipe anywhere, quoted or not: a deletion takes a filter only.
        [InlineData("level:error | delete")]
        [InlineData("_msg:\"a|b\"")]
        [InlineData("_msg:'a|b'")]
        [InlineData("_msg:`a|b`")]
        // A masked value is not what was stored.
        [InlineData("_msg:\"SECRET[password]\"")]
        [InlineData("secret[")]
        // Parentheses that would close the server's own and OR the whole tenant in, or never close.
        [InlineData("x) OR (*")]
        [InlineData("x) OR (_msg:*")]
        [InlineData("(level:error")]
        [InlineData("level:error)")]
        [InlineData("_msg:\"unclosed")]
        // The window is the server's; a comment would hide the closing parenthesis.
        [InlineData("_time:5m")]
        [InlineData("level:error # )")]
        public void AnExtraFilterThatCouldWidenTheDeletion_IsRefused(string extra)
        {
            var plan = Deletions().Plan(Request(extra: extra));

            Assert.Equal(LogDeletionOutcome.Invalid, plan.Outcome);
            Assert.Equal(["extra"], plan.Errors.Keys);
        }

        [Fact]
        public void AnExtraFilterOverFourKilobytes_IsRefused_AndOneOfFourKilobytesIsTaken()
        {
            Assert.Equal(["extra"], Deletions().Plan(Request(extra: "_msg:" + new string('a', 4096 - 4))).Errors.Keys);
            Assert.True(Deletions().Plan(Request(extra: "_msg:" + new string('a', 4096 - 5))).Success);
        }

        [Fact]
        public void AClassOfAnExistingStoreWithoutADeleteLogin_IsRefused_AndWithOneItIsPlanned()
        {
            var without = Deletions(Existing(withDeleteLogin: false));

            Assert.False(without.IsAvailable("short"));
            Assert.Equal(LogDeletionOutcome.Conflict, without.Plan(Request()).Outcome);

            var with = Deletions(Existing(withDeleteLogin: true));

            Assert.True(with.IsAvailable("short"));
            Assert.True(with.Plan(Request()).Success);
        }

        [Fact]
        public void WithTheStoreOff_NothingIsPlanned()
        {
            Assert.Equal(LogDeletionOutcome.Conflict, new LogStoreDeletions(LogStoreOptions.Off, new Reader(), new Deleter()).Plan(Request()).Outcome);
        }

        [Fact]
        public void AnUnknownClass_IsRefused()
        {
            Assert.Equal(["storageClass"], Deletions().Plan(Request(storageClass: "<script>")).Errors.Keys);
        }


        // === The preview ===

        [Fact]
        public async Task ThePreview_CountsEachTaskWithTheReadLogin_AndGivesItsGroupsAndAToken_DeletingNothing()
        {
            var reader = new Reader();
            var deleter = new Deleter();
            var deletions = Deletions(reader: reader, deleter: deleter);

            var preview = await deletions.PreviewAsync(Request(storageClass: "short"), "user:a", default);

            Assert.True(preview.Success);
            Assert.Equal(2, preview.Value.Counts.Count);
            Assert.Equal(2 * 42, preview.Value.Lines);
            Assert.NotNull(preview.Value.Token);
            Assert.Equal(Now.AddTicks(-Now.Ticks % TimeSpan.TicksPerSecond) + LogStoreDeletions.TokenLifetime, preview.Value.ExpiresAt);

            var count = reader.Calls.First();
            Assert.Equal(LogStoreDeletions.CountQuery(preview.Value.Counts[0].Task.Filter), count.Query);
            Assert.Equal((preview.Value.From, preview.Value.To), (count.Scope.Start.Value, count.Scope.End.Value));
            Assert.Contains(reader.Calls, c => c.Query == LogStoreDeletions.GroupsQuery("product", preview.Value.Counts[0].Task.Filter));
            Assert.Equal(("gateway", "app", "main", 40L), (preview.Value.Counts[0].Groups[0].Name, preview.Value.Counts[0].Groups[0].Application,
                preview.Value.Counts[0].Groups[0].Log, preview.Value.Counts[0].Groups[0].Lines));

            Assert.Empty(deleter.Started);
        }

        [Fact]
        public async Task AClassTheStoreDidNotCount_GetsNoToken_AndIsNamedByItsStatusOnly_NotEvenInTheLog()
        {
            var reader = new Reader { Answer = target => target.AccountId == 7 ? LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Refused, StoresOwnWords) : null };
            using var log = new HSMServer.Core.Tests.Infrastructure.WarnCapture(_ => true, NLog.LogLevel.Trace, "*");

            var preview = await Deletions(reader: reader).PreviewAsync(Request(storageClass: "short"), "user:a", default);

            Assert.Null(preview.Value.Token);
            Assert.Equal([LogStoreCallStatus.Ok, LogStoreCallStatus.Refused], preview.Value.Counts.Select(c => c.Status));
            Assert.Contains(log.Lines, line => line.Contains("could not be counted (Refused)"));

            foreach (var text in log.Lines.Append(preview.Value.ToString()))
            {
                Assert.DoesNotContain("hunter2", text);
                Assert.DoesNotContain("a stored line", text);
            }
        }

        [Fact]
        public async Task NothingToDelete_GetsNoToken()
        {
            var reader = new Reader { Answer = _ => LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false)) };

            var preview = await Deletions(reader: reader).PreviewAsync(Request(), "user:a", default);

            Assert.Equal(0, preview.Value.Lines);
            Assert.Null(preview.Value.Token);
        }


        // === The token ===

        [Fact]
        public async Task ThePreviewsToken_RunsExactlyThatDeletion_OnceAndOnlyOnce()
        {
            var deleter = new Deleter();
            var deletions = Deletions(deleter: deleter);
            var request = Request(storageClass: "short", extra: "level:debug");
            var preview = await deletions.PreviewAsync(request, "user:a", default);
            var confirmed = request with { From = preview.Value.From, To = preview.Value.To };

            _now = Now.AddMinutes(9);
            var run = await deletions.RunAsync(confirmed, "user:a", preview.Value.Token, "admin", default);

            Assert.True(run.Success);
            Assert.Equal(preview.Value.Counts.Select(c => (c.Task.Target, c.Task.Filter)), deleter.Started.Select(s => (s.Target, s.Filter)));
            Assert.Equal([42L, 42L], run.Value.Tasks.Select(t => t.Lines));
            Assert.All(run.Value.Tasks, t => Assert.NotNull(t.TaskId));
            Assert.Equal(2, deletions.Recent.Count);
            Assert.All(deletions.Recent, r => Assert.Equal("admin", r.By));

            // Reused: refused, nothing more started.
            var again = await deletions.RunAsync(confirmed, "user:a", preview.Value.Token, "admin", default);

            Assert.Equal(LogDeletionOutcome.Invalid, again.Outcome);
            Assert.Contains("already used", again.Errors["confirmationToken"][0]);
            Assert.Equal(2, deleter.Started.Count);
        }

        public static TheoryData<string, Func<LogDeletionRequest, LogDeletionRequest>> Changes => new()
        {
            { "another extra", r => r with { Extra = "level:info" } },
            { "no extra", r => r with { Extra = null } },
            { "another application", r => r with { Application = "other" } },
            { "another log", r => r with { Log = "audit" } },
            { "another name", r => r with { Names = new Dictionary<LogTenant, IReadOnlyList<string>> { [Zero] = ["gateway", "other"], [Seven] = ["gateway"] } } },
            { "a tenant more", r => r with { Names = new Dictionary<LogTenant, IReadOnlyList<string>> { [Zero] = ["gateway"], [Seven] = ["gateway"], [new LogTenant(3, 0)] = ["gateway"] } } },
            { "another class", r => r with { StorageClass = "long" } },
            { "every class", r => r with { StorageClass = null } },
            { "an earlier start", r => r with { From = r.From.Value.AddSeconds(-1) } },
            { "a later end", r => r with { To = r.To.Value.AddSeconds(1) } },
            { "the window left out", r => r with { From = null, To = null } },
        };

        [Theory]
        [MemberData(nameof(Changes))]
        public async Task ATokenOfAnotherDeletion_IsRefused_AndNothingStarts(string change, Func<LogDeletionRequest, LogDeletionRequest> changed)
        {
            var deleter = new Deleter();
            var deletions = Deletions(Bundled(extraTenant: true), deleter: deleter);
            var request = Request(storageClass: "short", application: "app", log: "main", extra: "level:debug", from: Now.AddDays(-2), to: Now.AddDays(-1));
            var preview = await deletions.PreviewAsync(request, "user:a", default);

            _now = Now.AddSeconds(5);
            var run = await deletions.RunAsync(changed(request with { From = preview.Value.From, To = preview.Value.To }), "user:a", preview.Value.Token, "admin", default);

            Assert.True(run.Outcome == LogDeletionOutcome.Invalid, change);
            Assert.Equal(["confirmationToken"], run.Errors.Keys);
            Assert.Empty(deleter.Started);

            // The same deletion with the same token still runs: a refused attempt does not spend it.
            Assert.True((await deletions.RunAsync(request with { From = preview.Value.From, To = preview.Value.To }, "user:a", preview.Value.Token, "admin", default)).Success);
        }

        [Fact]
        public async Task ATokenOfAnotherUser_IsRefused()
        {
            var deleter = new Deleter();
            var deletions = Deletions(deleter: deleter);
            var request = Request(to: Now.AddHours(-1));
            var preview = await deletions.PreviewAsync(request, "user:a", default);

            var run = await deletions.RunAsync(request with { From = preview.Value.From, To = preview.Value.To }, "user:b", preview.Value.Token, "b", default);

            Assert.Equal(["confirmationToken"], run.Errors.Keys);
            Assert.Empty(deleter.Started);
        }

        [Fact]
        public async Task AnExpiredToken_IsRefused()
        {
            var deleter = new Deleter();
            var deletions = Deletions(deleter: deleter);
            var request = Request(to: Now.AddHours(-1));
            var preview = await deletions.PreviewAsync(request, "user:a", default);

            _now = preview.Value.ExpiresAt.Value;
            var run = await deletions.RunAsync(request with { From = preview.Value.From, To = preview.Value.To }, "user:a", preview.Value.Token, "admin", default);

            Assert.Contains("expired", run.Errors["confirmationToken"][0]);
            Assert.Empty(deleter.Started);
        }

        [Fact]
        public async Task ATokenOfAnotherProcess_OrTamperedWith_OrMissing_IsRefused()
        {
            var request = Request(to: Now.AddHours(-1));
            var deleter = new Deleter();
            var deletions = Deletions(deleter: deleter);
            var preview = await deletions.PreviewAsync(request, "user:a", default);
            var confirmed = request with { From = preview.Value.From, To = preview.Value.To };
            var parts = preview.Value.Token.Split('.');

            // Another key: a server restarted since the preview.
            var other = await Deletions(key: new byte[32]).PreviewAsync(request, "user:a", default);

            foreach (var token in new[]
                     {
                         other.Value.Token,
                         // More time, other counts, another version, a forged MAC, garbage.
                         $"{parts[0]}.{long.Parse(parts[1]) + 600}.{parts[2]}.{parts[3]}",
                         $"{parts[0]}.{parts[1]}.1_1.{parts[3]}",
                         $"v2.{parts[1]}.{parts[2]}.{parts[3]}",
                         $"{parts[0]}.{parts[1]}.{parts[2]}.{new string('A', parts[3].Length)}",
                         "not a token",
                         "",
                         null,
                     })
            {
                var run = await deletions.RunAsync(confirmed, "user:a", token, "admin", default);

                Assert.Equal(["confirmationToken"], run.Errors.Keys);
            }

            Assert.Empty(deleter.Started);
        }

        [Fact]
        public async Task ATaskTheStoreRefused_IsAnsweredByItsStatus_AndTheOthersRun()
        {
            var deleter = new Deleter { StartAnswer = target => target.AccountId == 7 ? LogStoreResult<string>.Fail(LogStoreCallStatus.Refused, StoresOwnWords) : null };
            var deletions = Deletions(deleter: deleter);
            var request = Request(storageClass: "short", to: Now.AddHours(-1));
            var preview = await deletions.PreviewAsync(request, "user:a", default);
            using var log = new HSMServer.Core.Tests.Infrastructure.WarnCapture(_ => true, NLog.LogLevel.Trace, "*");

            var run = await deletions.RunAsync(request with { From = preview.Value.From, To = preview.Value.To }, "user:a", preview.Value.Token, "admin", default);

            Assert.Equal([(true, LogStoreCallStatus.Ok), (false, LogStoreCallStatus.Refused)], run.Value.Tasks.Select(t => (t.Started, t.Status)));
            Assert.Single(deletions.Recent);
            Assert.Contains(log.Lines, line => line.Contains("could not be started (Refused)"));
            Assert.All(log.Lines, line => Assert.DoesNotContain("hunter2", line));
        }


        // === Running tasks ===

        [Fact]
        public async Task TheList_HasTheClassesOwnTenantsTasksOnly_OncePerInstance()
        {
            var deleter = new Deleter
            {
                Tasks =
                [
                    Running("1", Zero),
                    Running("2", Seven),
                    Running("3", new LogTenant(9, 9)),
                    Running("4", Zero, new LogTenant(9, 9)),
                    Running("5"),
                ],
            };

            var classes = await Deletions(deleter: deleter).ListAsync(default);

            Assert.Equal(["short", "long"], classes.Select(c => c.ClassName));
            Assert.All(classes, c => Assert.Equal(["1", "2"], c.Tasks.Select(t => t.TaskId)));
            // One listing per instance: the tenants of a bundled class share it.
            Assert.Equal(2, deleter.Listed.Count);
        }

        [Fact]
        public async Task AClassWithoutADeleteLogin_IsListedAsNotAvailable_WithoutAskingTheStore()
        {
            var deleter = new Deleter { Tasks = [Running("1", Zero)] };

            var classes = await Deletions(Existing(withDeleteLogin: false), deleter: deleter).ListAsync(default);

            Assert.All(classes, c => Assert.False(c.DeletionAvailable));
            Assert.All(classes, c => Assert.Empty(c.Tasks));
            Assert.Empty(deleter.Listed);
        }

        [Theory]
        [InlineData("2", "short")]
        [InlineData("3", "short")]
        [InlineData("9", "short")]
        [InlineData("1", "medium")]
        [InlineData("1; drop", "short")]
        [InlineData("", "short")]
        [InlineData(null, "short")]
        public async Task AStopOfAnIdThatIsNotARunningTaskOfTheClassesTenants_IsNotFound_AndTheStoreIsNotAskedToStop(string id, string className)
        {
            // 2 runs in the long instance only, 3 in a tenant of no class.
            var deleter = new Deleter { TasksOf = target => target.ClassName == "short" ? [Running("1", Zero), Running("3", new LogTenant(9, 9))] : [Running("2", Seven)] };

            var stopped = await Deletions(deleter: deleter).StopAsync(className, id, default);

            Assert.Equal(LogDeletionOutcome.NotFound, stopped.Outcome);
            Assert.Empty(deleter.Stopped);
        }

        [Fact]
        public async Task AStopOfARunningTaskOfTheClass_StopsItWithTheTargetOfItsTenant()
        {
            var deleter = new Deleter { Tasks = [Running("1", Zero), Running("2", Seven)] };

            var stopped = await Deletions(Existing(withDeleteLogin: true), deleter: deleter).StopAsync("short", "2", default);

            Assert.True(stopped.Success);
            var (target, id) = Assert.Single(deleter.Stopped);
            Assert.Equal(("2", "short", 7u, "deleter-7"), (id, target.ClassName, target.AccountId, target.Delete.User));
        }

        [Fact]
        public async Task AStopWhileTheStoreCannotList_IsAConflict_NotANotFound()
        {
            var deleter = new Deleter { ListAnswer = _ => LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>.Fail(LogStoreCallStatus.Unreachable, StoresOwnWords) };

            var stopped = await Deletions(deleter: deleter).StopAsync("short", "1", default);

            Assert.Equal(LogDeletionOutcome.Conflict, stopped.Outcome);
            Assert.DoesNotContain("hunter2", stopped.Message);
            Assert.Empty(deleter.Stopped);
        }


        // === The world ===

        private LogStoreDeletions Deletions(LogStoreOptions options = null, Reader reader = null, Deleter deleter = null, byte[] key = null) =>
            new(options ?? Bundled(), reader ?? new Reader(), deleter ?? new Deleter(), () => _now, key);

        private static LogDeletionRequest Request((LogTenant Tenant, string[] Names)[] names = null, string storageClass = null, string application = null,
            string log = null, DateTime? from = null, DateTime? to = null, string extra = null) => new()
        {
            Names = (names ?? [(Zero, ["gateway"]), (Seven, ["gateway"])]).ToDictionary(n => n.Tenant, n => (IReadOnlyList<string>)n.Names),
            StorageClass = storageClass,
            Application = application,
            Log = log,
            From = from,
            To = to,
            Extra = extra,
        };

        internal static LogStoreOptions Bundled(bool extraTenant = false)
        {
            LogStoreTarget At(string name, uint account) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                AccountId = account,
                ProjectId = 0,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };

            var tenants = extraTenant ? new uint[] { 0, 7, 3 } : [0, 7];

            return new()
            {
                Mode = LogStoreMode.Bundled,
                Targets = [.. new[] { "short", "long" }.SelectMany(name => tenants.Select(account => At(name, account)))],
            };
        }

        internal static LogStoreOptions Existing(bool withDeleteLogin)
        {
            LogStoreTarget At(string name, uint account) => new()
            {
                ClassName = name,
                WriteUri = new Uri("https://logs.example.com"),
                AccountId = account,
                ProjectId = 0,
                StreamFields = ["product", "host", "application", "log"],
                NameField = "product",
                ReadUri = new Uri("https://logs.example.com"),
                Read = new LogStoreLogin("reader", "read"),
                Delete = withDeleteLogin ? new LogStoreLogin($"deleter-{account}", $"delete-{account}") : null,
                IsBundled = false,
            };

            return new() { Mode = LogStoreMode.Existing, Targets = [At("short", 0), At("short", 7), At("long", 0), At("long", 7)] };
        }

        private static LogStoreDeleteTask Running(string id, params LogTenant[] tenants) => new(id, tenants, "{product=~\"gateway\"} old", Now);


        internal sealed record Call(LogStoreTarget Target, string Query, LogStoreScope Scope);


        // The read login's queries: 42 lines per task, in two groups, unless Answer says otherwise (null: the default).
        internal sealed class Reader : ILogStoreClient
        {
            private readonly ConcurrentQueue<Call> _calls = new();

            public Func<LogStoreTarget, LogStoreResult<LogStoreRows>> Answer { get; init; } = _ => null;

            public List<Call> Calls => [.. _calls];

            public Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                _calls.Enqueue(new Call(target, query, scope));

                var rows = query.Contains("stats by (")
                    ? new List<IReadOnlyDictionary<string, string>>
                    {
                        new Dictionary<string, string> { ["product"] = "gateway", ["application"] = "app", ["log"] = "main", ["lines"] = "40" },
                        new Dictionary<string, string> { ["product"] = "gateway", ["application"] = "app", ["log"] = "audit", ["lines"] = "2" },
                    }
                    : [new Dictionary<string, string> { ["lines"] = "42" }];

                return System.Threading.Tasks.Task.FromResult(Answer(target) ?? LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, false)));
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token) =>
                throw new NotSupportedException();
        }


        // The store's /delete endpoints: every start gets the next id; the list is Tasks (or TasksOf the target).
        internal sealed class Deleter : ILogStoreDeleteClient
        {
            private int _next = 100;

            public List<(LogStoreTarget Target, string Filter)> Started { get; } = [];

            public List<LogStoreTarget> Listed { get; } = [];

            public List<(LogStoreTarget Target, string TaskId)> Stopped { get; } = [];

            public IReadOnlyList<LogStoreDeleteTask> Tasks { get; init; } = [];

            public Func<LogStoreTarget, IReadOnlyList<LogStoreDeleteTask>> TasksOf { get; init; }

            public Func<LogStoreTarget, LogStoreResult<string>> StartAnswer { get; init; } = _ => null;

            public Func<LogStoreTarget, LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>> ListAnswer { get; init; } = _ => null;

            public Task<LogStoreResult<string>> StartDeleteAsync(LogStoreTarget target, string filter, CancellationToken token)
            {
                lock (Started)
                {
                    var refused = StartAnswer(target);

                    if (refused is not null)
                        return System.Threading.Tasks.Task.FromResult(refused);

                    Started.Add((target, filter));
                    return System.Threading.Tasks.Task.FromResult(LogStoreResult<string>.Ok((_next++).ToString()));
                }
            }

            public Task<LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>> GetDeleteTasksAsync(LogStoreTarget target, CancellationToken token)
            {
                lock (Listed)
                    Listed.Add(target);

                return System.Threading.Tasks.Task.FromResult(ListAnswer(target) ?? LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>.Ok(TasksOf?.Invoke(target) ?? Tasks));
            }

            public Task<LogStoreResult<bool>> StopDeleteAsync(LogStoreTarget target, string taskId, CancellationToken token)
            {
                lock (Stopped)
                    Stopped.Add((target, taskId));

                return System.Threading.Tasks.Task.FromResult(LogStoreResult<bool>.Ok(true));
            }
        }
    }
}
