using System.Globalization;
using System.Text;
using ColPack.Format;
using HSMCommon.Model;
using HSMDatabase.SealedHistory.Format;
using Xunit;
using Xunit.Abstractions;

namespace HSMDatabase.SealedHistory.Tests
{
    /// <summary>
    /// String columns in template mode (numeric slots) inside sealed chunks: what the chunk codec accepts it returns, and
    /// damaged template payloads fail cleanly. The template coder itself (restoration, tokenizing, limits, mode choice)
    /// is ColPack's and tested there (ADR-0027).
    /// </summary>
    public class StringTemplateTests(ITestOutputHelper output)
    {
        // The varint integer stream of the stored format (ColPack's IntColumn).
        private const byte IntModeVarint = 1;
        private const byte IntOrderRaw = 0;

        // The longest string the template coder splits into slots; a longer one is one literal segment (ColPack's
        // StringTemplate.MaxStringChars, internal there).
        private const int MaxStringChars = 65_536;

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>
        /// The encoder's contract for strings, stated directly: String sensors and comments built from templates and
        /// numeric shapes; every chunk decodes and every row matches its source, null and empty included.
        /// </summary>
        [Fact]
        public void Whatever_Encode_accepts_Decode_returns_for_template_strings()
        {
            int seed = Seed(18023);
            var random = new Random(seed);
            int templateColumns = 0, dictionaryColumns = 0, constantColumns = 0;

            for (int run = 0; run < 1500; run++)
            {
                int n = random.Next(4) == 0 ? random.Next(1, 10) : random.Next(10, 700);
                var values = StringShapes.Column(random, n);
                var comments = random.Next(3) == 0 ? new string[n] : StringShapes.Column(random, n);
                bool stringSensor = random.Next(4) != 0;

                var rows = new List<HistoryRow>(n);
                for (int i = 0; i < n; i++)
                {
                    BaseValue value = stringSensor
                        ? new StringValue { Value = values[i], Comment = comments[i] }
                        : new IntegerValue { Value = i, Comment = comments[i] };
                    rows.Add(RoundTripTests.Row(i, value));
                }

                foreach (var column in stringSensor ? [values, comments] : new[] { comments })
                {
                    switch (StringColumnModes.Of(column))
                    {
                        case StringColumnModes.Template: templateColumns++; break;
                        case StringColumnModes.Dictionary: dictionaryColumns++; break;
                        default: constantColumns++; break;
                    }
                }

                int limit = random.Next(3) switch { 0 => 8, 1 => 64, _ => ChunkCodec.MaxRowsPerChunk };
                var result = ChunkCodec.Encode(rows, limit);
                Assert.True(result.IsSuccess, $"seed {seed}, run {run}: {result.Refusal}");

                var decoded = result.Chunks.SelectMany(c => ChunkCodec.Decode(c, ChunkCodec.MaxRowsPerChunk)).ToList();
                Assert.Equal(n, decoded.Count);
                for (int i = 0; i < n; i++)
                {
                    Assert.True(RowFidelity.FindDifference(rows[i], decoded[i]) is null, $"seed {seed}, run {run}, row {i}");
                    Assert.Equal(comments[i], decoded[i].Value.Comment);
                    if (stringSensor)
                        Assert.Equal(values[i], ((StringValue)decoded[i].Value).Value);
                }
            }

            output.WriteLine($"seed {seed}: template columns {templateColumns}, dictionary {dictionaryColumns}, constant {constantColumns}");
            Assert.True(templateColumns > 500 && dictionaryColumns > 200 && constantColumns > 50,
                $"seed {seed}: template {templateColumns}, dictionary {dictionaryColumns}, constant {constantColumns}");
        }

        /// <summary>
        /// A string longer than 65,536 characters, with digits in it, among rows with slots: the encoder keeps the
        /// template mode and stores the long string as one literal segment (a zero-slot template). End to end, for a
        /// String value column and for a Comment column.
        /// </summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_string_above_the_length_limit_rides_along_as_a_literal_template(bool stringSensor)
        {
            var longText = string.Concat(Enumerable.Range(0, 7000).Select(k => $"r{k} ")); // about 48,000 characters
            string[] longStrings =
            [
                longText + longText,                          // above the limit, digits inside
                new string('z', MaxStringChars - 5) + "12.50", // exactly at the limit: slots
                new string('y', MaxStringChars - 4) + "12.50", // one above: literal
            ];
            Assert.True(longStrings[0].Length > MaxStringChars);
            Assert.Equal(MaxStringChars, longStrings[1].Length);
            Assert.Equal(MaxStringChars + 1, longStrings[2].Length);

            var column = Enumerable.Range(0, 300).Select(i => i % 100 == 7 ? longStrings[i / 100] : $"queue {i * 13} load {i % 17}.{i % 10}").ToArray();
            Assert.Equal(StringColumnModes.Template, StringColumnModes.Of(column));

            var rows = column.Select((s, i) => RoundTripTests.Row(i, stringSensor
                ? new StringValue { Value = s, Comment = i % 2 == 0 ? null : "c" }
                : new IntegerValue { Value = i, Comment = s })).ToList();

            var decoded = ChunkCodec.Decode(ChunkCodec.Encode(rows).Chunks.Single());

            for (int i = 0; i < rows.Count; i++)
            {
                Assert.Null(RowFidelity.FindDifference(rows[i], decoded[i]));
                Assert.Equal(column[i], stringSensor ? ((StringValue)decoded[i].Value).Value : decoded[i].Value.Comment);
            }
        }

        [Fact]
        public void Wrong_slot_value_counts_and_trailing_bytes_are_corrupt_in_a_chunk()
        {
            var rows = Enumerable.Range(0, 3).Select(i => RoundTripTests.Row(i, new StringValue { Value = $"v {i * 1000 + 17}" })).ToList();

            byte[] shortColumn = Bytes(s => { s.WriteVarUInt(1); Template(s, "v ", ""); Ints(s, 0, 0, 0); Varints(s, 17, 1017); Ints(s, 0, 0, 0); Ints(s, 0, 0, 0); });
            byte[] longColumn = Bytes(s => { s.WriteVarUInt(1); Template(s, "v ", ""); Ints(s, 0, 0, 0); Varints(s, 17, 1017, 2017, 3017); Ints(s, 0, 0, 0); Ints(s, 0, 0, 0); });
            byte[] good = Bytes(s => { s.WriteVarUInt(1); Template(s, "v ", ""); Ints(s, 0, 0, 0); Varints(s, 17, 1017, 2017); Ints(s, 0, 0, 0); Ints(s, 0, 0, 0); });

            Assert.Equal(rows.Select(r => ((StringValue)r.Value).Value), ChunkCodec.Decode(ChunkWithValueColumn(rows, good)).Select(r => ((StringValue)r.Value).Value));

            foreach (var column in new[] { shortColumn, longColumn, good.Concat(new byte[] { 0 }).ToArray(), good.AsSpan(0, good.Length - 1).ToArray() })
            {
                var ex = Assert.Throws<ChunkFormatException>(() => ChunkCodec.Decode(ChunkWithValueColumn(rows, column)));
                Assert.Equal(ChunkFormatError.Corrupt, ex.Error);
                CorruptionTests.AssertCleanFailure(ex);
            }
        }

        /// <summary>
        /// Payload damage behind a valid checksum, on chunks whose string columns use templates: the parser itself
        /// is exercised. Every decode returns all rows or throws Corrupt, and none allocates beyond the bounds. (A
        /// damaged digit can decode to another valid string: the checksum, not the parser, catches that.)
        /// </summary>
        [Fact]
        public void Fuzzed_template_payloads_fail_cleanly_and_within_the_allocation_bounds()
        {
            int seed = Seed(18026);
            var random = new Random(seed);
            long maxAllocated = 0;
            int decodedFine = 0, corrupt = 0;

            foreach (var rows in TemplateChunks(random, 6))
            {
                var good = ChunkCodec.Encode(rows).Chunks.Single();
                var payload = ChunkCodec.ExtractPayload(good);
                var header = ChunkCodec.ReadHeader(good);

                for (int iteration = 0; iteration < 1500; iteration++)
                {
                    var damaged = Mutate(payload, random);
                    var chunk = ChunkCodec.Assemble(damaged, header.ValueType, header.RowCount, header.FirstKey, header.LastKey, allowCompression: iteration % 8 == 0);

                    long before = GC.GetAllocatedBytesForCurrentThread();
                    try
                    {
                        var decoded = ChunkCodec.Decode(chunk);
                        Assert.Equal(header.RowCount, decoded.Count);
                        decodedFine++;
                    }
                    catch (ChunkFormatException ex)
                    {
                        CorruptionTests.AssertCleanFailure(ex);
                        corrupt++;
                    }
                    maxAllocated = Math.Max(maxAllocated, GC.GetAllocatedBytesForCurrentThread() - before);
                }
            }

            output.WriteLine($"seed {seed}: decoded {decodedFine}, corrupt {corrupt}, largest allocation of one decode {maxAllocated:N0} B");
            Assert.True(maxAllocated < 32L * 1024 * 1024, $"seed {seed}: one decode allocated {maxAllocated:N0} B");
            Assert.True(corrupt > 1000, $"seed {seed}: only {corrupt} corrupt");
        }

        [Fact]
        public void Every_bit_flip_and_truncation_of_a_template_chunk_is_detected()
        {
            var rows = TemplateChunks(new Random(18027), 1).Single();
            var chunk = ChunkCodec.Encode(rows).Chunks.Single();
            Assert.Equal(StringColumnModes.Template, StringColumnModes.Of(rows.Select(r => ((StringValue)r.Value).Value).ToArray()));

            for (int bit = 0; bit < chunk.Length * 8; bit++)
            {
                var damaged = (byte[])chunk.Clone();
                damaged[bit / 8] ^= (byte)(1 << (bit % 8));
                CorruptionTests.AssertCleanFailure(Assert.Throws<ChunkFormatException>(() => ChunkCodec.Decode(damaged)));
            }

            for (int length = 0; length < chunk.Length; length++)
                Assert.Equal(ChunkFormatError.Truncated, Assert.Throws<ChunkFormatException>(() => ChunkCodec.Decode(chunk.AsSpan(0, length))).Error);
        }

        [Fact]
        public void Bit_flips_with_the_checksum_recomputed_never_crash_the_template_parser()
        {
            int seed = Seed(18028);
            var random = new Random(seed);
            var rows = TemplateChunks(random, 1).Single();
            var payload = ChunkCodec.ExtractPayload(ChunkCodec.Encode(rows).Chunks.Single());
            int changed = 0;

            for (int bit = 0; bit < payload.Length * 8; bit += 3)
            {
                var damaged = (byte[])payload.Clone();
                damaged[bit / 8] ^= (byte)(1 << (bit % 8));
                var chunk = ChunkCodec.Assemble(damaged, SensorType.String, rows.Count, rows[0].Key, rows[^1].Key, allowCompression: false);

                try
                {
                    var decoded = ChunkCodec.Decode(chunk);
                    Assert.Equal(rows.Count, decoded.Count);
                    if (Enumerable.Range(0, rows.Count).Any(i => RowFidelity.FindDifference(rows[i], decoded[i]) is not null))
                        changed++;
                }
                catch (ChunkFormatException ex)
                {
                    CorruptionTests.AssertCleanFailure(ex);
                }
            }

            output.WriteLine($"seed {seed}: {changed} flips decoded to different rows (the checksum is what catches those)");
        }


        // ------------------------------------------------------------------ helpers

        private int Seed(int fallback)
        {
            int seed = int.TryParse(Environment.GetEnvironmentVariable("HSM_STRING_TEST_SEED"), out var s) ? s : fallback;
            output.WriteLine($"seed {seed} (set HSM_STRING_TEST_SEED to replay another)");
            return seed;
        }

        private static IEnumerable<List<HistoryRow>> TemplateChunks(Random random, int count)
        {
            for (int c = 0; c < count; c++)
            {
                List<HistoryRow> rows;
                string[] values;
                do
                {
                    int n = random.Next(100, 400);
                    values = Enumerable.Range(0, n).Select(i => random.Next(5) == 0 ? StringShapes.Random(random) : string.Create(CultureInfo.InvariantCulture,
                        $"queue {random.Next(500)} load {random.Next(10_000) / 100.0:F2} at {i % 24:D2}:{random.Next(60):D2}")).ToArray();
                    var comments = Enumerable.Range(0, n).Select(i => i % 3 == 0 ? null : $"restart {i} after -{random.Next(100)}.{random.Next(10)} s").ToArray();
                    rows = Enumerable.Range(0, n).Select(i => RoundTripTests.Row(i, new StringValue { Value = values[i], Comment = comments[i] })).ToList();
                }
                while (StringColumnModes.Of(values) != StringColumnModes.Template);

                yield return rows;
            }
        }

        private static byte[] ChunkWithValueColumn(List<HistoryRow> rows, byte[] column)
        {
            var full = new ByteSink();
            PayloadWriter.Write(full, rows, 0, rows.Count, SensorType.String);
            var valueOnly = new ByteSink();
            StringColumn.Write(valueOnly, rows.Select(r => ((StringValue)r.Value).Value).ToArray());

            var payload = full.Written.ToArray();
            Assert.True(payload.AsSpan(payload.Length - valueOnly.Length).SequenceEqual(valueOnly.Written), "the String value column is not the last column");

            byte[] spliced = [.. payload.AsSpan(0, payload.Length - valueOnly.Length), .. column];
            return ChunkCodec.Assemble(spliced, SensorType.String, rows.Count, rows[0].Key, rows[^1].Key);
        }

        private static byte[] Bytes(Action<ByteSink> body)
        {
            var sink = new ByteSink();
            sink.WriteByte(StringColumnModes.Template);
            body(sink);
            return sink.Written.ToArray();
        }

        private static void Template(ByteSink sink, params string[] segments)
        {
            sink.WriteVarUInt((ulong)segments.Length);
            foreach (var segment in segments)
            {
                var bytes = StrictUtf8.GetBytes(segment);
                sink.WriteVarUInt((ulong)bytes.Length);
                sink.WriteBytes(bytes);
            }
        }

        private static void Ints(ByteSink sink, params long[] values) => IntColumn.Write(sink, values);

        /// <summary>An integer column in varint mode, raw order, whatever its values: its count is implicit.</summary>
        private static void Varints(ByteSink sink, params long[] values)
        {
            sink.WriteByte(IntModeVarint);
            sink.WriteByte(IntOrderRaw);
            foreach (var v in values)
                sink.WriteVarInt(v);
        }

        private static byte[] Mutate(byte[] payload, Random random)
        {
            var bytes = new List<byte>(payload);
            int edits = random.Next(1, 4);

            for (int e = 0; e < edits && bytes.Count > 1; e++)
            {
                switch (random.Next(5))
                {
                    case 0: bytes[random.Next(bytes.Count)] ^= (byte)(1 << random.Next(8)); break;
                    case 1: bytes[random.Next(bytes.Count)] = (byte)random.Next(256); break;
                    case 2: bytes.RemoveAt(random.Next(bytes.Count)); break;
                    case 3: bytes.Insert(random.Next(bytes.Count + 1), (byte)random.Next(256)); break;
                    default: bytes[random.Next(bytes.Count)] = 0xFF; break;
                }
            }

            return bytes.ToArray();
        }
    }
}
