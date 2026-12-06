using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.Tests.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    /// <summary>
    /// The Store tab's reads of the store (#2043, step 8.6): the queries are the server's own per class and tenant, an answer
    /// is kept for 10 minutes, one query of a class runs at a time and callers share it, a read has its own deadline, the
    /// rows are bounded, and a failure is answered by its status, never by the store's message.
    /// </summary>
    public sealed class LogStoreUsageTests
    {
        private static readonly DateTime Now = new(2026, 12, 6, 10, 30, 0, DateTimeKind.Utc);

        private DateTime _now = Now;


        // === The queries ===

        [Fact]
        public async Task TheVolumes_AreOneServerBuiltQueryPerTenantOfTheClass_OverTheWindow_WithTheClassesNameField()
        {
            var client = new FakeClient((target, _) => Rows(
                Row(target.NameField, $"gateway-{target.AccountId}", "app", "main", lines: 3, bytes: 300),
                Row(target.NameField, "<img src=x onerror=alert(1)>", "app", "audit", lines: 9, bytes: 9000)));
            var usage = Usage(client);

            var volumes = await usage.GetVolumesAsync("short", LogVolumeWindow.Hour, default);

            Assert.Equal(LogUsageStatus.Ok, volumes.Status);
            Assert.Equal([("short", 0u), ("short", 7u)], client.Calls.Select(c => (c.Target.ClassName, c.Target.AccountId)));

            var (_, query, scope, maxRows, timeout) = client.Calls.First();
            Assert.Equal("_time:[2026-12-06T09:30:00Z,2026-12-06T10:30:00Z) | stats by (\"product\", application, log) count() lines, sum_len(_msg) bytes " +
                         "| sort by (bytes desc) | limit 1001", query);
            Assert.Equal(((DateTime?)Now.AddHours(-1), (DateTime?)Now, (string)null, (string)null), (scope.Start, scope.End, scope.ExtraFilters, scope.ExtraStreamFilters));
            Assert.Equal((LogStoreUsage.MaxVolumeRows, LogStoreUsage.QueryTimeout), (maxRows, timeout));

            // Largest first, over both tenants; a name is data, kept as it came.
            Assert.Equal([9000L, 9000L, 300L, 300L], volumes.Volumes.Select(v => v.Bytes));
            Assert.Contains(volumes.Volumes, v => v.Name == "<img src=x onerror=alert(1)>" && v.Tenant == new LogTenant(7, 0) && v.Lines == 9);
            Assert.Contains(volumes.Volumes, v => v.Name == "gateway-7" && v.Application == "app" && v.Log == "main");
        }

        [Fact]
        public void TheWindow_IsOneOfThree_AndAnythingElseIsRefused()
        {
            Assert.True(LogStoreUsage.TryParseWindow("1h", out var hour));
            Assert.True(LogStoreUsage.TryParseWindow("24h", out var day));
            Assert.True(LogStoreUsage.TryParseWindow("7d", out var week));
            Assert.Equal((LogVolumeWindow.Hour, LogVolumeWindow.Day, LogVolumeWindow.Week), (hour, day, week));

            foreach (var text in new[] { "2h", "24H", "1h | delete", "", null })
                Assert.False(LogStoreUsage.TryParseWindow(text, out _), text);
        }

        [Fact]
        public async Task TheLinesPerDay_AreCountedOverTheRetention_AddedUpOverTenants_WithTheOldestDayKept()
        {
            var client = new FakeClient((target, _) => target.AccountId == 0
                ? Rows(Day("2026-10-08", 0), Day("2026-10-09", 5), Day("2026-12-06", 7))
                : Rows(Day("2026-12-06", 3)));
            var usage = Usage(client);

            var hits = await usage.GetHitsAsync("short", default);

            Assert.Equal(LogUsageStatus.Ok, hits.Status);
            Assert.Equal(new DateTime(2026, 10, 9, 0, 0, 0, DateTimeKind.Utc), hits.OldestDay);
            Assert.Equal([("2026-10-08", 0L), ("2026-10-09", 5L), ("2026-12-06", 10L)], hits.Days.Select(d => (d.Day.ToString("yyyy-MM-dd"), d.Lines)));

            // Retention 60 days, from the start of a day: 61 days back, a row per day at most.
            var (_, query, scope, maxRows, _) = client.Calls.First();
            Assert.Equal("_time:[2026-10-06T00:00:00Z,2026-12-06T10:30:00Z) | stats by (_time:1d) count() lines | sort by (_time)", query);
            Assert.Equal(((DateTime?)new DateTime(2026, 10, 6, 0, 0, 0, DateTimeKind.Utc), (DateTime?)Now), (scope.Start, scope.End));
            Assert.Equal(LogStoreUsage.MaxHitsDays + 2, maxRows);
        }

        [Fact]
        public async Task TheLinesPerDay_OfAClassWithoutAKnownRetention_GoBackAtMost400Days()
        {
            var options = HostConfigurationComposerTests.Store();
            var unknown = new LogStoreOptions
            {
                Mode = LogStoreMode.Existing,
                Targets = [.. options.Targets.Where(t => t.ClassName == "long").Select(t => Copy(t, retention: null))],
            };
            var client = new FakeClient((_, _) => Rows());

            await new LogStoreUsage(unknown, client, () => _now).GetHitsAsync("long", default);

            Assert.All(client.Calls, c => Assert.Equal((DateTime?)Now.Date.AddDays(-LogStoreUsage.MaxHitsDays), c.Scope.Start));
        }


        // === Kept for 10 minutes; one query of a class at a time ===

        [Fact]
        public async Task AnAnswer_IsKeptForTenMinutes_PerClassAndWindow_ThenReadAgain()
        {
            var client = new FakeClient((target, _) => Rows(Row(target.NameField, "a", "app", "main", 1, 1)));
            var usage = Usage(client);

            await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);
            Assert.Equal(2, client.Calls.Count);

            _now = Now.AddMinutes(9);
            await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);
            Assert.Equal(2, client.Calls.Count);

            // Another window and another class are read on their own.
            await usage.GetVolumesAsync("short", LogVolumeWindow.Week, default);
            await usage.GetVolumesAsync("long", LogVolumeWindow.Day, default);
            Assert.Equal(6, client.Calls.Count);

            _now = Now.AddMinutes(10);
            var again = await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);
            Assert.Equal(8, client.Calls.Count);
            Assert.Equal(Now.AddMinutes(10), again.ComputedAt);
        }

        [Fact]
        public async Task AFailedAnswer_IsNotKept()
        {
            var fail = true;
            var client = new FakeClient((_, _) => fail ? Fail(LogStoreCallStatus.Busy, "busy") : Rows());
            var usage = Usage(client);

            Assert.Equal(LogUsageStatus.Unavailable, (await usage.GetHitsAsync("short", default)).Status);

            fail = false;
            Assert.Equal(LogUsageStatus.Ok, (await usage.GetHitsAsync("short", default)).Status);
            Assert.Equal(4, client.Calls.Count);
        }

        [Fact]
        public async Task CallersAskingForTheSameRead_ShareOneQueryPerTenant()
        {
            var client = new FakeClient((target, _) => Rows(Row(target.NameField, "a", "app", "main", 1, 1))) { Held = true };
            var usage = Usage(client);

            var callers = Enumerable.Range(0, 20).Select(_ => usage.GetVolumesAsync("short", LogVolumeWindow.Day, default)).ToList();

            await client.WaitForCallsAsync(1);
            await Task.Delay(100);
            Assert.Single(client.Calls);

            client.Release();
            var answers = await Task.WhenAll(callers);

            Assert.Equal(2, client.Calls.Count);
            Assert.All(answers, a => Assert.Same(answers[0], a));
        }

        [Fact]
        public async Task OneQueryOfAClass_RunsAtATime_WhileAnotherClassIsNotHeldUp()
        {
            var client = new FakeClient((target, _) => Rows()) { Held = true };
            var usage = Usage(client);

            var volumes = usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);
            var hits = usage.GetHitsAsync("short", default);
            var otherWindow = usage.GetVolumesAsync("short", LogVolumeWindow.Hour, default);
            var otherClass = usage.GetVolumesAsync("long", LogVolumeWindow.Day, default);

            await client.WaitForCallsAsync(2);
            await Task.Delay(100);

            // The first read of short and the read of long: the other two reads of short wait for short's gate.
            Assert.Equal(["long", "short"], client.Calls.Select(c => c.Target.ClassName).Order());
            Assert.Equal(1, client.MaxInFlight("short"));

            client.Release();
            await Task.WhenAll(volumes, hits, otherWindow, otherClass);

            Assert.Equal(1, client.MaxInFlight("short"));
            Assert.Equal(1, client.MaxInFlight("long"));
            Assert.Equal(8, client.Calls.Count);
        }

        [Fact]
        public async Task ACallerThatGivesUp_DoesNotCancelTheReadOthersShare()
        {
            var client = new FakeClient((target, _) => Rows(Row(target.NameField, "a", "app", "main", 1, 1))) { Held = true };
            var usage = Usage(client);
            using var gaveUp = new CancellationTokenSource();

            var first = usage.GetVolumesAsync("short", LogVolumeWindow.Day, gaveUp.Token);
            var second = usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);

            await client.WaitForCallsAsync(1);
            gaveUp.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            client.Release();
            Assert.Equal(LogUsageStatus.Ok, (await second).Status);
            Assert.All(client.Calls, c => Assert.False(c.Token.IsCancellationRequested));
        }


        // === The deadline, the bounds, the store's message ===

        [Fact]
        public async Task AReadPastItsDeadline_IsATimeout_AndItsClassIsFreeAgain()
        {
            var client = new FakeClient((target, _) => Rows()) { Held = true };
            var usage = new LogStoreUsage(HostConfigurationComposerTests.Store(), client, () => _now, deadline: TimeSpan.FromMilliseconds(200));

            var started = System.Diagnostics.Stopwatch.StartNew();
            var volumes = await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(LogUsageStatus.Timeout, volumes.Status);
            Assert.Empty(volumes.Volumes);
            Assert.Equal(["not read within 0.2 s"], volumes.Failures);
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), started.Elapsed.ToString());
            Assert.True(Assert.Single(client.Calls).Token.IsCancellationRequested);

            // The gate was released: the next read of the class runs.
            client.Held = false;
            Assert.Equal(LogUsageStatus.Ok, (await usage.GetHitsAsync("short", default)).Status);
        }

        [Fact]
        public async Task TheRowsOfATenant_AreBounded_AndMoreMarksTheAnswerTruncated()
        {
            var client = new FakeClient((_, _) => LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(
                [.. Enumerable.Range(0, LogStoreUsage.MaxVolumeRows).Select(i => Row("product", $"n{i}", "a", "l", 1, i))], Truncated: true)));
            var usage = Usage(client);

            var volumes = await usage.GetVolumesAsync("long", LogVolumeWindow.Week, default);

            Assert.True(volumes.Truncated);
            Assert.Equal(2 * LogStoreUsage.MaxVolumeRows, volumes.Volumes.Count);
            Assert.All(client.Calls, c => Assert.Equal(LogStoreUsage.MaxVolumeRows, c.MaxRows));
            Assert.All(client.Calls, c => Assert.EndsWith($"| limit {LogStoreUsage.MaxVolumeRows + 1}", c.Query));
        }

        [Fact]
        public async Task ATenantTheStoreRefuses_IsNamedByItsStatusOnly_NeverByTheStoresMessage_NotEvenInTheLog()
        {
            const string message = "cannot parse query: password=hunter2 in line 'secret-line-text'";
            var client = new FakeClient((target, _) => target.AccountId == 7 ? Fail(LogStoreCallStatus.Refused, message) : Rows(Row("product", "a", "x", "y", 1, 2)));
            var usage = Usage(client);
            using var log = new HSMServer.Core.Tests.Infrastructure.WarnCapture(_ => true, NLog.LogLevel.Trace, "*");

            var volumes = await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default);
            var hits = await usage.GetHitsAsync("long", default);

            Assert.Equal(LogUsageStatus.Partial, volumes.Status);
            Assert.Equal(["7:0: Refused"], volumes.Failures);
            Assert.Equal(["7:0: Refused"], hits.Failures);

            // Not in the server log either: the store's message can quote what it read.
            Assert.Contains(log.Lines, line => line.Contains("could not be read (Refused)"));
            foreach (var text in volumes.Failures.Concat(hits.Failures).Append(volumes.ToString()).Append(hits.ToString()).Concat(log.Lines))
            {
                Assert.DoesNotContain("hunter2", text);
                Assert.DoesNotContain("secret-line-text", text);
            }
        }

        [Fact]
        public async Task WithTheStoreOff_NothingIsAsked()
        {
            var client = new FakeClient((_, _) => Rows());
            var usage = new LogStoreUsage(LogStoreOptions.Off, client, () => _now);

            Assert.Equal(LogUsageStatus.Off, (await usage.GetVolumesAsync("short", LogVolumeWindow.Day, default)).Status);
            Assert.Equal(LogUsageStatus.Off, (await usage.GetHitsAsync("short", default)).Status);

            // A class the settings do not have is not asked for either.
            Assert.Equal(LogUsageStatus.Off, (await Usage(client).GetVolumesAsync("<script>", LogVolumeWindow.Day, default)).Status);
            Assert.Empty(client.Calls);
        }


        // === The world ===

        private LogStoreUsage Usage(ILogStoreClient client) => new(HostConfigurationComposerTests.Store(), client, () => _now);

        private static LogStoreResult<LogStoreRows> Rows(params IReadOnlyDictionary<string, string>[] rows) =>
            LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, false));

        private static LogStoreResult<LogStoreRows> Fail(LogStoreCallStatus status, string message) => LogStoreResult<LogStoreRows>.Fail(status, message);

        private static IReadOnlyDictionary<string, string> Row(string nameField, string name, string application, string log, long lines, long bytes) =>
            new Dictionary<string, string>
            {
                [nameField] = name,
                ["application"] = application,
                ["log"] = log,
                ["lines"] = lines.ToString(),
                ["bytes"] = bytes.ToString(),
            };

        private static IReadOnlyDictionary<string, string> Day(string day, long lines) =>
            new Dictionary<string, string> { ["_time"] = $"{day}T00:00:00Z", ["lines"] = lines.ToString() };

        private static LogStoreTarget Copy(LogStoreTarget t, TimeSpan? retention) => new()
        {
            ClassName = t.ClassName,
            WriteUri = t.WriteUri,
            Write = t.Write,
            AccountId = t.AccountId,
            ProjectId = t.ProjectId,
            StreamFields = t.StreamFields,
            NameField = t.NameField,
            ReadUri = t.ReadUri,
            IsBundled = t.IsBundled,
            Retention = retention,
        };


        internal sealed record Call(LogStoreTarget Target, string Query, LogStoreScope Scope, int MaxRows, TimeSpan Timeout)
        {
            public CancellationToken Token { get; init; }
        }


        // A store whose query endpoint answers with answer; while Held, every query waits for Release (or its token).
        internal sealed class FakeClient(Func<LogStoreTarget, string, LogStoreResult<LogStoreRows>> answer) : ILogStoreClient
        {
            private readonly ConcurrentQueue<Call> _calls = new();
            private readonly ConcurrentDictionary<string, int> _inFlight = new();
            private readonly ConcurrentDictionary<string, int> _maxInFlight = new();
            private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool Held { get; set; }

            public List<Call> Calls => [.. _calls];

            public int MaxInFlight(string className) => _maxInFlight.GetValueOrDefault(className);

            public void Release() => _released.TrySetResult();

            public async Task WaitForCallsAsync(int count)
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();

                while (_calls.Count < count)
                {
                    if (waited.Elapsed > TimeSpan.FromSeconds(10))
                        throw new TimeoutException($"{_calls.Count} of {count} calls");

                    await Task.Delay(10);
                }
            }

            public async Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                _calls.Enqueue(new Call(target, query, scope, maxRows, timeout) { Token = token });

                var now = _inFlight.AddOrUpdate(target.ClassName, 1, (_, n) => n + 1);
                _maxInFlight.AddOrUpdate(target.ClassName, now, (_, n) => Math.Max(n, now));

                try
                {
                    if (Held)
                        await _released.Task.WaitAsync(token);

                    await Task.Yield();
                    return answer(target, query);
                }
                finally
                {
                    _inFlight.AddOrUpdate(target.ClassName, 0, (_, n) => n - 1);
                }
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token) =>
                throw new NotSupportedException();
        }
    }
}
