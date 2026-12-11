using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using HSMCommon.Model;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.TableOfChanges;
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


    // #2018: what the hourly retention pass (CheckSensorsHistoryAsync) logs for a sensor. The pass removes the history
    // older than the cutoff of the "Keep sensor history" period, and that cannot be undone, so its line says the cutoff
    // in a date format that cannot be misread. Both lines of the pass printed the sensor's From in its place: the start of
    // the history as the cache tracks it, which is 01/01/0001 until a load finds rows or a clear moves it, and then the
    // cutoff of an earlier pass. In the NLog-isolated collection (run alone), because the tests read what the pass logs
    // through the process-wide NLog configuration.
    [Collection("NLog isolated")]
    public class RetentionPolicyLoggingTests : MonitoringCoreTestsBase<RetentionPolicyLoggingFixture>, IDisposable
    {
        // A time as these lines print it: the round-trip format, as UTC (seven digits of the fraction, then Z).
        private const string UtcTimePattern = @"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}Z";

        private readonly MemoryTarget _memory = new() { Layout = "${message}" };
        private readonly LoggingConfiguration _previous = LogManager.Configuration;


        public RetentionPolicyLoggingTests(RetentionPolicyLoggingFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            LogManager.Setup().LoadConfiguration(cfg => cfg.ForLogger().WriteTo(_memory));
        }

        public void Dispose() => LogManager.Configuration = _previous;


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
            var sensor = await SeedAsync(product, key, old, recent);

            // The premise of #2018: From is not tracked until a load finds rows or a clear moves it.
            Assert.Equal(DateTime.MinValue, sensor.From);

            var (before, after) = await RunPassAsync();

            var cutoff = ReadCleared(sensor, text);
            Assert.DoesNotContain(_memory.Logs, l => l.StartsWith($"Skipped [{sensor.Id}]"));

            // The cutoff of this pass, from the pass's own clock.
            Assert.InRange(cutoff, cutoffOf(before), cutoffOf(after));

            // What the line says is what the pass removed: the old value, and nothing newer.
            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);

            // The clear moves From to the cutoff, the date the next pass used to print.
            Assert.Equal(cutoff, sensor.From);
        }

        // A sensor cleared before in this process: its line read the cutoff of the previous pass, one hour back.
        [Fact]
        public async Task SensorWithNothingOlderThanTheCutoff_TheLineSaysWhyNothingIsRemoved()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var recent = DateTime.UtcNow.AddHours(-1);
            var sensor = await SeedAsync(product, key, recent);

            var historyStart = DateTime.UtcNow.AddDays(-1);
            await MoveHistoryStartToAsync(sensor, historyStart);

            var (before, after) = await RunPassAsync();

            var (start, cutoff) = ReadSkipped(sensor, "Month");
            Assert.DoesNotContain(_memory.Logs, l => l.StartsWith($"Clearing history [{sensor.Id}]"));

            // The history starts where the clear left it, inside the period; the cutoff is this pass's.
            Assert.Equal(historyStart, start);
            Assert.InRange(cutoff, before.AddMonths(-1), after.AddMonths(-1));

            Assert.Equal(recent, Assert.Single(await ReadAsync(sensor)).Time);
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
            var seeded = new List<(BaseSensorModel Sensor, DateTime Start)>();

            foreach (var offset in offsets)
            {
                var sensor = await SeedAsync(product, key, DateTime.UtcNow.AddMinutes(-30));

                var start = about + offset;
                await MoveHistoryStartToAsync(sensor, start);

                seeded.Add((sensor, start));
            }

            await _valuesCache.CheckSensorsHistoryAsync();

            var cleared = 0;
            foreach (var (sensor, start) in seeded)
            {
                // One line, and no failure of the clear beside it.
                var line = Assert.Single(PassLines(sensor));

                if (line.StartsWith($"Clearing history [{sensor.Id}]", StringComparison.Ordinal))
                {
                    // The history does start before the cutoff, and the clear reached the cutoff.
                    var cutoff = ReadCleared(sensor, text);
                    Assert.True(start < cutoff, $"the history starts at {start:O}, not before the cutoff {cutoff:O}");
                    Assert.Equal(cutoff, sensor.From);

                    cleared++;
                }
                else
                {
                    // The history starts at or after the cutoff, and the line says so.
                    var (loggedStart, cutoff) = ReadSkipped(sensor, text);
                    Assert.Equal(start, loggedStart);
                    Assert.True(start >= cutoff, $"the history starts at {start:O}, before the cutoff {cutoff:O}");
                }
            }

            // The first sensor seeded starts ten minutes before the cutoff, the last ten minutes after it.
            Assert.InRange(cleared, 1, seeded.Count - 1);
        }

        [Fact]
        public async Task SensorUnderAPeriodThatNeverRemoves_TheLineSaysSo()
        {
            var (product, key) = await ProductAsync(TimeIntervalModel.None);
            var old = DateTime.UtcNow.AddYears(-1);
            var sensor = await SeedAsync(product, key, old);

            await _valuesCache.CheckSensorsHistoryAsync();

            Assert.Equal("None : the period never removes history", SingleLine($"Skipped [{sensor.Id}][{sensor.FullPath}] "));
            Assert.DoesNotContain(_memory.Logs, l => l.StartsWith($"Clearing history [{sensor.Id}]"));

            Assert.Equal(old, Assert.Single(await ReadAsync(sensor)).Time);
        }

        // A clear that would end before the history starts removes nothing and says its two bounds in the same format.
        [Fact]
        public async Task ClearEndingBeforeTheHistoryStart_SaysItsBoundsInTheSameFormat()
        {
            var (product, key) = await ProductAsync(new TimeIntervalModel(CoreTimeInterval.Month));
            var sensor = await SeedAsync(product, key, DateTime.UtcNow.AddHours(-1));

            var historyStart = DateTime.UtcNow.AddDays(-1);
            await MoveHistoryStartToAsync(sensor, historyStart);

            var earlier = historyStart.AddHours(-1);
            Assert.True((await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(sensor.Id, earlier))).IsOk);

            Assert.Equal($"{historyStart:O} > {earlier:O}", SingleLine($"ClearSensorHistory {sensor.Id} failed: "));
        }


        // === Helpers ===

        // The pass, with the moments just before and after it: the cutoff is taken from the clock inside it.
        private async Task<(DateTime Before, DateTime After)> RunPassAsync()
        {
            var before = DateTime.UtcNow;
            await _valuesCache.CheckSensorsHistoryAsync();

            return (before, DateTime.UtcNow);
        }

        // A clear that removes nothing moves From to where it ended, as the clear of an earlier pass does.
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

        private async Task<BaseSensorModel> SeedAsync(ProductModel product, Guid key, params DateTime[] times)
        {
            var path = $"s{Guid.NewGuid():N}"[..12] + "/value";

            foreach (var time in times)
            {
                var result = await _valuesCache.AddSensorValueAsync(key, product.Id,
                    new IntSensorValue { Path = path, Time = time, Value = 1, Status = HSMSensorDataObjects.SensorStatus.Ok });
                Assert.True(result.IsOk, result.Error);
            }

            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor));

            return sensor;
        }

        // The lines of the pass about the sensor: its clearing or skipped line, and a failure of its clear if there is one.
        private List<string> PassLines(BaseSensorModel sensor) =>
            _memory.Logs.Where(l => l.StartsWith($"Clearing history [{sensor.Id}][", StringComparison.Ordinal)
                                  || l.StartsWith($"Skipped [{sensor.Id}][", StringComparison.Ordinal)
                                  || l.StartsWith($"ClearSensorHistory {sensor.Id} ", StringComparison.Ordinal)).ToList();

        // The cutoff that the clearing line of the sensor names.
        private DateTime ReadCleared(BaseSensorModel sensor, string text) =>
            TimeOf(SingleLine($"Clearing history [{sensor.Id}][{sensor.FullPath}] {text} : values older than "));

        // The skipped line of a sensor that has a cutoff: where its history starts, and the cutoff.
        private (DateTime Start, DateTime Cutoff) ReadSkipped(BaseSensorModel sensor, string text)
        {
            const string separator = ", nothing older than the cutoff ";
            var parts = SingleLine($"Skipped [{sensor.Id}][{sensor.FullPath}] {text} : history starts at ").Split(separator);
            Assert.Equal(2, parts.Length);

            return (TimeOf(parts[0]), TimeOf(parts[1]));
        }

        // The one line that starts with the prefix; what follows the prefix is the rest of the line.
        private string SingleLine(string prefix) => Assert.Single(_memory.Logs, l => l.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];

        // The time a line ends with, read back. The whole text must be that time, in the one format of these lines.
        private static DateTime TimeOf(string text)
        {
            Assert.Matches($"^{UtcTimePattern}$", text);

            return DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        private async Task<List<BaseValue>> ReadAsync(BaseSensorModel sensor)
        {
            var stored = new List<BaseValue>();

            await foreach (var page in _valuesCache.GetSensorValuesPage(sensor.Id, DateTime.MinValue, DateTime.UtcNow, -TreeValuesCache.MaxHistoryCount))
                stored.AddRange(page);

            return stored;
        }
    }
}
