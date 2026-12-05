using ColPack.Format;

namespace HSMDatabase.SealedHistory.Tests
{
    /// <summary>
    /// The string column modes of the stored format, as the first byte of a column that ColPack's
    /// <see cref="StringColumn"/> writes (its mode constants and choice are internal to the package).
    /// </summary>
    internal static class StringColumnModes
    {
        public const byte Constant = 0;
        public const byte Dictionary = 1;
        public const byte Template = 2;

        /// <summary>The mode the encoder writes for <paramref name="column"/>.</summary>
        public static byte Of(string[] column)
        {
            var sink = new ByteSink(column.Length * 4);
            StringColumn.Write(sink, column);
            return sink.Written[0];
        }
    }
}
