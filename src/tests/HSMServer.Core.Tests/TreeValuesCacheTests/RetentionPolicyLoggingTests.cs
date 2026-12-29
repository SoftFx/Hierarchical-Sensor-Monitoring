using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ColPack.Batches;
using HSMCommon.Model;
using HSMTableBlocks;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.TableSensors;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;
using CoreTimeInterval = HSMServer.Core.Model.TimeInterval;

namespace HSMServer.Core.Tests.TreeValuesCacheTests
{
    public sealed class RetentionPolicyLoggingFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(RetentionPolicyLoggingTests);
    }


    // #2018, #2151: what the hourly retention pass (CheckSensorsHistoryAsync) does for a sensor and what it logs. The
    // pass removes the history older than the cutoff of the "Keep sensor history" period, and that cannot be undone, so
    // the line of a sensor it removes history from says the cutoff in a date format that cannot be misread. That is the
    // only Info line per sensor: the other outcomes are Debug lines, and the product has one line per pass with every
    // sensor in one of its counts. History is removed only when a row is stored below the cutoff, which the clear asks
    // the database. In the NLog-isolated collection (run alone), because the tests read what the pass logs through the
    // process-wide NLog configuration.
    [Collection("NLog isolated")]
    public class RetentionPolicyLoggingTests : MonitoringCoreTestsBase<RetentionPolicyLoggingFixture>, IDisposable
    {
        // A time as these lines print it: the round-trip format, as UTC (seven digits of the fraction, then Z).
        private const string UtcTimePattern = @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z";

        // What the clear says when it takes a failed read, or a row it cannot read, for yes.
        private const string NewestAtOrBelow = "the newest value at or below ";
        private const string TakenForYes = "; whether the range holds a row is not known, and the delete goes on";

        private readonly MemoryTarget _memory = new() { Layout = "${level}|${message}" };
        private readonly LoggingConfiguration _previous = LogManager.Configuration;

        private FailingDatabaseCore _failing;


        public RetentionPolicyLoggingTests(RetentionPolicyLoggingFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            LogManager.Setup().LoadConfiguration(cfg => cfg.ForLogger().WriteTo(_memory));
        }

        public void Dispose() => LogManager.Configuration = _previous;

        // A pass-through, so that a test can make the database report a failed read.
        protected override IDatabaseCore WrapDatabase(IDatabaseCore inner) => _failing = new FailingDatabaseCore(inner, _ => false);


        // === A sensor whose history the pass removes ===

        // A sensor that got its values in this process and was never cleared, the case of #2018: after the pass had
        // removed its old values, the line read "01/01/0001 00:00:00".

        [Fact]
        public Task ClearedSensor_ByACalendarPreset_TheLineNamesTheCutoff_AndTheValuesOlderThanItAreRemoved() =>
            CheckClearedSensorAsync(new TimeIntervalModel(CoreTimeInterval.Month), "Month", t => t.AddMonths(-1));

        [Fact]
        public Task ClearedSensor_ByAPeriodOfTicks_TheLineNamesTheCutoff_AndTheValuesOlderThanItAreRemoved() =>
            CheckClearedSensorAsync(new TimeIntervalModel(TimeSpan.FromDays(1).Ticks), $"Ticks({TimeSpan.FromDays(1)})", t => t.AddDays(-1));

        private async Task CheckClearedSensorAsync(TimeIntervalModel period, string text, Func<DateTime, DateTime> cutoffOf)
        {
            var (product, key) = await ProductAsync(period);
            var old = DateTime.UtcNow.AddYears(-1);
            var recent = DateTime.UtcNow.AddHours(-1);
            var (sensor, _) = await SeedAsync(product, key, old, recent);

            // The premise of #2018: From is not tracked until a load finds rows or a clear moves it.
            Assert.Equal(DateTime.MinValue, sensor.From);

            var (before, after) = await RunPassAsync();

            var cutoff = ReadCleared(sensor, text);

            // One line for the sensor, and no skipped one beside it at any level.
            Assert.Equal(LogLevel.Info, Assert.Single(PassLines(sensor)).Level);

            // The cutoff of this pass, from the pass's own clock.
            Assert.InRange(cutoff, cutoffOf(before), cutoffOf(after));

            // What the line says is what the pass removed: the old value, and nothing newer.
            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);

            // The recent value stays in the cache, so the history now starts at the cutoff.
            Assert.Equal(cutoff, sensor.From);

            AssertProductLine(product, Counts(removed: 1, total: 1));
        }

        // #2151, the case of a full clear: the UI's "Clear history" sends To = MaxValue, and the clear used to stamp
        // that into From with nothing lowering it again. Nothing is ever older than 9999-12-31, so the period removed
        // nothing more until a restart seeded From with the oldest row. From is still the bound after the clear, and a
        // value entering the empty cache brings it down, whatever the value's time.
        [Fact]
        public Task FullClear_ThenThePeriodGoesOnRemoving_WithoutARestart_ByACalendarPreset() =>
            CheckFullClearAsync(new TimeIntervalModel(CoreTimeInterval.Month), "Month", t => t.AddMonths(-1));

        [Fact]
        public Task FullClear_ThenThePeriodGoesOnRemoving_WithoutARestart_ByAPeriodOfTicks() =>
            CheckFullClearAsync(new TimeIntervalModel(TimeSpan.FromDays(30).Ticks), $"Ticks({TimeSpan.FromDays(30)})", t => t.AddDays(-30));

        private async Task CheckFullClearAsync(TimeIntervalModel period, string text, Func<DateTime, DateTime> cutoffOf)
        {
            var (product, key) = await ProductAsync(period);
            var (sensor, path) = await SeedAsync(product, key, DateTime.UtcNow.AddHours(-1));

            // The UI shape: To defaults to MaxValue.
            Assert.True((await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(sensor.Id))).IsOk);
            Assert.Empty(await ReadAsync(sensor));

            // Where the bug was: From is the bound of the clear, MaxValue.
            Assert.Equal(DateTime.MaxValue, sensor.From);

            // A value a year old: taken into the empty cache whatever its time, and it brings From down with it.
            var old = DateTime.UtcNow.AddYears(-1);
            await SendAsync(product, key, path, old);
            Assert.Equal(old, Assert.Single(await ReadAsync(sensor)).Time);
            Assert.Equal(old, sensor.From);

            var (before, after) = await RunPassAsync();

            var cutoff = ReadCleared(sensor, text);
            Assert.InRange(cutoff, cutoffOf(before), cutoffOf(after));

            // Removed by the period, with no restart.
            Assert.Empty(await ReadAsync(sensor));

            AssertProductLine(product, Counts(removed: 1, total: 1));
        }


        // === A sensor whose history the pass leaves ===

        // A sensor cleared before in this process: its line used to print the cutoff of the previous clear, one hour
        // back. Nothing is removed, so its line is a Debug one (#2151).
        [Fact]
        public async Task SensorWithNothingOlderThanTheCutoff_ItsLineIsDebug_AndSaysWhyNothingIsRemoved()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var recent = DateTime.UtcNow.AddHours(-1);
            var (sensor, _) = await SeedAsync(product, key, recent);

            var historyStart = DateTime.UtcNow.AddDays(-1);
            await MoveHistoryStartToAsync(sensor, historyStart);

            var (before, after) = await RunPassAsync();

            var (start, cutoff) = ReadSkippedStart(sensor, "Month");
            Assert.Equal(LogLevel.Debug, Assert.Single(PassLines(sensor)).Level);

            // The history starts where the clear left it, inside the period; the cutoff is this pass's.
            Assert.Equal(historyStart, start);
            Assert.InRange(cutoff, before.AddMonths(-1), after.AddMonths(-1));

            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);

            AssertProductLine(product, Counts(removed: 0, total: 1, nothingOlder: 1));
        }

        // #2151, the "Not checked" of #2018: a sensor whose From was never moved (01/01/0001) lies before the cutoff
        // on every pass, while nothing is stored below it. It used to be counted as cleared, and its empty range
        // deleted, on every pass.
        [Fact]
        public async Task SensorWithNoValueBelowTheCutoff_IsNotCounted_AndItsLineIsDebug()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var recent = DateTime.UtcNow.AddHours(-1);
            var (sensor, _) = await SeedAsync(product, key, recent);

            Assert.Equal(DateTime.MinValue, sensor.From);

            var (before, after) = await RunPassAsync();

            var line = Assert.Single(PassLines(sensor));
            Assert.Equal(LogLevel.Debug, line.Level);

            var cutoff = TimeOf(line.Message[$"Skipped [{sensor.Id}][{sensor.FullPath}] Month : no value is stored older than the cutoff ".Length..]);
            Assert.InRange(cutoff, before.AddMonths(-1), after.AddMonths(-1));

            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);

            AssertProductLine(product, Counts(removed: 0, total: 1, nothingOlder: 1));
        }

        // #2151, review: a read that fails is not "no row". A week answers a failed read as "no value here", and the plain
        // GetLatestValue goes on to an older week, so the question would have come back as an empty range: no delete, the
        // sensor counted as nothing older than the cutoff, and From moved up to the cutoff over rows that were still there,
        // which no later pass covered again until a restart. The clear asks through the read that reports the failure, and
        // takes a failure for yes: the delete goes on as it did before the question was asked.
        [Fact]
        public async Task AReadThatCannotBeAnswered_IsTakenForYes_TheRowsAreDeleted_AndFromDoesNotPassThem()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var old = DateTime.UtcNow.AddYears(-1);
            var recent = DateTime.UtcNow.AddHours(-1);
            var (sensor, _) = await SeedAsync(product, key, old, recent);

            // The recent value stays in the cache: the shape in which From moves to the cutoff, and must not do so over the old row.
            _failing.LatestValueReadFails = id => id == sensor.Id;

            var (before, after) = await RunPassAsync();

            var cutoff = ReadCleared(sensor, "Month");
            Assert.InRange(cutoff, before.AddMonths(-1), after.AddMonths(-1));

            // The old value is gone, so the cutoff is where the history starts now.
            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);
            Assert.Equal(cutoff, sensor.From);

            AssertProductLine(product, Counts(removed: 1, total: 1));

            // Said, as the read that used to ask here said it (#2151, second review).
            Assert.Equal($"{NewestAtOrBelow}{cutoff:O} cannot be read (a week's read that fails (test)){TakenForYes}", WarnOf(sensor));
        }

        // #2151, second review: a row that cannot be read as a value cannot tell either. Before the question was asked the
        // delete of a sensor without aggregation read no row here, so a corrupt row never stopped a delete: it must not
        // block the delete that is the way to remove it. The formatter throws on a row cut short, and answers null for
        // bytes that are no value at all; both are taken for yes.
        [Fact]
        public Task ARowTheFormatterThrowsOn_IsTakenForYes_TheRowsAreDeleted_AndItIsSaid() =>
            CheckUnreadableRowAsync(failing => failing.LatestValueIsCut = _ => true, "Failed to deserialize");

        [Fact]
        public Task ARowThatReadsAsNoValue_IsTakenForYes_TheRowsAreDeleted_AndItIsSaid() =>
            CheckUnreadableRowAsync(failing => failing.LatestValueIsGarbage = _ => true, "the bytes are no value");

        private async Task CheckUnreadableRowAsync(Action<FailingDatabaseCore> corrupt, string reason)
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var old = DateTime.UtcNow.AddYears(-1);
            var recent = DateTime.UtcNow.AddHours(-1);
            var (sensor, _) = await SeedAsync(product, key, old, recent);

            corrupt(_failing);

            var (before, after) = await RunPassAsync();

            var cutoff = ReadCleared(sensor, "Month");
            Assert.InRange(cutoff, before.AddMonths(-1), after.AddMonths(-1));

            // The old value is gone, so the cutoff is where the history starts now.
            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);
            Assert.Equal(cutoff, sensor.From);
            AssertProductLine(product, Counts(removed: 1, total: 1));

            Assert.Equal($"{NewestAtOrBelow}{cutoff:O} cannot be read as a value ({reason}){TakenForYes}", WarnOf(sensor));

            // And an operator's clear of the same sensor goes through as well.
            Assert.True((await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(sensor.Id))).IsOk);
            Assert.Empty(await ReadAsync(sensor));
        }

        // #2151, review: a clear that stops before its delete is an outcome of its own. An aggregated run that straddles
        // the cutoff is kept whole (its row would be cut in two), so values older than the cutoff are there; the pass
        // used to count such a sensor as "nothing older than the cutoff".
        [Fact]
        public async Task AnAggregatedRunStraddlingTheCutoff_IsKeptWhole_AndCountedAsNotCleared()
        {
            // The cutoff will fall inside the run. Mid-week, where equal values fold into one row (a run ends with its
            // storage week), and in the past.
            var now = DateTime.UtcNow;
            var midWeek = StartOfStorageWeek(now).AddDays(2.5);

            if (midWeek > now.AddHours(-2))
                midWeek = midWeek.AddDays(-7);

            var (product, key) = await ProductAsync(new TimeIntervalModel((now - midWeek).Ticks));
            var (sensor, path) = await NewSensorAsync(product);
            await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = sensor.Id, AggregateValues = true, Initiator = InitiatorInfo.System });

            var start = midWeek.AddHours(-1);
            await SendAsync(product, key, path, start, midWeek.AddHours(1));

            // What a restart does: the history load cuts From to the oldest row, the first tick of the run.
            sensor.Cut(start);

            await _valuesCache.CheckSensorsHistoryAsync();

            // The run is kept whole, and From with it.
            Assert.Equal(start, Assert.Single(await ReadAsync(sensor)).Time);
            Assert.Equal(start, sensor.From);

            // The pass says no line of its own for the sensor; the clear's line names the range it refused.
            var line = Assert.Single(PassLines(sensor));
            Assert.Equal(LogLevel.Info, line.Level);
            Assert.Equal($"ClearSensorHistory {sensor.Id} failed: {start:O} > {start.AddTicks(-1):O}", line.Message);

            AssertProductLine(product, Counts(removed: 0, total: 1, notCleared: 1));
        }

        // Monday 00:00 UTC of the week the time falls in: the storage week, which ends a run of equal values.
        private static DateTime StartOfStorageWeek(DateTime time)
        {
            var daysSinceMonday = ((int)time.DayOfWeek - 1 + 7) % 7;

            return time.Date.AddDays(-daysSinceMonday);
        }

        // The cutoff and the decision to clear come from one reading of the clock: a sensor whose history starts about
        // where the cutoff falls is cleared or skipped as the clock falls, and either way its line is true. The review of
        // #2018 found the clock read once for TimeIsUp and once more for the cutoff: a history start between the two
        // readings was announced as cleared, then logged as failed on its empty range, and counted as cleared all the same.
        [Fact]
        public async Task HistoryStartingAroundTheCutoff_IsClearedOrSkipped_AndItsLineIsTrue()
        {
            var period = TimeSpan.FromHours(2);
            var (product, key) = await ProductAsync(new TimeIntervalModel(period.Ticks));
            var text = $"Ticks({period})";

            // Where the cutoff of the pass will fall, give or take the time the rest of the seeding takes. The history
            // starts are spread around that place, ten times further apart at each step: the first starts ten minutes
            // before it and the last ten minutes after it, and wherever the cutoff falls in between, the line of a start
            // next to it has to be true.
            var about = DateTime.UtcNow - period;
            var steps = new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10) };
            var offsets = steps.Reverse().Select(step => -step).Concat(steps.Skip(1));
            var recent = DateTime.UtcNow.AddMinutes(-30);
            var seeded = new List<(BaseSensorModel Sensor, DateTime Start, DateTime Value)>();

            foreach (var offset in offsets)
            {
                // A value at the start of the history, and a recent one that keeps the cache from emptying.
                var value = about + offset;
                var (sensor, _) = await SeedAsync(product, key, value, recent);

                var start = value.AddTicks(-1);
                await MoveHistoryStartToAsync(sensor, start);

                seeded.Add((sensor, start, value));
            }

            await _valuesCache.CheckSensorsHistoryAsync();

            var cleared = 0;
            foreach (var (sensor, start, value) in seeded)
            {
                // One line, and no failure of the clear beside it.
                var line = Assert.Single(PassLines(sensor));

                if (line.Level == LogLevel.Info)
                {
                    // The history does start before the cutoff, the value at the start is gone, and the clear reached the cutoff.
                    var cutoff = ReadCleared(sensor, text);
                    Assert.True(start < cutoff, $"the history starts at {start:O}, not before the cutoff {cutoff:O}");
                    Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);
                    Assert.Equal(cutoff, sensor.From);

                    cleared++;
                }
                else
                {
                    // The history starts at or after the cutoff, the line says so, and both values are still there.
                    Assert.Equal(LogLevel.Debug, line.Level);

                    var (loggedStart, cutoff) = ReadSkippedStart(sensor, text);
                    Assert.Equal(start, loggedStart);
                    Assert.True(start >= cutoff, $"the history starts at {start:O}, before the cutoff {cutoff:O}");
                    Assert.Equal(new[] { value, recent }.OrderBy(t => t).ToList(), (await ReadAsync(sensor)).Select(v => v.Time).OrderBy(t => t).ToList());
                }
            }

            // The first sensor seeded starts ten minutes before the cutoff, the last ten minutes after it.
            Assert.InRange(cleared, 1, seeded.Count - 1);
        }

        [Fact]
        public async Task SensorUnderAPeriodThatNeverRemoves_ItsLineIsDebug_AndSaysSo()
        {
            var (product, key) = await ProductAsync(TimeIntervalModel.None);
            var old = DateTime.UtcNow.AddYears(-1);
            var (sensor, _) = await SeedAsync(product, key, old);

            await _valuesCache.CheckSensorsHistoryAsync();

            Assert.Equal("None : the period never removes history", SingleLine(LogLevel.Debug, $"Skipped [{sensor.Id}][{sensor.FullPath}] "));
            Assert.Equal(old, Assert.Single(await ReadAsync(sensor)).Time);

            AssertProductLine(product, Counts(removed: 0, total: 1, neverRemoves: 1));
        }


        // === The counts of the product ===

        // #2151: "cleared N of M" counted the sensors whose period fired, not those that lost a row. Under a product
        // with a month: (a) a sensor that never received a value, (b) one with a value an hour old, (c) one with a value
        // a year old. Only (c) loses a row, in the first of two passes.
        [Fact]
        public async Task TheProductLine_CountsTheSensorsThatLostHistory_NotThoseWhosePeriodFired()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));

            var (neverReceived, _) = await NewSensorAsync(product);
            var (nothingOlder, _) = await SeedAsync(product, key, DateTime.UtcNow.AddHours(-1));
            var (old, _) = await SeedAsync(product, key, DateTime.UtcNow.AddYears(-1));

            await _valuesCache.CheckSensorsHistoryAsync();
            await _valuesCache.CheckSensorsHistoryAsync();

            var name = $"Clear history: [{product.Id}] {product.DisplayName} : ";

            // One line per pass, with the count of the sensors that lost history: 1 of 3, then 0 of 3.
            Assert.Equal(
            [
                name + Counts(removed: 1, total: 3, nothingOlder: 2),
                name + Counts(removed: 0, total: 3, nothingOlder: 3),
            ], Lines(LogLevel.Info, name));

            // #2151: an Info line per sensor only when its history was removed: one in both passes, for the sensor that
            // lost a row; the other two have a Debug line per pass.
            ReadCleared(old, "Month");
            Assert.Single(Lines(LogLevel.Info, "Clearing history ["));
            Assert.Equal(2, Lines(LogLevel.Debug, $"Skipped [{neverReceived.Id}]").Count);
            Assert.Equal(2, Lines(LogLevel.Debug, $"Skipped [{nothingOlder.Id}]").Count);
            Assert.Single(Lines(LogLevel.Debug, $"Skipped [{old.Id}]"));

            Assert.Empty(await ReadAsync(old));
            Assert.Empty(await ReadAsync(neverReceived));
        }

        // #2151, third review: a sensor with no row must not cost a walk through every retained week on every pass. The
        // pass asks about [From, cutoff], the question reads the weeks of that range alone, and a clear that found nothing
        // leaves From at its bound: the first pass asks from the start of time, the second only since the first cutoff. (The
        // first version put From back to 01/01/0001 on an empty cache, and the question read every week up to the cutoff.)
        [Fact]
        public async Task APassOnASensorWithNoValues_AsksAboutTheWholeHistoryOnce_ThenOnlySinceThePreviousCutoff()
        {
            var (product, _) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var (sensor, _) = await NewSensorAsync(product);

            await _valuesCache.CheckSensorsHistoryAsync();
            await _valuesCache.CheckSensorsHistoryAsync();

            // One question per pass, for the one sensor of the product.
            Assert.Equal(2, _failing.NewestValueReads.Count);
            Assert.All(_failing.NewestValueReads, r => Assert.Equal(sensor.Id, r.SensorId));

            var (firstRead, secondRead) = (_failing.NewestValueReads[0], _failing.NewestValueReads[1]);

            // The first pass asked from the start of time up to its cutoff, and left From at that cutoff; the second asked
            // only about the time since.
            Assert.True(firstRead.To - firstRead.From > secondRead.To - secondRead.From, "the first pass asks about the wider range");
            Assert.Equal(firstRead.To, secondRead.From);
            Assert.True(secondRead.To > secondRead.From, "the second pass asks about the time since the first cutoff");
        }

        // The other two counts: a sensor under Forever and a table sensor are each in one count of the line, and the
        // pass says no line at Info for either.
        [Fact]
        public async Task SensorUnderForever_AndATableSensor_AreEachInOneCount_OfTheProductLine()
        {
            var (product, key) = await ProductAsync(TimeIntervalModel.None);
            var (forever, _) = await SeedAsync(product, key, DateTime.UtcNow.AddYears(-1));

            var (table, _) = await NewTableSensorAsync(product);

            await _valuesCache.CheckSensorsHistoryAsync();

            Assert.Empty(Lines(LogLevel.Info, $"Clearing history [{forever.Id}]"));
            Assert.Empty(Lines(LogLevel.Info, $"Clearing history [{table.Id}]"));

            AssertProductLine(product, Counts(removed: 0, total: 2, neverRemoves: 1, tables: 1));
        }

        // A clear that would end before the history starts removes nothing and says its two bounds in the same format.
        [Fact]
        public async Task ClearEndingBeforeTheHistoryStart_SaysItsBoundsInTheSameFormat()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var (sensor, _) = await SeedAsync(product, key, DateTime.UtcNow.AddHours(-1));

            var historyStart = DateTime.UtcNow.AddDays(-1);
            await MoveHistoryStartToAsync(sensor, historyStart);

            var earlier = historyStart.AddHours(-1);
            Assert.True((await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(sensor.Id, earlier))).IsOk);

            Assert.Equal($"{historyStart:O} > {earlier:O}", SingleLine(LogLevel.Info, $"ClearSensorHistory {sensor.Id} failed: "));
        }


        // === Helpers ===

        // The pass, with the moments just before and after it: the cutoff is taken from the clock inside it.
        private async Task<(DateTime Before, DateTime After)> RunPassAsync()
        {
            var before = DateTime.UtcNow;
            await _valuesCache.CheckSensorsHistoryAsync();

            return (before, DateTime.UtcNow);
        }

        // A clear that removes nothing moves From to where it ended.
        private async Task MoveHistoryStartToAsync(BaseSensorModel sensor, DateTime start) =>
            Assert.True((await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(sensor.Id, start))).IsOk);

        // A product of its own with the given "Keep sensor history", and a key that writes to it.
        private async Task<(ProductModel Product, Guid Key)> ProductAsync(TimeIntervalModel keepHistory)
        {
            var product = await _valuesCache.AddProductAsync($"product-{Guid.NewGuid():N}", Guid.NewGuid());
            var key = _valuesCache.AddAccessKey(new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(productId: product.Id.ToString())));

            Assert.True((await ((ITreeValuesCache)_valuesCache).UpdateProductAsync(new ProductUpdate
            {
                Id = product.Id,
                KeepHistory = keepHistory,
                Initiator = InitiatorInfo.System,
            })).IsOk);

            return (product, key.Id);
        }

        // A new sensor path under the product.
        private static string NewPath() => $"s{Guid.NewGuid():N}"[..12] + "/value";

        // A sensor that never received a value: registered with its type, no value sent.
        private async Task<(BaseSensorModel Sensor, string Path)> NewSensorAsync(ProductModel product)
        {
            var path = NewPath();

            var registration = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(product.Id, path)
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Integer,
                TypeIsExplicit = true,
            });
            Assert.True(registration.IsOk, registration.Error);

            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor));

            return (sensor, path);
        }

        // A table sensor, which the pass skips (#1844).
        private async Task<(BaseSensorModel Sensor, string Path)> NewTableSensorAsync(ProductModel product)
        {
            var path = $"t{Guid.NewGuid():N}"[..12] + "/quotes";

            _valuesCache.TableBlockSequence = () => 1;
            var registration = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(product.Id, path)
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Table,
                TypeIsExplicit = true,
                Schema = new TableSchema([new TableSchemaColumn("time", TableColumnType.Time), new TableSchemaColumn("bid", TableColumnType.Double)]),
            });
            Assert.True(registration.IsOk, registration.Error);

            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor));

            return (sensor, path);
        }

        private async Task<(BaseSensorModel Sensor, string Path)> SeedAsync(ProductModel product, Guid key, params DateTime[] times)
        {
            var path = NewPath();

            await SendAsync(product, key, path, times);

            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor));

            return (sensor, path);
        }

        private async Task SendAsync(ProductModel product, Guid key, string path, params DateTime[] times)
        {
            foreach (var time in times)
            {
                var result = await _valuesCache.AddSensorValueAsync(key, product.Id,
                    new IntSensorValue { Path = path, Time = time, Value = 1, Status = HSMSensorDataObjects.SensorStatus.Ok });
                Assert.True(result.IsOk, result.Error);
            }
        }

        private async Task<List<BaseValue>> ReadAsync(BaseSensorModel sensor)
        {
            var stored = new List<BaseValue>();

            await foreach (var page in _valuesCache.GetSensorValuesPage(sensor.Id, DateTime.MinValue, DateTime.UtcNow, -TreeValuesCache.MaxHistoryCount))
                stored.AddRange(page);

            return stored;
        }


        // === The lines ===

        // The counts of the product's line, after "Clear history: [id] name : "; the zero ones are named as they are printed.
        private static string Counts(int removed, int total, int nothingOlder = 0, int notCleared = 0, int neverRemoves = 0, int tables = 0, int failed = 0) =>
            $"history removed from {removed} of {total} sensors, nothing older than the cutoff {nothingOlder}, not cleared {notCleared}, " +
            $"the period never removes history {neverRemoves}, table sensors {tables}, failed {failed}";

        private void AssertProductLine(ProductModel product, string counts) =>
            Assert.Equal($"{product.DisplayName} : {counts}", SingleLine(LogLevel.Info, $"Clear history: [{product.Id}] "));

        // The one Warn of the clear about the sensor: what follows its id.
        private string WarnOf(BaseSensorModel sensor) => SingleLine(LogLevel.Warn, $"ClearSensorHistory {sensor.Id}: ");

        // The lines of the pass about the sensor: its clearing or skipped line, and a failure of its clear if there is one.
        private List<(LogLevel Level, string Message)> PassLines(BaseSensorModel sensor) =>
            _memory.Logs.Select(Line).Where(l => l.Message.StartsWith($"Clearing history [{sensor.Id}][", StringComparison.Ordinal)
                                              || l.Message.StartsWith($"Skipped [{sensor.Id}][", StringComparison.Ordinal)
                                              || l.Message.StartsWith($"ClearSensorHistory {sensor.Id} ", StringComparison.Ordinal)).ToList();

        // A logged line: its level and its message (the target's layout is "level|message").
        private static (LogLevel Level, string Message) Line(string logged)
        {
            var separator = logged.IndexOf('|');

            return (LogLevel.FromString(logged[..separator]), logged[(separator + 1)..]);
        }

        private List<string> Lines(LogLevel level, string prefix) =>
            _memory.Logs.Where(l => l.StartsWith($"{level}|{prefix}", StringComparison.Ordinal)).Select(l => Line(l).Message).ToList();

        // The one line of the level that starts with the prefix; what follows the prefix is the rest of the line.
        private string SingleLine(LogLevel level, string prefix)
        {
            var message = Line(Assert.Single(_memory.Logs, l => l.StartsWith($"{level}|{prefix}", StringComparison.Ordinal))).Message;

            return message[prefix.Length..];
        }

        // The cutoff that the clearing line of the sensor names.
        private DateTime ReadCleared(BaseSensorModel sensor, string text) =>
            TimeOf(SingleLine(LogLevel.Info, $"Clearing history [{sensor.Id}][{sensor.FullPath}] {text} : values older than "));

        // The skipped line of a sensor whose history starts inside the period: where its history starts, and the cutoff.
        private (DateTime Start, DateTime Cutoff) ReadSkippedStart(BaseSensorModel sensor, string text)
        {
            const string separator = ", nothing older than the cutoff ";
            var parts = SingleLine(LogLevel.Debug, $"Skipped [{sensor.Id}][{sensor.FullPath}] {text} : history starts at ").Split(separator);
            Assert.Equal(2, parts.Length);

            return (TimeOf(parts[0]), TimeOf(parts[1]));
        }

        // The time a line ends with, read back. The whole text must be that time, in the one format of these lines.
        private static DateTime TimeOf(string text)
        {
            Assert.Matches($"^{UtcTimePattern}$", text);

            return DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
    }
}
