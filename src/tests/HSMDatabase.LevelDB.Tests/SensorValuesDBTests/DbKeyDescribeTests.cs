using HSMDatabase.AccessManager;
using Xunit;

namespace HSMDatabase.LevelDB.Tests.SensorValuesDBTests;

// #2010: the key as a log line needs it. Binary (a Guid and the ticks) printed as text, it was a row of unreadable
// characters.
public class DbKeyDescribeTests
{
    private static readonly Guid Sensor = Guid.Parse("0f8ade2e-6c1b-4a5e-9d3c-7b2e1f0a9c11");
    private static readonly DateTime Time = new(2026, 12, 2, 10, 34, 1, DateTimeKind.Utc);


    [Fact]
    public void A_value_key_is_the_sensor_and_its_time() =>
        Assert.Equal($"sensor {Sensor:D} at {Time:O}", DbKey.Describe(new DbKey(Sensor, Time).ToBytes()));

    [Fact]
    public void A_sensors_prefix_is_the_sensor() =>
        Assert.Equal($"sensor {Sensor:D}", DbKey.Describe(new DbKey(Sensor, Time).ToPrefixBytes()));

    [Fact]
    public void A_key_of_another_shape_is_hex() =>
        Assert.Equal("0102FF", DbKey.Describe(new byte[] { 1, 2, 255 }));

    [Fact]
    public void A_time_out_of_range_is_shown_in_hex_not_thrown_on()
    {
        var key = new DbKey(Sensor, long.MaxValue).ToBytes();

        Assert.Equal(Convert.ToHexString(key), DbKey.Describe(key));
    }
}
