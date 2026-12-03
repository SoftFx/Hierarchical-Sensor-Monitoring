using System;
using System.Buffers.Binary;

namespace HSMDatabase.AccessManager
{
    public readonly record struct DbKey(Guid SensorId, long Timestamp) : IComparable<DbKey>
    {
        public DbKey(Guid guid, DateTime time) : this(guid, time.Ticks)
        { }

        public byte[] ToBytes()
        {
            byte[] buffer = new byte[24];
            SensorId.TryWriteBytes(buffer.AsSpan(0, 16));
            BinaryPrimitives.WriteInt64BigEndian(buffer.AsSpan(16), Timestamp);
            return buffer;
        }

        public byte[] ToPrefixBytes()
        {
            byte[] buffer = new byte[16];
            SensorId.TryWriteBytes(buffer.AsSpan(0, 16));
            return buffer;
        }

        public static DbKey FromBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 24)
                throw new ArgumentException("Key must be at least 24 bytes");

            var guid = new Guid(bytes.Slice(0, 16));
            long timestamp = BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(16));
            return new DbKey(guid, timestamp);
        }

        /// <summary>
        /// The key as a log line needs it: the sensor and the time of the value. A sensor's prefix (the first
        /// 16 bytes) is named by the sensor alone; a key of another shape, or one whose time is out of range,
        /// is shown in hex. The key is binary (a Guid and the ticks), and printed as text it is a row of
        /// unreadable characters that also makes grep take the whole log for a binary file (#2010).
        /// </summary>
        public static string Describe(ReadOnlySpan<byte> key)
        {
            try
            {
                if (key.Length == 16)
                    return $"sensor {new Guid(key):D}";

                if (key.Length == 24)
                {
                    var parsed = FromBytes(key);

                    return $"sensor {parsed.SensorId:D} at {new DateTime(parsed.Timestamp, DateTimeKind.Utc):O}";
                }
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            return Convert.ToHexString(key);
        }

        public int CompareTo(DbKey other)
        {
            int guidCompare = SensorId.CompareTo(other.SensorId);
            if (guidCompare != 0) return guidCompare;

            return Timestamp.CompareTo(other.Timestamp);
        }

        public static bool operator >(DbKey left, DbKey right) => left.CompareTo(right) > 0;
        public static bool operator <(DbKey left, DbKey right) => left.CompareTo(right) < 0;
        public static bool operator >=(DbKey left, DbKey right) => left.CompareTo(right) >= 0;
        public static bool operator <=(DbKey left, DbKey right) => left.CompareTo(right) <= 0;

        public bool GreaterByTimestamp(DbKey other) => Timestamp > other.Timestamp;
        public bool LessByTimestamp(DbKey other) => Timestamp < other.Timestamp;

        public override string ToString() => SensorId + ":" + Timestamp;
    }

}
