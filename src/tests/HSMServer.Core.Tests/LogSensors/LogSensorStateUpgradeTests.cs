using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HSMDatabase.AccessManager;
using HSMDatabase.DatabaseWorkCore;
using HSMDatabase.LevelDB;
using HSMDatabase.Settings;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using Xunit;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>
    /// The credentials check and the log-based sensors of a product type left the server (#2034); their cursors and what they
    /// posted are still in the state row of a server that had them. Over a real database: the counts go on from their own
    /// cursor, every line is counted once, and what is left of the other sensors does nothing and goes away.
    /// </summary>
    public sealed class LogSensorStateUpgradeTests : IDisposable
    {
        // Written by the server that had the features, at 10:07:30: the streams posted up to 10:05, the credentials check and
        // a sensor of a ten-minute period up to 10:00, the two other sensors up to 10:05.
        private const string StoredState =
            """{"Cursors":[{"Job":"credentials|standard|0:0","EndTicks":639320616000000000},{"Job":"definition|standard|0:0|gateway|sensor-1","EndTicks":639320619000000000},{"Job":"definition|standard|0:0|gateway|sensor-2","EndTicks":639320619000000000},{"Job":"definition|standard|0:0|gateway|sensor-3","EndTicks":639320616000000000},{"Job":"streams|standard|0:0","EndTicks":639320619000000000}],"Streams":[{"ProductId":"1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2041","Application":"orders","Log":"fix","Class":"standard","Tenant":"0:0","SeenTicks":639320619000000000,"LastLineTicks":639320617800000000,"Posting":[]},{"ProductId":"1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2041","Application":"orders","Log":"main","Class":"standard","Tenant":"0:0","SeenTicks":639320619000000000,"LastLineTicks":639320618400000000,"Posting":["credentials","d/gateway/sensor-1"]}],"Products":[{"ProductId":"1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2041","Key":"d/gateway/sensor-2"}]}""";

        private static readonly Guid ProductId = new("1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2041");
        private static readonly DateTime Posted = new(2026, 12, 5, 10, 5, 0, DateTimeKind.Utc);

        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-log-sensor-state-{Guid.NewGuid():N}");
        private readonly IDatabaseSettings _settings;
        private readonly LineStore _store = new();
        private readonly Values _values = new();
        private DateTime _now = Posted.AddMinutes(2.5);


        public LogSensorStateUpgradeTests()
        {
            _settings = new DatabaseSettings { DatabaseFolder = _folder, LargeFilesFolder = Path.Combine(_folder, "LargeFiles") };

            using (new DatabaseCore(_settings))
            {
            }

            using var rows = new LevelDBDatabaseAdapter(_settings.PathToEnvironmentDb);
            rows.Put("LogSensorState_"u8.ToArray(), Encoding.UTF8.GetBytes(StoredState));
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);


        [Fact]
        public async Task TheCounts_GoOnFromTheirCursor_AndEveryLineIsCountedOnce_AcrossRestarts()
        {
            // A line of "main" every 30 seconds from 10:00 to 11:30, some of them in the windows posted before the upgrade.
            _store.Lines = [.. Enumerable.Range(0, 180).Select(i => Posted.AddMinutes(-5).AddSeconds(30 * i))];

            // Right after the upgrade the next window is not settled yet: nothing is asked, and nothing is posted again.
            await RunAsync(ticks: 1);
            Assert.Empty(_store.Windows);
            Assert.Empty(_values.Of(".logs/orders/main/Lines"));

            // Down until 10:47, then three starts in a row a few ticks apart.
            _now = Posted.AddMinutes(42);

            for (var start = 0; start < 3; start++)
                await RunAsync(ticks: 6);

            // One query per window, each from where the one before ended, the first from the stored cursor.
            var last = LogSensorPlanner.Floor(_now - LogSensorOptions.Default.Settle, TimeSpan.FromMinutes(5));
            Assert.Equal(Posted, _store.Windows[0].From);
            Assert.Equal(_store.Windows.Skip(1).Select(w => w.From), _store.Windows.SkipLast(1).Select(w => w.To));
            Assert.True(_store.Windows[^1].To >= last.AddMinutes(-5), $"{_store.Windows[^1].To}");
            Assert.All(_store.Queries, q => Assert.Contains("stats by (\"product\", module, kind) count() lines", q));

            var counted = _values.Of(".logs/orders/main/Lines").Sum(v => ((IntSensorValue)v).Value);
            Assert.Equal(_store.Lines.Count(t => t >= Posted && t < _store.Windows[^1].To), counted);
            Assert.Equal(_values.Of(".logs/orders/main/Lines").Select(v => v.Time).Distinct().Count(), _values.Of(".logs/orders/main/Lines").Count);
        }

        [Fact]
        public async Task AStreamSeenBeforeTheUpgrade_KeepsTheAgeOfItsLastLine_AndNothingIsPostedForTheRemovedSensors()
        {
            _now = Posted.AddMinutes(7.5);

            await RunAsync(ticks: 1);

            // No line in the window: only the ages, from the last lines the stored row has (10:04 and 10:03).
            Assert.Equal([".logs/Log sensors", ".logs/orders/fix/Last line", ".logs/orders/main/Last line"], _values.Paths);
            Assert.Equal(TimeSpan.FromMinutes(6), ((TimeSpanSensorValue)Assert.Single(_values.Of(".logs/orders/main/Last line"))).Value);
            Assert.Equal(TimeSpan.FromMinutes(7), ((TimeSpanSensorValue)Assert.Single(_values.Of(".logs/orders/fix/Last line"))).Value);
            Assert.True(((BoolSensorValue)Assert.Single(_values.Of(".logs/Log sensors"))).Value);
        }

        [Fact]
        public async Task TheCursorsOfTheRemovedSensors_DoNotCountAsLag_AndAreForgottenAfterTheCatchUpHorizon()
        {
            _now = Posted.AddMinutes(7.5);
            var counters = await RunAsync(ticks: 1);

            Assert.Equal((0L, 0L, 0L), (counters.FailedQueries, counters.SkippedWindows, counters.StreamsForgotten));
            Assert.Equal(TimeSpan.Zero, counters.Lag);

            // Within the horizon they are kept beside the cursor of the counts, and what was posted is not written again.
            var state = StoredRow();
            Assert.Contains("credentials|standard|0:0", state);
            Assert.Contains("streams|standard|0:0", state);
            Assert.DoesNotContain("\"Posting\"", state);
            Assert.DoesNotContain("\"Products\"", state);

            // A day and more later, up all the time.
            for (; _now < Posted.AddHours(25); _now = _now.AddMinutes(5))
                await RunAsync(ticks: 1);

            state = StoredRow();
            Assert.DoesNotContain("credentials|", state);
            Assert.DoesNotContain("definition|", state);
            Assert.Contains("streams|standard|0:0", state);
        }


        // A server started over the database, ticking every minute, and stopped.
        private async Task<LogSensorCounters> RunAsync(int ticks)
        {
            using var database = new DatabaseCore(_settings);
            var scheduler = new LogSensorScheduler(Store(), _store, null, () => [Product(ProductId, "gw")], _values, new DatabaseLogSensorStateStore(database), null,
                () => _now);

            for (var i = 0; i < ticks; i++)
            {
                await scheduler.TickAsync();
                await scheduler.WhenPosted();

                if (i < ticks - 1)
                    _now = _now.AddMinutes(1);
            }

            return scheduler.TakeCounters();
        }

        private string StoredRow()
        {
            using var rows = new LevelDBDatabaseAdapter(_settings.PathToEnvironmentDb);

            Assert.True(rows.TryRead("LogSensorState_"u8.ToArray(), out var value));
            return Encoding.UTF8.GetString(value);
        }


        // A store that holds lines of one stream and counts those in the window asked for.
        private sealed class LineStore : ILogStoreClient
        {
            public List<DateTime> Lines { get; set; } = [];

            public List<(DateTime From, DateTime To)> Windows { get; } = [];

            public List<string> Queries { get; } = [];


            public Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                var (from, to) = (scope.Start.Value, scope.End.Value);
                Assert.StartsWith(LogSensorQueries.TimeFilter(from, to), query);

                Queries.Add(query);
                Windows.Add((from, to));

                var lines = Lines.Where(t => t >= from && t < to).ToList();

                return Task.FromResult(LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(lines.Count == 0
                    ? []
                    : [StreamRow("gw", "orders", "main", lines.Count, lines[^1].ToString("yyyy-MM-ddTHH:mm:ssZ"))], false)));
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();
        }


        private sealed class Values : IServerSensorValues
        {
            private readonly List<SensorValueBase> _posted = [];

            public IReadOnlyList<string> Paths => [.. _posted.Select(v => v.Path).Distinct().Order(StringComparer.Ordinal)];

            public IReadOnlyList<SensorValueBase> Of(string path) => [.. _posted.Where(v => v.Path == path)];

            public Task<Dictionary<string, string>> AddServerValuesAsync(Guid productId, IReadOnlyList<ServerSensorValue> values, CancellationToken token = default)
            {
                Assert.Equal(ProductId, productId);

                lock (_posted)
                    _posted.AddRange(values.Select(v => v.Value));

                return Task.FromResult(new Dictionary<string, string>());
            }
        }
    }
}
