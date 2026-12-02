using HSMDatabase.AccessManager;
using Xunit;

namespace HSMDatabase.LevelDB.Tests.SensorValuesDBTests;

public class DbKeyTests
{

    [Fact]
    public void CreateKeyTest()
    {
        var guid = Guid.NewGuid();
        var timestamp = DateTime.UtcNow.Ticks;

        DbKey dbKey = new DbKey(guid, timestamp);

        var bytes = dbKey.ToBytes();

        var dbKey1 = DbKey.FromBytes(bytes);

        Assert.Equal(dbKey, dbKey1);
    }


    [Theory]
    [InlineData("01-13-2026 10:10:00", "01-12-2026 00:00:00")]
    [InlineData("01-18-2026 23:59:59", "01-12-2026 00:00:00")]
    public void GetStartOfWeekTest(string actual, string expected)
    {
        var expectedDateTime = DateTime.Parse(expected);
        var actualDateTime = DateTime.Parse(actual);

        var min = DateTimeMethods.GetStartOfWeek(actualDateTime);

        Assert.Equal(expectedDateTime, min);
    }

    [Theory]
    [InlineData("01-13-2026 10:10:00", "01-19-2026 00:00:00")]
    [InlineData("01-18-2026 23:59:59", "01-19-2026 00:00:00")]
    public void GetEndOfWeekTest(string actual, string expected)
    {
        var expectedDateTime = DateTime.Parse(expected);
        var actualDateTime = DateTime.Parse(actual);

        var min = DateTimeMethods.GetEndOfWeek(actualDateTime);

        Assert.Equal(expectedDateTime, min);
    }

}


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