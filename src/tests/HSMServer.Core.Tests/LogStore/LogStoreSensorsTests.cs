using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects;
using HSMServer.BackgroundServices;
using HSMServer.Core.LogStore;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.LogStore;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    /// <summary>
    /// The self-monitoring of the log store (#2038): each class's instance sampled once through its read login; Available
    /// while it answers and its drop counters can be read, the dropped lines with an alert when they grow, and the disk.
    /// </summary>
    public sealed class LogStoreSensorsTests
    {
        private static readonly LogStoreHealth Fast = new(TimeSpan.FromMilliseconds(12));

        private readonly Dictionary<string, object> _sensors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, InstantSensorOptions> _options = new(StringComparer.Ordinal);
        private readonly Mock<IDataCollector> _collector = new(MockBehavior.Strict);
        private readonly Mock<ILogStoreClient> _client = new(MockBehavior.Strict);
        private readonly LogStoreSensors _node;


        public LogStoreSensorsTests()
        {
            _collector.Setup(c => c.CreateBoolSensor(It.IsAny<string>(), It.IsAny<InstantSensorOptions>()))
                      .Returns((string path, InstantSensorOptions options) => Register<bool>(path, options));
            _collector.Setup(c => c.CreateIntSensor(It.IsAny<string>(), It.IsAny<InstantSensorOptions>()))
                      .Returns((string path, InstantSensorOptions options) => Register<int>(path, options));
            _collector.Setup(c => c.CreateDoubleSensor(It.IsAny<string>(), It.IsAny<InstantSensorOptions>()))
                      .Returns((string path, InstantSensorOptions options) => Register<double>(path, options));

            _node = new LogStoreSensors(_collector.Object);
        }


        [Fact]
        public async Task EachClass_IsSampledOnce_ThroughItsFirstTenant()
        {
            var store = HostConfigurationComposerTests.Store();
            var asked = new List<LogStoreTarget>();

            _client.Setup(c => c.GetHealthAsync(It.IsAny<LogStoreTarget>(), It.IsAny<CancellationToken>()))
                   .Callback((LogStoreTarget t, CancellationToken _) => asked.Add(t))
                   .ReturnsAsync(LogStoreResult<LogStoreHealth>.Ok(Fast));
            _client.Setup(c => c.GetDropCountersAsync(It.IsAny<LogStoreTarget>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(LogStoreResult<LogStoreDropCounters>.Ok(Counters(0)));

            await new LogStoreSensorsService(store, _client.Object, _node).SampleAsync();

            Assert.Equal([("short", 0u), ("long", 0u)], asked.Select(t => (t.ClassName, t.AccountId)));
            Assert.Equal((true, SensorStatus.Ok, "answers in 12 ms"), Last<bool>("short", LogStoreSensors.AvailableName));
            Assert.Equal((true, SensorStatus.Ok, "answers in 12 ms"), Last<bool>("long", LogStoreSensors.AvailableName));
        }

        // The Store tab of the admin page (#2043, step 8.6) shows each class's disk from the last sample, and a failed sample
        // by its status only: the store's message stays in the sensor's comment.
        [Fact]
        public async Task EachClassesSample_IsKeptForTheStoreTab_AndAFailureByItsStatusOnly()
        {
            var store = HostConfigurationComposerTests.Store();
            var usage = new LogStoreUsage(store, _client.Object, () => new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc));
            var counters = Counters(0) with { FreeDiskBytes = 5, TotalDiskBytes = 20, StoredBytes = 7 };

            _client.Setup(c => c.GetHealthAsync(It.Is<LogStoreTarget>(t => t.ClassName == "short"), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(LogStoreResult<LogStoreHealth>.Ok(Fast));
            _client.Setup(c => c.GetHealthAsync(It.Is<LogStoreTarget>(t => t.ClassName == "long"), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(LogStoreResult<LogStoreHealth>.Fail(LogStoreCallStatus.Unreachable, "dial tcp: the store's own words"));
            _client.Setup(c => c.GetDropCountersAsync(It.IsAny<LogStoreTarget>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(LogStoreResult<LogStoreDropCounters>.Ok(counters));

            Assert.Null(usage.DiskOf("short"));

            await new LogStoreSensorsService(store, _client.Object, _node, usage).SampleAsync();

            Assert.Equal(new LogStoreDiskSample(new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc), true, LogStoreCallStatus.Ok, 5, 20, 7, false),
                usage.DiskOf("short"));
            Assert.Equal((false, LogStoreCallStatus.Unreachable, (long?)null), (usage.DiskOf("long").Available, usage.DiskOf("long").Status, usage.DiskOf("long").FreeBytes));
            Assert.DoesNotContain("own words", usage.DiskOf("long").ToString());
        }

        [Fact]
        public async Task WithTheStoreOff_NothingIsSampled()
        {
            await new LogStoreSensorsService(LogStoreOptions.Off, _client.Object, _node).SampleAsync();

            Assert.Empty(_sensors);
        }

        [Fact]
        public void DroppedLines_AreAnErrorWithAnAlert_InTheSampleInWhichTheyGrew()
        {
            _node.Post("short", Healthy(), Metrics(Counters(0)));
            Assert.Equal((0, SensorStatus.Ok, ""), Last<int>("short", LogStoreSensors.DroppedName));

            _node.Post("short", Healthy(), Metrics(Counters(3, tooLong: 1)));
            Assert.Equal((4, SensorStatus.Error, "too_small_timestamp: 3, too long lines: 1"), Last<int>("short", LogStoreSensors.DroppedName));

            _node.Post("short", Healthy(), Metrics(Counters(3, tooLong: 1)));
            Assert.Equal((4, SensorStatus.Ok, "too_small_timestamp: 3, too long lines: 1"), Last<int>("short", LogStoreSensors.DroppedName));

            // A restarted store counts from 0 again: no drop yet is no error, a drop since its restart is one even when the
            // count is below the last one.
            _node.Post("short", Healthy(), Metrics(Counters(0)));
            Assert.Equal(SensorStatus.Ok, Last<int>("short", LogStoreSensors.DroppedName).Status);

            _node.Post("short", Healthy(), Metrics(Counters(5)));
            _node.Post("short", Healthy(), Metrics(Counters(1)));
            Assert.Equal((1, SensorStatus.Error, "too_small_timestamp: 1"), Last<int>("short", LogStoreSensors.DroppedName));

            var alert = Assert.Single(_options[$"{LogStoreSensors.NodeName}/short/{LogStoreSensors.DroppedName}"].Alerts);
            Assert.NotNull(alert);
        }

        // The first sample after the server started is the baseline: its drops may be older than the start (raised then,
        // if the server ran), so they are shown, not raised again; the next growth is.
        [Fact]
        public void TheFirstSampleAfterTheStart_IsTheBaseline_ShownButNotAnError()
        {
            _node.Post("long", Healthy(), Metrics(Counters(2)));
            Assert.Equal((2, SensorStatus.Ok, "too_small_timestamp: 2"), Last<int>("long", LogStoreSensors.DroppedName));

            _node.Post("long", Healthy(), Metrics(Counters(3)));
            Assert.Equal((3, SensorStatus.Error, "too_small_timestamp: 3"), Last<int>("long", LogStoreSensors.DroppedName));
        }

        [Fact]
        public void AStoreThatDoesNotAnswer_IsUnavailable_AndNothingElseIsPosted()
        {
            _node.Post("short", LogStoreResult<LogStoreHealth>.Fail(LogStoreCallStatus.Unreachable, "connection refused"), null);

            Assert.Equal((false, SensorStatus.Error, "Unreachable: connection refused"), Last<bool>("short", LogStoreSensors.AvailableName));
            Assert.Empty(Values<int>("short", LogStoreSensors.DroppedName));
            Assert.Single(_options[$"{LogStoreSensors.NodeName}/short/{LogStoreSensors.AvailableName}"].Alerts);
        }

        [Fact]
        public void DropCountersThatCannotBeRead_MakeTheStoreUnavailable()
        {
            _node.Post("short", Healthy(), LogStoreResult<LogStoreDropCounters>.Fail(LogStoreCallStatus.Unauthorized, "403"));
            Assert.Equal((false, SensorStatus.Error), Pair(Last<bool>("short", LogStoreSensors.AvailableName)));
            Assert.Contains("drop counters cannot be read (Unauthorized)", Last<bool>("short", LogStoreSensors.AvailableName).Comment);

            _node.Post("short", Healthy(), Metrics(new LogStoreDropCounters(new Dictionary<string, long>(), 0, false)));
            Assert.Contains("no drop counters", Last<bool>("short", LogStoreSensors.AvailableName).Comment);
            Assert.Empty(Values<int>("short", LogStoreSensors.DroppedName));
        }

        [Fact]
        public void TheDisk_IsPosted_AndAReadOnlyStorageIsUnavailable()
        {
            var counters = Counters(0) with { FreeDiskBytes = 5L * 1024 * 1024 * 1024, TotalDiskBytes = 20L * 1024 * 1024 * 1024, StoredBytes = 1536L * 1024 * 1024, ReadOnly = true };

            _node.Post("short", Healthy(), Metrics(counters));

            Assert.Equal((5.0, SensorStatus.Ok, "of 20 GB"), Last<double>("short", LogStoreSensors.FreeDiskName));
            Assert.Equal(1.5, Last<double>("short", LogStoreSensors.StoredName).Value);
            Assert.Equal((false, SensorStatus.Error), Pair(Last<bool>("short", LogStoreSensors.AvailableName)));
            Assert.Contains("read-only", Last<bool>("short", LogStoreSensors.AvailableName).Comment);
        }


        private static LogStoreResult<LogStoreHealth> Healthy() => LogStoreResult<LogStoreHealth>.Ok(Fast);

        private static LogStoreResult<LogStoreDropCounters> Metrics(LogStoreDropCounters counters) => LogStoreResult<LogStoreDropCounters>.Ok(counters);

        private static LogStoreDropCounters Counters(long tooSmall, long tooLong = 0) =>
            new(new SortedDictionary<string, long>(StringComparer.Ordinal) { ["debug"] = 0, ["too_small_timestamp"] = tooSmall }, tooLong, true);

        private static (T, SensorStatus) Pair<T>((T Value, SensorStatus Status, string Comment) value) => (value.Value, value.Status);

        private List<(T Value, SensorStatus Status, string Comment)> Values<T>(string storageClass, string name) =>
            _sensors.TryGetValue($"{LogStoreSensors.NodeName}/{storageClass}/{name}", out var sensor) ? ((Recording<T>)sensor).Values : [];

        private (T Value, SensorStatus Status, string Comment) Last<T>(string storageClass, string name) => Values<T>(storageClass, name)[^1];

        private IInstantValueSensor<T> Register<T>(string path, InstantSensorOptions options)
        {
            Assert.False(_sensors.ContainsKey(path), $"{path} was created twice");

            var sensor = new Recording<T>();
            _sensors[path] = sensor;
            _options[path] = options;
            return sensor;
        }


        private sealed class Recording<T> : IInstantValueSensor<T>
        {
            public List<(T Value, SensorStatus Status, string Comment)> Values { get; } = [];

            public void AddValue(T value) => Values.Add((value, SensorStatus.Ok, string.Empty));

            public void AddValue(T value, string comment = "") => Values.Add((value, SensorStatus.Ok, comment));

            public void AddValue(T value, SensorStatus status = SensorStatus.Ok, string comment = "") => Values.Add((value, status, comment));
        }
    }
}
