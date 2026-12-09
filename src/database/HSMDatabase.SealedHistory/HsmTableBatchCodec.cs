using System;
using ColPack.Batches;

namespace HSMDatabase.SealedHistory
{
    /// <summary>
    /// The table batch codec as HSM stores it (#1850, ADR-0021 points 9 and 11, ADR-0027): ColPack's
    /// <see cref="TableBatchCodec"/> held to batch format 1, the only format HSM writes and reads. ColPack also has
    /// format 2 (string columns, larger batches); HSM never chooses it by a default of the package, and refuses a stored
    /// batch of any other version exactly as before the codec moved to ColPack: <see cref="TableBatchFormatError.UnknownVersion"/>
    /// before anything else of the header is read. Pure functions, safe to call concurrently.
    /// </summary>
    public static class HsmTableBatchCodec
    {
        /// <summary>The format version HSM writes and reads; another one is refused.</summary>
        public const byte FormatVersion = TableBatchCodec.FormatVersion1;

        /// <summary>The largest number of rows in one batch of <see cref="FormatVersion"/>.</summary>
        public const int MaxRows = TableBatchCodec.MaxRows;

        /// <summary>The largest number of columns in one batch of <see cref="FormatVersion"/>.</summary>
        public const int MaxColumns = TableBatchCodec.MaxColumns;

        /// <summary>
        /// Encodes one batch in <see cref="FormatVersion"/>. Throws <see cref="ArgumentException"/> for a batch that
        /// format refuses (a string column among them), as the codec does.
        /// </summary>
        public static byte[] Encode(TableBatch batch, TableBatchEncodeStats stats = null) =>
            TableBatchCodec.Encode(batch, FormatVersion, stats);

        /// <summary>Reads and verifies the header of a stored batch of <see cref="FormatVersion"/>.</summary>
        public static TableBatchHeader ReadHeader(ReadOnlySpan<byte> batch)
        {
            RefuseOtherVersions(batch);
            return TableBatchCodec.ReadHeader(batch);
        }

        /// <summary>
        /// Decodes a stored batch of <see cref="FormatVersion"/> into its rows. Throws <see cref="TableBatchFormatException"/>
        /// for bytes that are not such a batch; never returns a partial result.
        /// </summary>
        public static TableBatch Decode(ReadOnlySpan<byte> batch)
        {
            RefuseOtherVersions(batch);
            return TableBatchCodec.Decode(batch);
        }

        // The checks of the header in front of the version byte (magic, length) stay the codec's; this only adds that a
        // batch of a version the codec knows but HSM does not use is refused as unknown, as HSM's own codec did.
        private static void RefuseOtherVersions(ReadOnlySpan<byte> batch)
        {
            if (batch.Length >= 3 && batch[0] == (byte)'H' && batch[1] == (byte)'T' && batch[2] != FormatVersion)
                throw new TableBatchFormatException(TableBatchFormatError.UnknownVersion,
                    $"format version {batch[2]} is not supported (this build reads {FormatVersion})");
        }
    }
}
