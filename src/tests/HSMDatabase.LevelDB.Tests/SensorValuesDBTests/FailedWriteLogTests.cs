using HSMCommon.Model;
using HSMDatabase.AccessManager;
using HSMDatabase.LevelDB.DatabaseImplementations;
using HSMDatabase.LevelDB.Tests.SealedWeekTests;
using LevelDB;
using NLog;
using NLog.Config;
using NLog.Targets;
using Xunit;

namespace HSMDatabase.LevelDB.Tests.SensorValuesDBTests;

// #2010: the line a failed write of a sensor value leaves names the sensor and the time. The key is binary (a Guid and
// the ticks) and used to be printed as UTF-8 text: unreadable characters, which also made grep take the whole log for a
// binary file, and no word about which value was not written. A failed native write is stood for by an exception the
// test throws in the guard (as in LevelDbWriteGuardTests); the roll that closes the log is made to fail, so every
// write after it is refused.
public sealed class FailedWriteLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"hsm-2010-{Guid.NewGuid():N}");

    private static readonly Guid Sensor = Guid.Parse("0f8ade2e-6c1b-4a5e-9d3c-7b2e1f0a9c11");
    private static readonly DateTime Time = new(2026, 12, 2, 10, 34, 1, DateTimeKind.Utc);
    private static readonly byte[] Value = [1, 2, 3, 4, 5, 6, 7, 8];


    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }


    [Fact]
    public void A_failed_write_of_a_value_names_the_sensor_and_its_time()
    {
        using var log = new LogCapture(Sensor.ToString("D"));

        using (var rows = new SensorValuesDatabaseWorker(Path.Combine(_root, "rows"), 0, long.MaxValue))
        {
            rows.PutSensorValue(Key(Time), Value);

            RefuseWrites(rows.RowDatabase);

            rows.PutSensorValue(Key(Time), Value); // the write that fails
            rows.PutSensorValue(Key(Time.AddSeconds(1)), Value); // refused from then on
        }

        AssertReadable(log.Lines, Time, Time.AddSeconds(1));
    }


    // The sealed week writes its new rows into an overlay database, with the same line.
    [Fact]
    public void A_failed_write_into_a_sealed_weeks_overlay_names_the_sensor_and_its_time()
    {
        var inWeek = new DateTime(WeekPair.WeekFrom, DateTimeKind.Utc).AddDays(3);

        var stored = TestValues.Bytes(SensorType.Integer, inWeek.Ticks, new Random(7));
        using var pair = WeekPair.Create([(Key(inWeek), stored)]);
        using var log = new LogCapture(Sensor.ToString("D"));

        RefuseWrites(pair.SealedStore.RowDatabase);

        pair.Sealed.PutSensorValue(Key(inWeek), Value);
        pair.Sealed.PutSensorValue(Key(inWeek.AddSeconds(1)), Value);

        AssertReadable(log.Lines, inWeek, inWeek.AddSeconds(1));
    }


    private static byte[] Key(DateTime time) => new DbKey(Sensor, time).ToBytes();

    private static void RefuseWrites(LevelDBDatabaseAdapter database)
    {
        database.Writes.BeforeRecovery = () => throw new IOException("no new log in this test");
        database.Writes.BeforeWrite = () =>
        {
            database.Writes.BeforeWrite = null;
            throw new LevelDBException("IO error: 000003.log: No space left on device (injected by the test)");
        };
    }

    // One line per failed write, each readable: the sensor and its time, and no character of the binary key.
    private static void AssertReadable(List<string> lines, params DateTime[] times)
    {
        Assert.Equal(times.Length, lines.Count);

        foreach (var (line, time) in lines.Zip(times))
        {
            Assert.StartsWith("Failed to write data for ", line);
            Assert.Contains($"sensor {Sensor:D} at {time:O}", line);
            Assert.DoesNotContain("\uFFFD", line);
            Assert.DoesNotContain(line, char.IsControl);
        }
    }


    // The lines of the databases' logger that name a text, from Warn up. The rule goes into the process-wide NLog
    // configuration, which the test classes that run in parallel change through this class only, under one lock.
    private sealed class LogCapture : IDisposable
    {
        private const string LoggerName = "HSMDatabase.LevelDB.DatabaseImplementations.*";

        private static readonly object ConfigurationGate = new();

        private readonly string _contains;
        private readonly MemoryTarget _memory = new() { Layout = "${message}" };
        private readonly LoggingRule _rule;
        private readonly LoggingConfiguration _config;


        public LogCapture(string contains)
        {
            _contains = contains;

            lock (ConfigurationGate)
            {
                _config = LogManager.Configuration ?? new LoggingConfiguration();
                _rule = new LoggingRule(LoggerName, LogLevel.Warn, _memory);
                _config.LoggingRules.Add(_rule);

                if (LogManager.Configuration is null)
                    LogManager.Configuration = _config;
                else
                    LogManager.ReconfigExistingLoggers();
            }
        }

        public List<string> Lines => _memory.Logs.Where(line => line.Contains(_contains)).ToList();

        public void Dispose()
        {
            lock (ConfigurationGate)
            {
                _config.LoggingRules.Remove(_rule);
                LogManager.ReconfigExistingLoggers();
            }
        }
    }
}
