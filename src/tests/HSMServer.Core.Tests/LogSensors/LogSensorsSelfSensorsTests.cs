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
using HSMServer.Core.Cache;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.LogStore;
using Moq;
using Xunit;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>
    /// The self-monitoring of the sensors from logs (#2041) under Log store/Sensors from logs: the service ticks the scheduler
    /// and posts its counters; the lag is an Error above 30 minutes, skipped windows and values not posted above 0, each with
    /// an alert; the failed queries name the classes and tenants that fail.
    /// </summary>
    public sealed class LogSensorsSelfSensorsTests
    {
        private readonly Dictionary<string, object> _sensors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, InstantSensorOptions> _options = new(StringComparer.Ordinal);
        private readonly Mock<IDataCollector> _collector = new(MockBehavior.Strict);
        private readonly LogSensorsSelfSensors _node;


        public LogSensorsSelfSensorsTests()
        {
            _collector.Setup(c => c.CreateIntSensor(It.IsAny<string>(), It.IsAny<InstantSensorOptions>()))
                      .Returns((string path, InstantSensorOptions options) => Register<int>(path, options));
            _collector.Setup(c => c.CreateTimeSensor(It.IsAny<string>(), It.IsAny<InstantSensorOptions>()))
                      .Returns((string path, InstantSensorOptions options) => Register<TimeSpan>(path, options));

            _node = new LogSensorsSelfSensors(_collector.Object);
        }


        [Fact]
        public void TheCounters_ArePosted_WithErrorsWhereValuesAreLostOrLate()
        {
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.FromMinutes(3)), []);

            Assert.Equal((TimeSpan.FromMinutes(3), SensorStatus.Ok), Pair(Last<TimeSpan>(LogSensorsSelfSensors.LagName)));
            Assert.Equal((0, SensorStatus.Ok), Pair(Last<int>(LogSensorsSelfSensors.SkippedWindowsName)));
            Assert.Equal((0, SensorStatus.Ok), Pair(Last<int>(LogSensorsSelfSensors.ValuesNotPostedName)));

            _node.Post(new LogSensorCounters(2, 5, 7, TimeSpan.FromMinutes(31)), []);

            Assert.Equal((TimeSpan.FromMinutes(31), SensorStatus.Error), Pair(Last<TimeSpan>(LogSensorsSelfSensors.LagName)));
            Assert.Equal((2, SensorStatus.Ok), Pair(Last<int>(LogSensorsSelfSensors.FailedQueriesName)));
            Assert.Equal((5, SensorStatus.Error), Pair(Last<int>(LogSensorsSelfSensors.SkippedWindowsName)));
            Assert.Equal((7, SensorStatus.Error), Pair(Last<int>(LogSensorsSelfSensors.ValuesNotPostedName)));
        }

        [Fact]
        public void StreamsForgottenAtTheStateLimit_AreAnErrorOfValuesNotPosted_WithTheirCount()
        {
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.Zero, StreamsForgotten: 12), []);

            var value = Last<int>(LogSensorsSelfSensors.ValuesNotPostedName);
            Assert.Equal((0, SensorStatus.Error), Pair(value));
            Assert.StartsWith("12 streams or postings were forgotten: the state row reached its size limit", value.Comment);
        }

        [Fact]
        public void ValuesForBlockedSensors_KeepValuesNotPostedOk_AndAreNamedInItsComment()
        {
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.Zero, ValuesBlocked: 4), []);

            var value = Last<int>(LogSensorsSelfSensors.ValuesNotPostedName);
            Assert.Equal((0, SensorStatus.Ok), Pair(value));
            Assert.StartsWith("4 values went to sensors a user blocked", value.Comment);
        }

        [Fact]
        public void AStateRowOverItsLimitWithLiveCursorsOnly_IsAnErrorOfValuesNotPosted()
        {
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.Zero, StateOverLimit: 1), []);

            var value = Last<int>(LogSensorsSelfSensors.ValuesNotPostedName);
            Assert.Equal((0, SensorStatus.Error), Pair(value));
            Assert.StartsWith("the state row is over its size limit with only the cursors of live jobs left", value.Comment);
        }

        [Fact]
        public void TheSensors_AreCreatedOnce_UnderTheLogStoreNode_WithAlertsWhereValuesAreLostOrLate()
        {
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.Zero), []);
            _node.Post(new LogSensorCounters(0, 0, 0, TimeSpan.Zero), []);

            Assert.Equal(
                ["Log store/Sensors from logs/Failed queries", "Log store/Sensors from logs/Lag", "Log store/Sensors from logs/Skipped windows",
                 "Log store/Sensors from logs/Values not posted"],
                _sensors.Keys.Order(StringComparer.Ordinal));

            Assert.Single(_options[Path(LogSensorsSelfSensors.LagName)].Alerts);
            Assert.Single(_options[Path(LogSensorsSelfSensors.SkippedWindowsName)].Alerts);
            Assert.Single(_options[Path(LogSensorsSelfSensors.ValuesNotPostedName)].Alerts);
            Assert.Empty(_options[Path(LogSensorsSelfSensors.FailedQueriesName)].Alerts);
            Assert.All(_options.Values, o => Assert.Equal(TimeSpan.MaxValue, o.TTL));
        }

        [Fact]
        public void FailedQueries_NameTheClassesAndTenantsThatFail()
        {
            var targets = new[]
            {
                new LogSensorTargetStatus("standard", "0:0", null, "Unreachable: connection refused", DateTime.UtcNow),
                new LogSensorTargetStatus("long", "0:0", DateTime.UtcNow, null, null),
                new LogSensorTargetStatus("long", "7:2", null, "Timeout: " + new string('x', 1000), DateTime.UtcNow),
            };

            _node.Post(new LogSensorCounters(2, 0, 0, TimeSpan.Zero), targets);

            var comment = Last<int>(LogSensorsSelfSensors.FailedQueriesName).Comment;
            Assert.StartsWith("standard 0:0: Unreachable: connection refused; long 7:2: Timeout: xxx", comment);
            Assert.DoesNotContain("long 0:0", comment);
            Assert.True(comment.Length < 400, comment);
        }

        [Fact]
        public async Task TheService_TicksTheScheduler_ThenPostsWhatItCounted()
        {
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(), It.IsAny<TimeSpan>(),
                      It.IsAny<CancellationToken>()))
                  .ReturnsAsync(LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "connection refused"));
            var values = new Mock<IServerSensorValues>();
            values.Setup(v => v.AddServerValuesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<ServerSensorValue>>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new Dictionary<string, string>());

            var scheduler = new LogSensorScheduler(Store(), client.Object, null, () => Inputs([Product(Guid.NewGuid(), "gw")]), values.Object, null);

            await new LogSensorsService(scheduler, _node).RunAsync();

            Assert.Equal(1, Last<int>(LogSensorsSelfSensors.FailedQueriesName).Value);
            Assert.Contains("standard 0:0: Unreachable", Last<int>(LogSensorsSelfSensors.FailedQueriesName).Comment);
        }

        [Fact]
        public async Task TheService_WithTheStoreOff_PostsZeros()
        {
            var scheduler = new LogSensorScheduler(LogStoreOptions.Off, null, null, () => LogSensorInputs.Empty, Mock.Of<IServerSensorValues>(), null);

            await new LogSensorsService(scheduler, _node).RunAsync();

            Assert.Equal((0, SensorStatus.Ok), Pair(Last<int>(LogSensorsSelfSensors.FailedQueriesName)));
            Assert.Equal((TimeSpan.Zero, SensorStatus.Ok), Pair(Last<TimeSpan>(LogSensorsSelfSensors.LagName)));
        }


        private static string Path(string name) => $"{LogSensorsSelfSensors.NodeName}/{name}";

        private static (T, SensorStatus) Pair<T>((T Value, SensorStatus Status, string Comment) value) => (value.Value, value.Status);

        private (T Value, SensorStatus Status, string Comment) Last<T>(string name) => ((Recording<T>)_sensors[Path(name)]).Values[^1];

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
