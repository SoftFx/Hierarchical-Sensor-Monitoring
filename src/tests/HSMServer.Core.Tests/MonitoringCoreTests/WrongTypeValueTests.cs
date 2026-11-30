using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMCommon.Model;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.TreeValuesCacheTests.Fixture;
using Xunit;

namespace HSMServer.Core.Tests.MonitoringCoreTests
{
    // #1991: a value whose type is another than the type of the sensor at its path is refused, and it shows. The
    // single add is an error that names both types, a batch has the path in its response, the server's log says it
    // and the sensor is left as it was. Before, all of that was answered 200: nothing in the log, the sensor in
    // Error ("received value type is not DoubleValue") and a notification, until its next value of its own type.
    public class WrongTypeValueTests : MonitoringCoreTestsBase<TemplateConcurrencyFixture>
    {
        private readonly TemplateConcurrencyFixture _fixture;


        public WrongTypeValueTests(TemplateConcurrencyFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _fixture = fixture;
        }


        [Fact]
        public async Task A_single_value_of_another_type_is_an_error_that_names_both_types()
        {
            var path = "wrongType/single";
            Assert.True((await _valuesCache.AddSensorValueAsync(_fixture.AccessKeyAId, _fixture.ProductAId, Int(path, DateTime.UtcNow.AddMinutes(-2), 3))).IsOk);
            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, path, out var sensor));

            var result = await _valuesCache.AddSensorValueAsync(_fixture.AccessKeyAId, _fixture.ProductAId, Double(path, DateTime.UtcNow.AddMinutes(-1), 2.5));

            Assert.Equal("sensor \"wrongType/single\" is Integer, a value of type Double is refused", result.Error);
            Assert.Equal(new[] { 3 }, (await RowsAsync(sensor.Id)).Cast<IntegerValue>().Select(v => v.Value));
            Assert.Equal(1, Volatile.Read(ref sensor.WrongTypeValuesRefused));
            Assert.Equal(0, Volatile.Read(ref sensor.RejectedValues));
        }

        [Fact]
        public async Task A_batch_value_of_another_type_is_an_entry_under_its_path_and_the_rest_of_the_batch_is_stored()
        {
            var path = "wrongType/batch";
            var sibling = "wrongType/batchSibling";
            await SendAsync(Double(path, DateTime.UtcNow.AddMinutes(-2), 2.5));

            var response = await _valuesCache.AddSensorValuesAsync(_fixture.AccessKeyAId, _fixture.ProductAId,
                [Int(path, DateTime.UtcNow.AddMinutes(-1), 3), Double(sibling, DateTime.UtcNow, 1.5)]);

            Assert.Equal("sensor \"wrongType/batch\" is Double, a value of type Integer is refused", Assert.Single(response).Value);
            Assert.Equal(path, response.Keys.Single());

            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, path, out var sensor));
            Assert.Equal(new[] { 2.5 }, (await RowsAsync(sensor.Id)).Cast<DoubleValue>().Select(v => v.Value));
            Assert.Equal(1, Volatile.Read(ref sensor.WrongTypeValuesRefused));

            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, sibling, out var stored));
            Assert.Equal(1.5, Assert.IsType<DoubleValue>(stored.LastValue).Value);
        }

        [Fact]
        public async Task A_refused_value_leaves_the_sensor_as_it_was()
        {
            var path = "wrongType/untouched";
            var seedTime = DateTime.UtcNow.AddMinutes(-2);
            await SendAsync(Double(path, seedTime, 2.5, "seed"));
            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, path, out var sensor));

            await _valuesCache.AddSensorValuesAsync(_fixture.AccessKeyAId, _fixture.ProductAId, [Int(path, DateTime.UtcNow.AddMinutes(-1), 3)]);

            Assert.True(sensor.Status.Value.IsOk, sensor.Status.Value.Message);
            Assert.Equal(seedTime, sensor.LastValue.Time);
            Assert.Equal(1, Volatile.Read(ref sensor.WrongTypeValuesRefused));

            // The sensor goes on as before: its next value is stored, and nothing of the refusal is left.
            await SendAsync(Double(path, DateTime.UtcNow, 3.5));

            Assert.Equal(new[] { 2.5, 3.5 }, (await RowsAsync(sensor.Id)).Cast<DoubleValue>().Select(v => v.Value));
            Assert.True(sensor.Status.Value.IsOk, sensor.Status.Value.Message);
            Assert.Equal(1, Volatile.Read(ref sensor.WrongTypeValuesRefused));
        }

        [Fact]
        public async Task A_refused_value_is_warned_of_once_and_then_every_thousandth()
        {
            var path = "wrongType/warned";
            await SendAsync(Double(path, DateTime.UtcNow.AddMinutes(-2), 2.5));
            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, path, out var sensor));

            using var warns = new WarnCapture(path);

            var baseTime = DateTime.UtcNow.AddMinutes(-1);
            await _valuesCache.AddSensorValuesAsync(_fixture.AccessKeyAId, _fixture.ProductAId,
                Enumerable.Range(0, 1000).Select(i => Int(path, baseTime.AddMilliseconds(i), 3)));

            Assert.Equal(1000, Volatile.Read(ref sensor.WrongTypeValuesRefused));

            // A sender that got a type wrong sends it wrong on every cycle: one line per value would flood.
            Assert.Equal(2, warns.Lines.Count);
            Assert.Contains("sensor type Double", warns.Lines[0]);
            Assert.Contains("value type Integer", warns.Lines[0]);
            Assert.Contains("(total 1)", warns.Lines[0]);
            Assert.Contains("(total 1000)", warns.Lines[1]);
        }

        [Fact]
        public async Task A_batch_of_refused_values_of_one_sensor_names_it_once()
        {
            var path = "wrongType/once";
            await SendAsync(Double(path, DateTime.UtcNow.AddMinutes(-2), 2.5));
            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.ProductAId, path, out var sensor));

            using var warns = new WarnCapture(path);

            await _valuesCache.AddSensorValuesAsync(_fixture.AccessKeyAId, _fixture.ProductAId,
                [Int(path, DateTime.UtcNow.AddMinutes(-1), 3), Bool(path, DateTime.UtcNow.AddSeconds(-30)), Int(path, DateTime.UtcNow, 4)]);

            Assert.Equal(3, Volatile.Read(ref sensor.WrongTypeValuesRefused));
            Assert.Single(warns.Lines);
        }


        private async Task SendAsync(params SensorValueBase[] values)
        {
            var response = await _valuesCache.AddSensorValuesAsync(_fixture.AccessKeyAId, _fixture.ProductAId, values);
            Assert.Empty(response);
        }

        private static DoubleSensorValue Double(string path, DateTime time, double value, string comment = null) => new()
        {
            Path = path,
            Time = time,
            Value = value,
            Comment = comment,
            Status = HSMSensorDataObjects.SensorStatus.Ok,
        };

        private static IntSensorValue Int(string path, DateTime time, int value) => new()
        {
            Path = path,
            Time = time,
            Value = value,
            Status = HSMSensorDataObjects.SensorStatus.Ok,
        };

        private static BoolSensorValue Bool(string path, DateTime time) => new()
        {
            Path = path,
            Time = time,
            Value = true,
            Status = HSMSensorDataObjects.SensorStatus.Ok,
        };

        private async Task<List<BaseValue>> RowsAsync(Guid sensorId)
        {
            var values = new List<BaseValue>();

            await foreach (var page in _valuesCache.GetSensorValuesPage(sensorId, DateTime.MinValue, DateTime.MaxValue, MaxHistoryCount))
                values.AddRange(page);

            return values.OrderBy(v => v.Time).ToList();
        }
    }
}
