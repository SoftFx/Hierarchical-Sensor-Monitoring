using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs.LogsQl;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// Turns the rows of a job's window into the values of the products' sensors (#2041) and keeps the streams' state.
    /// Rows of one product under several of its names, or of streams whose path segments are the same, are merged (counts
    /// and sums added, the latest last line). A value's comment ends with a link to the lines of its window in the store's
    /// UI, never with a value from the logs. Not thread-safe: the scheduler guards it.
    /// </summary>
    public sealed class LogSensorResults
    {
        public const string Initiator = "Sensors from logs";

        public const string NoUi = "No UI address is set for the log store.";

        private readonly LogSensorState _state;
        private readonly LogSensorOptions _options;

        // Streams over the cap of a product in this tick.
        private readonly Dictionary<Guid, int> _excess = [];
        private int _bytesMissing;


        public LogSensorResults(LogSensorState state, LogSensorOptions options)
        {
            _state = state;
            _options = options;
        }


        /// <summary>The streams of a product that were not posted because it has the most streams it may have, per product.</summary>
        public IReadOnlyDictionary<Guid, int> Excess => _excess;

        /// <summary>
        /// The <c>Bytes</c> values not posted because a row of the stream had no readable <c>bytes</c> column (its
        /// <c>Lines</c> is posted all the same), over every window this instance read.
        /// </summary>
        public int BytesMissing => _bytesMissing;


        // === Streams ===

        /// <summary>
        /// Lines and the bytes of their messages (for a window with lines), rule failures (above 0) and the age of the last
        /// line of every stream of the products in scope seen in the last 7 days, at the end of the window.
        /// </summary>
        public Dictionary<Guid, List<ServerSensorValue>> Streams(LogSensorJob job, LogSensorWindow window, IEnumerable<IReadOnlyDictionary<string, string>> rows, string ui)
        {
            var values = new Dictionary<Guid, List<ServerSensorValue>>();
            var merged = new Dictionary<(Guid, string, string), (LogSensorProduct Product, string Module, string Kind, long Lines, long? Bytes, DateTime Last, long Failures)>();

            foreach (var row in rows)
            {
                if (!TryOwner(job, row, out var product))
                    continue;

                var module = row.GetValueOrDefault(LogSensorQueries.Module) ?? string.Empty;
                var kind = row.GetValueOrDefault(LogSensorQueries.Kind) ?? string.Empty;
                var key = StreamKey(product, module, kind);
                var lines = Long(row, LogSensorQueries.Lines);
                // Null when the row has no readable bytes: the stream's sum is unknown then, not short.
                long? bytes = TryNumber(row, LogSensorQueries.Bytes, out var number) ? (long)Math.Round(number) : null;
                var failures = Long(row, LogSensorQueries.RuleFailed) + Long(row, LogSensorQueries.MaskingFailed);
                var last = TryTime(row.GetValueOrDefault(LogSensorQueries.Last), out var time) ? time : DateTime.MinValue;

                merged[key] = merged.TryGetValue(key, out var seen)
                    ? (product, seen.Module, seen.Kind, seen.Lines + lines, seen.Bytes + bytes, last > seen.Last ? last : seen.Last, seen.Failures + failures)
                    : (product, module, kind, lines, bytes, last, failures);
            }

            foreach (var (key, stream) in merged)
            {
                if (Stream(job, stream.Product, key, stream.Module, stream.Kind) is not { } state)
                    continue;

                if (stream.Lines > 0)
                {
                    state.Seen = window.To;

                    if (stream.Last > state.LastLine)
                        state.LastLine = stream.Last;

                    Add(values, key.Item1, Int(StreamPath(key, LogSensorPaths.LinesName), stream.Lines, window.To,
                        Comment($"Lines {Window(window)}", job, ui, stream.Product.ProductId, stream.Module, stream.Kind, null, window)),
                        $"Lines of this stream (module and kind) stored in each {Minutes(job.Period)} window; posted only for a window with lines.",
                        Unit.Count);

                    // A double: the bytes of a busy stream in a window may pass the largest int; exact up to 2^53.
                    if (stream.Bytes is { } bytes)
                        Add(values, key.Item1, new DoubleSensorValue
                        {
                            Path = StreamPath(key, LogSensorPaths.BytesName),
                            Value = bytes,
                            Time = window.To,
                            Comment = Comment($"Bytes of the messages {Window(window)}", job, ui, stream.Product.ProductId, stream.Module, stream.Kind, null, window),
                        }, $"Bytes of the messages (_msg) of this stream's lines stored in each {Minutes(job.Period)} window, as written (before the store " +
                           "compresses them; the other fields of a line are not counted); posted only for a window with lines.", Unit.bytes);
                    else
                        _bytesMissing++;
                }

                if (stream.Failures > 0)
                    Add(values, key.Item1, Int(StreamPath(key, LogSensorPaths.RuleFailuresName), stream.Failures, window.To,
                        Comment($"Lines a parsing rule or the masking failed on {Window(window)}", job, ui, stream.Product.ProductId, stream.Module, stream.Kind,
                            "hsm_rule_failed:* OR hsm_masking_failed:true", window)),
                        "Lines of this stream a parsing rule or the masking failed on (they carry hsm_rule_failed or hsm_masking_failed), per window; " +
                        "posted only when above 0.", Unit.Count);
            }

            // The age of the last line of every stream of the products in scope seen lately, in this class and tenant.
            var forget = window.To - _options.StreamForgetAfter;
            var products = job.Owners.Values.Select(p => p.ProductId).ToHashSet();

            foreach (var (key, state) in _state.Streams)
            {
                if (!products.Contains(key.Product) || state.Class != job.Target.ClassName || state.Tenant != job.Tenant.ToString() ||
                    state.Seen < forget || state.LastLine == DateTime.MinValue || state.LastLine > window.To)
                    continue;

                Add(values, key.Product, new TimeSpanSensorValue
                {
                    Path = StreamPath(key, LogSensorPaths.LastLineName),
                    Value = window.To - state.LastLine,
                    Time = window.To,
                    Comment = $"The last line at {state.LastLine:yyyy-MM-dd HH:mm:ss} UTC.",
                }, "Time since the last line of this stream at the end of each window; posted while the stream was seen in the last " +
                   $"{_options.StreamForgetAfter.TotalDays:0} days. A folder alert template on it watches a stream that went silent.", null);
            }

            return values;
        }


        // === Paths and values ===

        private static bool TryOwner(LogSensorJob job, IReadOnlyDictionary<string, string> row, out LogSensorProduct product)
        {
            product = null;
            return row is not null && row.TryGetValue(job.Target.NameField, out var name) && name is not null && job.Owners.TryGetValue(name, out product);
        }

        // The stream's state, created when the product may have another; null (counted) when it has the most it may.
        private LogStreamState Stream(LogSensorJob job, LogSensorProduct product, (Guid, string, string) key, string module, string kind)
        {
            if (!_state.Streams.TryGetValue(key, out var state))
            {
                if (_state.StreamsOf(product.ProductId) >= _options.MaxStreamsPerProduct)
                {
                    _excess[product.ProductId] = _excess.GetValueOrDefault(product.ProductId) + 1;
                    return null;
                }

                _state.Streams[key] = state = new LogStreamState { Module = module, Kind = kind, LastLine = DateTime.MinValue };
            }

            state.Class = job.Target.ClassName;
            state.Tenant = job.Tenant.ToString();

            return state;
        }

        /// <summary>
        /// The key of a stream: the product and the path segments of its module and kind, as the state keeps it (and
        /// rebuilds it after a restart). The " (module)" of a path is not in it: see <see cref="StreamPath"/>.
        /// </summary>
        public static (Guid Product, string Module, string Kind) StreamKey(LogSensorProduct product, string module, string kind) =>
            (product.ProductId, LogSensorPaths.Segment(module), LogSensorPaths.Segment(kind));

        /// <summary>
        /// The path of a stream's sensor: a module whose segment is <c>Log sensors</c>, the name of the product's
        /// diagnostic, gets " (module)", so the stream's node never takes the place of the diagnostic.
        /// </summary>
        private static string StreamPath((Guid Product, string Module, string Kind) key, string name)
        {
            var module = key.Module;

            if (string.Equals(module, LogSensorPaths.DiagnosticName, StringComparison.OrdinalIgnoreCase))
                module = LogSensorPaths.Segment(module + LogSensorPaths.ModuleSuffix);

            return LogSensorPaths.Stream(module, key.Kind, name);
        }

        private static void Add(Dictionary<Guid, List<ServerSensorValue>> values, Guid productId, SensorValueBase value, string description, Unit? unit)
        {
            if (!values.TryGetValue(productId, out var list))
                values[productId] = list = [];

            list.Add(new ServerSensorValue(value, description, unit, Initiator) { Defaults = new ServerSensorDefaults { DisableTtl = true } });
        }

        private static IntSensorValue Int(string path, long value, DateTime time, string comment = null) =>
            new() { Path = path, Value = (int)Math.Clamp(value, int.MinValue, int.MaxValue), Time = time, Comment = comment };


        // === Comments and links ===

        /// <summary>
        /// The comment of a value: the text, then the link to the lines of the window in the store's UI as its last word (no
        /// longer than <see cref="LogSensorQueries.MaxLinkLength"/>), or <see cref="NoUi"/>.
        /// </summary>
        public static string Comment(string text, LogSensorJob job, string ui, Guid productId, string module, string kind, string filter, LogSensorWindow window)
        {
            var link = ui is null
                ? null
                : LogSensorQueries.Link(ui, job.Tenant, LogsQlFilter.NameFilter(job.Target.NameField, job.Target.StreamFields, job.NamesOf(productId)),
                    module, kind, filter, window.From, window.To);

            return link is null ? $"{text}. {NoUi}" : $"{text}: {link}";
        }

        private static string Window(LogSensorWindow window) =>
            window.From.Date == window.To.AddTicks(-1).Date
                ? $"from {window.From:HH:mm} to {window.To:HH:mm} UTC"
                : $"from {window.From:yyyy-MM-dd HH:mm} to {window.To:yyyy-MM-dd HH:mm} UTC";

        private static string Minutes(TimeSpan span) => span.TotalMinutes == 1 ? "1 minute" : $"{span.TotalMinutes:0} minutes";


        // === Row values ===

        private static long Long(IReadOnlyDictionary<string, string> row, string column) =>
            TryNumber(row, column, out var number) ? (long)Math.Round(number) : 0;

        public static bool TryNumber(IReadOnlyDictionary<string, string> row, string column, out double number)
        {
            number = 0;

            return row.TryGetValue(column, out var text) && !string.IsNullOrEmpty(text) &&
                   double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
        }

        /// <summary>An RFC 3339 time as the store writes it (up to nanoseconds, Z), in UTC.</summary>
        public static bool TryTime(string text, out DateTime time)
        {
            time = default;

            if (string.IsNullOrEmpty(text))
                return false;

            // .NET reads at most 7 fractional digits: the rest (below 100 ns) is cut.
            var dot = text.IndexOf('.');

            if (dot > 0)
            {
                var end = dot + 1;

                while (end < text.Length && char.IsAsciiDigit(text[end]))
                    end++;

                if (end - dot - 1 > 7)
                    text = text[..(dot + 8)] + text[end..];
            }

            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time))
                return false;

            time = DateTime.SpecifyKind(time, DateTimeKind.Utc);
            return true;
        }
    }
}
