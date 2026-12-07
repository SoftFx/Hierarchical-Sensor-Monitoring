using ColPack.Format;
using HSMCommon.Model;
using MemoryPack;
using Xunit;

namespace HSMDatabase.SealedHistory.Tests
{
    /// <summary>
    /// What the sealed chunk format assumes of MemoryPack, the serializer of the values it seals: the column coders
    /// themselves are ColPack's and tested there (ADR-0027).
    /// </summary>
    public class MemoryPackRawBitsTests
    {
        /// <summary>The DateTime rule of the format rests on how MemoryPack persists a DateTime: its raw 64 bits.</summary>
        [Fact]
        public void MemoryPack_persists_the_raw_DateTime_bits_including_kind()
        {
            foreach (var kind in Enumerable.Range(0, 4))
            {
                var dt = RawBits.ToDateTime(638_000_000_000_000_000, kind);
                var bytes = MemoryPackSerializer.Serialize(dt);

                Assert.Equal(8, bytes.Length);
                Assert.Equal((ulong)638_000_000_000_000_000 | ((ulong)kind << 62), BitConverter.ToUInt64(bytes));
                Assert.Equal(kind, RawBits.KindBits(MemoryPackSerializer.Deserialize<DateTime>(bytes)));
            }
        }

        /// <summary>The Time property normalises to UTC, so a persisted value always has a UTC Time.</summary>
        [Fact]
        public void Value_Time_is_always_utc_after_a_MemoryPack_round_trip()
        {
            var value = new DoubleValue { Value = 1 };
            value.Time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var back = MemoryPackSerializer.Deserialize<BaseValue>(MemoryPackSerializer.Serialize<BaseValue>(value));

            Assert.Equal(DateTimeKind.Utc, back.Time.Kind);
            Assert.Equal(1, RawBits.KindBits(back.Time));
        }
    }
}
