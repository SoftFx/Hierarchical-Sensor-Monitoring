using ColPack.Batches;
using Xunit;
using static HSMDatabase.SealedHistory.Tests.TableBatchKit;

namespace HSMDatabase.SealedHistory.Tests
{
    /// <summary>
    /// HSM holds ColPack's table batch codec to format 1 (ADR-0027): it writes format 1 whatever the package's default,
    /// refuses a string column as format 1 does, and refuses a stored batch of another version as unknown, as its own
    /// codec did before the move.
    /// </summary>
    public class HsmTableBatchCodecTests
    {
        private static TableBatch Rows() =>
            Batch(TableBatchColumn.Time([Start, Start + 1, Start + 2]), TableBatchColumn.Double([1.5, 2.5, 3.5]), TableBatchColumn.Int64([1, 2, 3]));

        [Fact]
        public void Encode_writes_format_1_and_the_rows_decode_back()
        {
            var bytes = HsmTableBatchCodec.Encode(Rows());

            Assert.Equal(1, HsmTableBatchCodec.FormatVersion);
            Assert.Equal(HsmTableBatchCodec.FormatVersion, bytes[2]);
            Assert.Equal(HsmTableBatchCodec.FormatVersion, HsmTableBatchCodec.ReadHeader(bytes).FormatVersion);
            AssertSame(Rows(), HsmTableBatchCodec.Decode(bytes));
        }

        [Fact]
        public void A_string_column_is_refused_by_the_encoder()
        {
            var batch = Batch(TableBatchColumn.Time([Start]), TableBatchColumn.String(["a"]));

            Assert.Throws<ArgumentException>(() => HsmTableBatchCodec.Encode(batch));
        }

        [Fact]
        public void A_valid_batch_of_format_2_is_refused_as_an_unknown_version()
        {
            var bytes = TableBatchCodec.Encode(Rows(), TableBatchCodec.FormatVersion2);
            Assert.Equal(TableBatchCodec.FormatVersion2, TableBatchCodec.ReadHeader(bytes).FormatVersion);

            Assert.Equal(TableBatchFormatError.UnknownVersion, Assert.Throws<TableBatchFormatException>(() => HsmTableBatchCodec.Decode(bytes)).Error);
            Assert.Equal(TableBatchFormatError.UnknownVersion, Assert.Throws<TableBatchFormatException>(() => HsmTableBatchCodec.ReadHeader(bytes)).Error);
        }

        [Theory]
        [InlineData(new byte[] { (byte)'H' }, TableBatchFormatError.Truncated)]
        [InlineData(new byte[] { (byte)'H', (byte)'T' }, TableBatchFormatError.Truncated)]
        [InlineData(new byte[] { (byte)'X', (byte)'T', 1 }, TableBatchFormatError.NotABatch)]
        [InlineData(new byte[] { (byte)'H', (byte)'T', 0 }, TableBatchFormatError.UnknownVersion)]
        [InlineData(new byte[] { (byte)'H', (byte)'T', 3 }, TableBatchFormatError.UnknownVersion)]
        [InlineData(new byte[] { (byte)'H', (byte)'T', 1 }, TableBatchFormatError.Truncated)]
        public void The_header_is_refused_in_the_order_of_HSMs_own_codec(byte[] bytes, TableBatchFormatError error)
        {
            Assert.Equal(error, Assert.Throws<TableBatchFormatException>(() => HsmTableBatchCodec.Decode(bytes)).Error);
        }
    }
}
