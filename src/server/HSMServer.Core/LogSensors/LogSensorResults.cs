using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs.LogsQl;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// Turns the rows of a job's window into the values of the products' sensors (#2041) and keeps the streams' state.
    /// Rows of one product under several of its names, or of streams whose path segments are the same, are merged (counts
    /// and sums added, the largest of maxima and averages, the smallest of minima). A value's comment ends with a link to
    /// the lines of its window in the store's UI, never with a value from the logs. Not thread-safe: the scheduler guards it.
    /// </summary>
    public sealed class LogSensorResults
    {
        public const string Initiator = "Sensors from logs";

        public const string NoUi = "No UI address is set for the log store.";

        public const string CredentialsTemplate =
            "[$product]$path: $value lines in the last hour still look like credentials after masking. Stop logging them or add a masking rule. $comment";

        public const string DefinitionTemplate = "[$product]$path: $value. $comment";

        private readonly LogSensorState _state;
        private readonly LogSensorOptions _options;
        private readonly IReadOnlyDictionary<string, LogTypeSensors> _types;

        // Streams over the cap of a product in this tick, and the product type of each job's owners (for the application suffix).
        private readonly Dictionary<Guid, int> _excess = [];
        private int _bytesMissing;
        private readonly Dictionary<LogSensorJob, Dictionary<Guid, string>> _ownerTypes = new(ReferenceEqualityComparer.Instance);


        public LogSensorResults(LogSensorState state, LogSensorOptions options, IReadOnlyDictionary<string, LogTypeSensors> types)
        {
            _state = state;
            _options = options;
            _types = types ?? new Dictionary<string, LogTypeSensors>();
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
            var merged = new Dictionary<(Guid, string, string), (LogSensorProduct Product, string Application, string Log, long Lines, long? Bytes, DateTime Last, long Failures)>();

            foreach (var row in rows)
            {
                if (!TryOwner(job, row, out var product))
                    continue;

                var application = row.GetValueOrDefault(LogSensorQueries.Application) ?? string.Empty;
                var log = row.GetValueOrDefault(LogSensorQueries.Log) ?? string.Empty;
                var key = StreamKey(product, application, log);
                var lines = Long(row, LogSensorQueries.Lines);
                // Null when the row has no readable bytes: the stream's sum is unknown then, not short.
                long? bytes = TryNumber(row, LogSensorQueries.Bytes, out var number) ? (long)Math.Round(number) : null;
                var failures = Long(row, LogSensorQueries.RuleFailed) + Long(row, LogSensorQueries.MaskingFailed);
                var last = TryTime(row.GetValueOrDefault(LogSensorQueries.Last), out var time) ? time : DateTime.MinValue;

                merged[key] = merged.TryGetValue(key, out var seen)
                    ? (product, seen.Application, seen.Log, seen.Lines + lines, seen.Bytes + bytes, last > seen.Last ? last : seen.Last, seen.Failures + failures)
                    : (product, application, log, lines, bytes, last, failures);
            }

            foreach (var (key, stream) in merged)
            {
                if (Stream(job, stream.Product, key, stream.Application, stream.Log) is not { } state)
                    continue;

                if (stream.Lines > 0)
                {
                    state.Seen = window.To;

                    if (stream.Last > state.LastLine)
                        state.LastLine = stream.Last;

                    Add(values, key.Item1, Int(StreamPath(job, key, LogSensorPaths.LinesName), stream.Lines, window.To,
                        Comment($"Lines {Window(window)}", job, ui, stream.Product.ProductId, stream.Application, stream.Log, null, window)),
                        $"Lines of this stream (application and log) stored in each {Minutes(job.Period)} window; posted only for a window with lines.",
                        Unit.Count);

                    // A double: the bytes of a busy stream in a window may pass the largest int; exact up to 2^53.
                    if (stream.Bytes is { } bytes)
                        Add(values, key.Item1, new DoubleSensorValue
                        {
                            Path = StreamPath(job, key, LogSensorPaths.BytesName),
                            Value = bytes,
                            Time = window.To,
                            Comment = Comment($"Bytes of the messages {Window(window)}", job, ui, stream.Product.ProductId, stream.Application, stream.Log, null, window),
                        }, $"Bytes of the messages (_msg) of this stream's lines stored in each {Minutes(job.Period)} window, as written (before the store " +
                           "compresses them; the other fields of a line are not counted); posted only for a window with lines.", Unit.bytes);
                    else
                        _bytesMissing++;
                }

                if (stream.Failures > 0)
                    Add(values, key.Item1, Int(StreamPath(job, key, LogSensorPaths.RuleFailuresName), stream.Failures, window.To,
                        Comment($"Lines a parsing rule or the masking failed on {Window(window)}", job, ui, stream.Product.ProductId, stream.Application, stream.Log,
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
                    Path = StreamPath(job, key, LogSensorPaths.LastLineName),
                    Value = window.To - state.LastLine,
                    Time = window.To,
                    Comment = $"The last line at {state.LastLine:yyyy-MM-dd HH:mm:ss} UTC.",
                }, "Time since the last line of this stream at the end of each window; posted while the stream was seen in the last " +
                   $"{_options.StreamForgetAfter.TotalDays:0} days. A folder alert template on it watches a stream that went silent.", null);
            }

            return values;
        }


        // === The credentials check ===

        /// <summary>
        /// The lines that still look like credentials, per stream: created on the first window with such a line, then
        /// posted every window, 0 included; Error above 0.
        /// </summary>
        public Dictionary<Guid, List<ServerSensorValue>> Credentials(LogSensorJob job, LogSensorWindow window, IEnumerable<IReadOnlyDictionary<string, string>> rows, string ui)
        {
            var values = new Dictionary<Guid, List<ServerSensorValue>>();
            var counts = new Dictionary<(Guid, string, string), (LogSensorProduct Product, string Application, string Log, long Lines)>();

            foreach (var row in rows)
            {
                if (!TryOwner(job, row, out var product))
                    continue;

                var application = row.GetValueOrDefault(LogSensorQueries.Application) ?? string.Empty;
                var log = row.GetValueOrDefault(LogSensorQueries.Log) ?? string.Empty;
                var key = StreamKey(product, application, log);
                var lines = Long(row, LogSensorQueries.Lines);

                counts[key] = counts.TryGetValue(key, out var seen) ? (product, seen.Application, seen.Log, seen.Lines + lines) : (product, application, log, lines);
            }

            foreach (var (key, count) in counts.Where(c => c.Value.Lines > 0))
                if (Stream(job, count.Product, key, count.Application, count.Log) is { } state)
                    state.Posting.Add(LogSensorState.CredentialsKey);

            foreach (var (key, state) in InScope(job))
            {
                if (!state.Posting.Contains(LogSensorState.CredentialsKey))
                    continue;

                var lines = counts.TryGetValue(key, out var count) ? count.Lines : 0;
                var value = Int(StreamPath(job, key, LogSensorPaths.CredentialsName), lines, window.To,
                    Comment($"Lines {Window(window)} that still look like credentials after masking (no value is read)", job, ui, key.Product,
                        state.Application, state.Log, null, window));

                if (lines > 0)
                    value.Status = SensorStatus.Error;

                Add(values, key.Product, value,
                    "Lines of the last hour that still look like they hold a credential after the masking rules: a JSON value of 6 or more characters " +
                    "under a password, secret, token or key (or a key of a masking rule), or FIX tag 554 or 925 (or a tag of a masking rule) in a logon " +
                    "message. Only the lines are counted; no value reaches HSM. Created on the first such line, then posted every window; Error above 0.",
                    Unit.Count, new ServerSensorDefaults
                    {
                        DisableTtl = true,
                        AlertTemplate = CredentialsTemplate,
                        Baseline = new IntSensorValue { Path = value.Path, Value = 0, Time = window.From, Comment = "Before the first window with such a line." },
                    });
            }

            return values;
        }


        // === Log-based sensors of a product type ===

        /// <summary>
        /// The statistic of a log-based sensor per stream or per product. A count is created on the first window above 0 and
        /// then posted every window, 0 included; another statistic is posted for a window with lines that carry its field.
        /// A value that meets the sensor's alert condition is posted with the Error status.
        /// </summary>
        public Dictionary<Guid, List<ServerSensorValue>> Definition(LogSensorJob job, LogSensorWindow window, IEnumerable<IReadOnlyDictionary<string, string>> rows, string ui)
        {
            var definition = job.Definition;
            var postingKey = LogSensorState.DefinitionKey(job.ProductType, definition.Id);
            var values = new Dictionary<Guid, List<ServerSensorValue>>();

            if (definition.Group == LogSensorGroup.Product)
            {
                var perProduct = new Dictionary<Guid, double>();

                foreach (var row in rows)
                    if (TryOwner(job, row, out var product) && TryNumber(row, LogSensorQueries.Value, out var number))
                        perProduct[product.ProductId] = perProduct.TryGetValue(product.ProductId, out var seen) ? Merge(definition.Stat, seen, number) : number;

                foreach (var product in job.Owners.Values.DistinctBy(p => p.ProductId))
                {
                    var has = perProduct.TryGetValue(product.ProductId, out var number);

                    if (definition.IsInteger)
                    {
                        if (has && number > 0)
                            _state.ProductPosting.Add((product.ProductId, postingKey));

                        if (!_state.ProductPosting.Contains((product.ProductId, postingKey)))
                            continue;
                    }
                    else if (!has)
                        continue;

                    Add(values, product.ProductId, DefinitionValue(job, window, LogSensorPaths.Product(definition.Name), number, ui, product.ProductId, null, null));
                }

                return values;
            }

            var perStream = new Dictionary<(Guid Product, string Application, string Log), (LogSensorProduct Product, string Application, string Log, double Value)>();

            foreach (var row in rows)
            {
                if (!TryOwner(job, row, out var product) || !TryNumber(row, LogSensorQueries.Value, out var number))
                    continue;

                var application = row.GetValueOrDefault(LogSensorQueries.Application) ?? string.Empty;
                var log = row.GetValueOrDefault(LogSensorQueries.Log) ?? string.Empty;
                var key = StreamKey(product, application, log);

                perStream[key] = perStream.TryGetValue(key, out var seen)
                    ? (product, seen.Application, seen.Log, Merge(definition.Stat, seen.Value, number))
                    : (product, application, log, number);
            }

            if (definition.IsInteger)
            {
                foreach (var (key, stream) in perStream.Where(s => s.Value.Value > 0))
                    if (Stream(job, stream.Product, key, stream.Application, stream.Log) is { } state)
                        state.Posting.Add(postingKey);

                foreach (var (key, state) in InScope(job))
                    if (state.Posting.Contains(postingKey))
                        Add(values, key.Product, DefinitionValue(job, window, StreamPath(job, key, definition.Name),
                            perStream.TryGetValue(key, out var stream) ? stream.Value : 0, ui, key.Product, state.Application, state.Log));

                return values;
            }

            foreach (var (key, stream) in perStream)
                if (Stream(job, stream.Product, key, stream.Application, stream.Log) is { } state)
                    Add(values, key.Product, DefinitionValue(job, window, StreamPath(job, key, definition.Name), stream.Value, ui, key.Product, state.Application, state.Log));

            return values;
        }

        private ServerSensorValue DefinitionValue(LogSensorJob job, LogSensorWindow window, string path, double number, string ui, Guid productId,
            string application, string log)
        {
            var definition = job.Definition;
            var met = definition.Alert?.IsMet(number) == true;
            var text = $"{Describe(definition)} {Window(window)}" + (met ? $", {definition.Alert.Symbol} {Number(definition.Alert.Target)}" : string.Empty);
            var comment = Comment(text, job, ui, productId, application, log, definition.Filter, window);

            SensorValueBase value = definition.IsInteger
                ? Int(path, (long)Math.Round(number), window.To, comment)
                : new DoubleSensorValue { Path = path, Value = Math.Round(number, 6), Time = window.To, Comment = comment };

            if (met)
                value.Status = SensorStatus.Error;

            var description = (string.IsNullOrWhiteSpace(definition.Description) ? Describe(definition) + "." : definition.Description.Trim()) +
                              $" Log-based sensor '{definition.Name}' of the product type {job.ProductType}, every {Minutes(job.Period)} over {Minutes(job.Window)}" +
                              (definition.Alert is { } alert ? $"; Error when {alert.Symbol} {Number(alert.Target)}." : ".");

            SensorValueBase baseline = definition.IsInteger
                ? new IntSensorValue { Path = path, Value = 0, Time = window.From }
                : new DoubleSensorValue { Path = path, Value = 0, Time = window.From };
            baseline.Comment = "Before the first window.";

            return new ServerSensorValue(value, description, definition.Unit ?? (definition.IsInteger ? Unit.Count : null), Initiator)
            {
                Defaults = new ServerSensorDefaults
                {
                    DisableTtl = true,
                    AlertTemplate = definition.Alert is null ? null : DefinitionTemplate,
                    Baseline = definition.Alert is null ? null : baseline,
                },
            };
        }

        private static string Describe(LogSensorDefinition definition)
        {
            var of = definition.Stat switch
            {
                LogSensorStat.Count => "Lines",
                LogSensorStat.Sum => $"Sum of {definition.Field}",
                LogSensorStat.Min => $"Smallest {definition.Field}",
                LogSensorStat.Max => $"Largest {definition.Field}",
                LogSensorStat.Avg => $"Average {definition.Field}",
                _ => definition.Field is null ? "Lines per second" : $"{definition.Field} per second",
            };

            return string.IsNullOrWhiteSpace(definition.Filter) ? of : $"{of} of the lines matching {Shorten(definition.Filter, 200)}";
        }

        internal static double Merge(LogSensorStat stat, double a, double b) => stat switch
        {
            LogSensorStat.Min => Math.Min(a, b),
            LogSensorStat.Max or LogSensorStat.Avg => Math.Max(a, b),
            _ => a + b,
        };


        // === Streams, paths, values ===

        // The products' streams in this job's class and tenant.
        private IEnumerable<KeyValuePair<(Guid Product, string Application, string Log), LogStreamState>> InScope(LogSensorJob job)
        {
            var products = job.Owners.Values.Select(p => p.ProductId).ToHashSet();
            var tenant = job.Tenant.ToString();

            return _state.Streams.Where(s => products.Contains(s.Key.Product) && s.Value.Class == job.Target.ClassName && s.Value.Tenant == tenant).ToList();
        }

        private static bool TryOwner(LogSensorJob job, IReadOnlyDictionary<string, string> row, out LogSensorProduct product)
        {
            product = null;
            return row is not null && row.TryGetValue(job.Target.NameField, out var name) && name is not null && job.Owners.TryGetValue(name, out product);
        }

        // The stream's state, created when the product may have another; null (counted) when it has the most it may.
        private LogStreamState Stream(LogSensorJob job, LogSensorProduct product, (Guid, string, string) key, string application, string log)
        {
            if (!_state.Streams.TryGetValue(key, out var state))
            {
                if (_state.StreamsOf(product.ProductId) >= _options.MaxStreamsPerProduct)
                {
                    _excess[product.ProductId] = _excess.GetValueOrDefault(product.ProductId) + 1;
                    return null;
                }

                _state.Streams[key] = state = new LogStreamState { Application = application, Log = log, LastLine = DateTime.MinValue };
            }

            state.Class = job.Target.ClassName;
            state.Tenant = job.Tenant.ToString();

            return state;
        }

        /// <summary>
        /// The key of a stream: the product and the path segments of its application and log, as the state keeps it (and
        /// rebuilds it after a restart). The " (application)" of a path is not in it: see <see cref="StreamPath"/>.
        /// </summary>
        public static (Guid Product, string Application, string Log) StreamKey(LogSensorProduct product, string application, string log) =>
            (product.ProductId, LogSensorPaths.Segment(application), LogSensorPaths.Segment(log));

        /// <summary>
        /// The path of a stream's sensor: an application whose segment is the name of a product-level sensor of the
        /// product's type now (or <c>Log sensors</c>) gets " (application)", so the stream's node never takes the place of
        /// the product's own sensor. Decided when the path is built, so the stream stays one in the state when the type's
        /// sensors change.
        /// </summary>
        private string StreamPath(LogSensorJob job, (Guid Product, string Application, string Log) key, string name)
        {
            var application = key.Application;

            if (IsProductLevelName(ProductTypeOf(job, key.Product), application))
                application = LogSensorPaths.Segment(application + LogSensorPaths.ApplicationSuffix);

            return LogSensorPaths.Stream(application, key.Log, name);
        }

        // The product type of a product the job reads; the owners are indexed once per job.
        private string ProductTypeOf(LogSensorJob job, Guid productId)
        {
            if (!_ownerTypes.TryGetValue(job, out var types))
            {
                types = [];

                foreach (var owner in job.Owners.Values)
                    types.TryAdd(owner.ProductId, owner.ProductType);

                _ownerTypes[job] = types;
            }

            return types.GetValueOrDefault(productId);
        }

        private bool IsProductLevelName(string productType, string segment)
        {
            if (string.Equals(segment, LogSensorPaths.DiagnosticName, StringComparison.OrdinalIgnoreCase))
                return true;

            return productType is not null && _types.TryGetValue(productType, out var sensors) &&
                   sensors.Definitions.Any(d => d.Group == LogSensorGroup.Product && string.Equals(d.Name, segment, StringComparison.OrdinalIgnoreCase));
        }


        private static void Add(Dictionary<Guid, List<ServerSensorValue>> values, Guid productId, SensorValueBase value, string description, Unit? unit,
            ServerSensorDefaults defaults = null) =>
            Add(values, productId, new ServerSensorValue(value, description, unit, Initiator) { Defaults = defaults ?? new ServerSensorDefaults { DisableTtl = true } });

        private static void Add(Dictionary<Guid, List<ServerSensorValue>> values, Guid productId, ServerSensorValue value)
        {
            if (!values.TryGetValue(productId, out var list))
                values[productId] = list = [];

            list.Add(value);
        }

        private static IntSensorValue Int(string path, long value, DateTime time, string comment = null) =>
            new() { Path = path, Value = (int)Math.Clamp(value, int.MinValue, int.MaxValue), Time = time, Comment = comment };


        // === Comments and links ===

        /// <summary>
        /// The comment of a value: the text, then the link to the lines of the window in the store's UI as its last word (no
        /// longer than <see cref="LogSensorQueries.MaxLinkLength"/>), or <see cref="NoUi"/>.
        /// </summary>
        public static string Comment(string text, LogSensorJob job, string ui, Guid productId, string application, string log, string filter, LogSensorWindow window)
        {
            var link = ui is null
                ? null
                : LogSensorQueries.Link(ui, job.Tenant, LogsQlFilter.NameFilter(job.Target.NameField, job.Target.StreamFields, job.NamesOf(productId)),
                    application, log, filter, window.From, window.To);

            return link is null ? $"{text}. {NoUi}" : $"{text}: {link}";
        }

        private static string Window(LogSensorWindow window) =>
            window.From.Date == window.To.AddTicks(-1).Date
                ? $"from {window.From:HH:mm} to {window.To:HH:mm} UTC"
                : $"from {window.From:yyyy-MM-dd HH:mm} to {window.To:yyyy-MM-dd HH:mm} UTC";

        private static string Minutes(TimeSpan span) => span.TotalMinutes == 1 ? "1 minute" : $"{span.TotalMinutes:0} minutes";

        private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

        private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "…";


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
