using ColPack.Batches;
using HSMCommon.TaskResult;
using HSMDatabase.AccessManager.TableBlocks;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Core.TableSensors;
using HSMServer.Model.Authentication;
using HSMServer.SensorApi;
using HSMServer.ServerConfiguration;
using HSMTableBlocks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using NLog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.TablePages
{
    /// <summary>The body of <c>POST /TableSensors/Chart</c>.</summary>
    public sealed class TableChartRequest
    {
        /// <summary>The sensor's id, as the tree's encoded id.</summary>
        public string Id { get; set; }

        /// <summary>The range <c>[From, To)</c>; a time without a kind is UTC. Both are required.</summary>
        public DateTime? From { get; set; }

        public DateTime? To { get; set; }

        /// <summary>Ordinals of value columns; null for every double column, empty for the row counts only.</summary>
        public int[] Columns { get; set; }

        /// <summary>The width of the plot in pixels; clamped to <see cref="TablePageService.MinBuckets"/>..<see cref="TablePageService.MaxBuckets"/>.</summary>
        public int Buckets { get; set; }
    }


    /// <summary>The body of <c>POST /TableSensors/Rows</c>: one page of rows, newest first.</summary>
    public sealed class TableRowsRequest
    {
        /// <summary>The sensor's id, as the tree's encoded id.</summary>
        public string Id { get; set; }

        /// <summary>
        /// The range <c>[From, To)</c>; a time without a kind is UTC. Both are required. The next page asks for the same
        /// <c>From</c> and the <c>before</c> of the previous answer as <c>To</c>.
        /// </summary>
        public DateTime? From { get; set; }

        public DateTime? To { get; set; }

        /// <summary>Ordinals of the columns after the time; null for every one of them, empty for the times only.</summary>
        public int[] Columns { get; set; }

        /// <summary>The rows of the page; 0 for <see cref="TablePageService.DefaultRowsPage"/>, at most <see cref="TablePageService.MaxRowsPage"/>.</summary>
        public int Limit { get; set; }
    }


    /// <summary>
    /// What the web UI reads of a table sensor's rows (#1847): the chart of a range and the download of a range as CSV. The
    /// controller only hands requests over; this service checks access, bounds the request, takes a turn of the shared
    /// <see cref="TableReadGate"/> for each read, and turns results into HTTP answers.
    /// <para>Access: the sensor is looked up by id in the tree and must belong to a product the user may see
    /// (<c>User.IsProductAvailable</c>: admins see every product). An id the user may not see is answered exactly as an
    /// unknown id (404, the same text), so the routes do not tell an outsider that a sensor exists. A visible sensor that
    /// is not a table sensor is a 400. No access key takes part: the browser never holds one.</para>
    /// </summary>
    public sealed class TablePageService
    {
        public const int MinBuckets = 100;
        public const int MaxBuckets = 2000;

        public const string NotFoundText = "No table sensor with this id.";

        public const string RangeRequiredText = "From and To are required, as times: the range is [From, To).";

        // The most bytes of a chart request's body: an id, two times, a short list of column ordinals and a number need a
        // few hundred; the list is at most a schema's columns.
        public const int MaxChartBodyBytes = 8 * 1024;

        // The most column ordinals a chart request may name: a schema holds at most this many columns.
        public const int MaxChartColumns = TableBlockLimits.FormatMaxColumnsPerTable;

        // No error body names the sensor: between the access check and the answer it could have moved to a product the
        // user cannot see.
        public const string NotATableText = "This sensor is not a table sensor.";

        // Retry-After of a 503: the block store cannot be read now (the read route's value).
        public const int RetryAfterSeconds = TableReadService.RetryAfterSeconds;

        // The rows view: the rows of a page by default and at most.
        public const int DefaultRowsPage = 200;
        public const int MaxRowsPage = 500;

        // The rows view reads backwards in windows: the first window, the most rows one window read returns (a window
        // with more is read again shorter), and the most reads of one page.
        public static readonly TimeSpan InitialRowsSpan = TimeSpan.FromMinutes(1);
        public const int RowsWindowReadRows = 10_000;
        public const int MaxRowsReads = 64;

        // The largest magnitude a JavaScript number holds exactly.
        internal const long MaxExactInteger = 1L << 53;

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private readonly ITreeValuesCache _cache;
        private readonly ITableBlockService _blocks;
        private readonly ITableChartReader _charts;
        private readonly TableReadGate _reads;
        private readonly int _pageRows;
        private readonly int _maxReadRows;
        private readonly long _maxDownloadRows;


        public TablePageService(ITreeValuesCache cache, ITableBlockService blocks, ITableChartReader charts, TableReadGate reads, IServerConfig config)
        {
            var tables = config.TableSensors ?? new TableSensorsConfig();

            _cache = cache;
            _blocks = blocks;
            _charts = charts;
            _reads = reads;
            _maxReadRows = tables.MaxReadRows;
            _pageRows = Math.Min(tables.MaxTextReadRows, tables.MaxReadRows);
            _maxDownloadRows = tables.MaxDownloadRows;
        }


        // === The chart ===

        /// <param name="bound">False when the binding of the request reported an error (a value of the wrong type).</param>
        public async Task<IActionResult> ChartAsync(HttpContext context, User user, TableChartRequest request, bool bound)
        {
            var token = context.RequestAborted;
            NoStore(context);

            // No id to resolve: the same answer whatever sensor was meant.
            if (request is null)
                return Refuse(StatusCodes.Status400BadRequest, "The body cannot be read as a chart request.");

            if (Resolve(user, request.Id, out var table) is { } refused)
                return refused;

            // After the access check, so an outsider gets the same 404 for every id.
            if (!bound || request.From is not { } fromTime || request.To is not { } toTime)
                return Refuse(StatusCodes.Status400BadRequest, RangeRequiredText);

            if (request.Columns is { Length: > MaxChartColumns })
                return Refuse(StatusCodes.Status400BadRequest, $"At most {MaxChartColumns} columns can be named.");

            var from = Utc(fromTime);
            var to = Utc(toTime);

            if (from >= to)
                return Refuse(StatusCodes.Status400BadRequest, "From must be before To: the range is [From, To).");

            var buckets = Math.Clamp(request.Buckets, MinBuckets, MaxBuckets);
            var columns = request.Columns ?? DoubleColumns(table.Schema);

            TaskResult<TableChart> result;

            try
            {
                await _reads.WaitAsync(token);

                try
                {
                    // Off the request's thread: the read decompresses blocks.
                    result = await Task.Run(() => _charts.Reduce(table.Id, from, to, columns, buckets, token), token);
                }
                finally
                {
                    _reads.Release();
                }
            }
            catch (TableBlockStoreException ex)
            {
                _logger.Debug($"The chart of table sensor {table.Id} is answered 503: {ex.Message}");
                return StoreFault();
            }
            catch (TableReadChangedException ex)
            {
                // The merge committed hours under each plan of the read: not a fault, the same request soon is answered.
                _logger.Info(ex.Message);
                return new StoreChangedResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The page went away; nobody waits for the answer.
                return new EmptyResult();
            }

            if (!result.IsOk)
                return Refuse(StatusCodes.Status400BadRequest, result.Error);

            return new JsonResult(ToJson(result.Value), JsonOptions);
        }

        // The answer of the chart. Times are UTC DateTimes, written as ISO 8601 with a Z, as the other chart endpoints of
        // the UI write them. A bucket without a value is null. An int64 beyond 2^53 is a string, and its column says so.
        internal static object ToJson(TableChart chart)
        {
            var rows = chart.Rows;
            var isRows = rows is not null;

            IEnumerable<DateTime> times = isRows
                ? rows.Time.Select(Time)
                : Enumerable.Range(0, chart.BucketCount).Select(b => Time(chart.FromTicks + b * chart.BucketTicks));

            return new
            {
                mode = isRows ? "rows" : "buckets",
                from = Time(chart.FromTicks),
                to = Time(chart.ToTicks),
                bucketTicks = chart.BucketTicks,
                bucketCount = chart.BucketCount,
                times = times.ToArray(),
                bucketRows = isRows ? null : chart.BucketRows,
                rowCount = chart.RowCount,
                // The first and the last row counted (the page's facts line); null without rows.
                firstTime = chart.FirstRowTicks is { } firstRow ? Time(firstRow) : (DateTime?)null,
                lastTime = chart.LastRowTicks is { } lastRow ? Time(lastRow) : (DateTime?)null,
                completeTo = chart.CompleteToTicks is { } complete ? Time(complete) : (DateTime?)null,
                blocksFailed = chart.BlocksFailed,
                batchesFailed = chart.BatchesFailed,
                columns = chart.Columns.Select(column => isRows ? RowsColumn(column, rows) : BucketsColumn(column)).ToArray(),
            };
        }

        private static object BucketsColumn(TableChartColumn column)
        {
            var count = column.ValueCount.Length;
            var min = new object[count];
            var max = new object[count];
            var approximate = false;

            for (int b = 0; b < count; b++)
            {
                if (column.ValueCount[b] == 0)
                    continue;

                if (column.Type == TableColumnType.Int64)
                {
                    min[b] = Integer(column.Int64Min[b], ref approximate);
                    max[b] = Integer(column.Int64Max[b], ref approximate);
                }
                else
                {
                    min[b] = column.DoubleMin[b];
                    max[b] = column.DoubleMax[b];
                }
            }

            return new
            {
                ordinal = column.Ordinal,
                name = column.Name,
                type = TableRowsText.TypeName(column.Type),
                approximate,
                min,
                max,
                values = (object[])null,
                nullCount = column.TotalNulls,
                nonFinite = column.TotalNonFinite,
            };
        }

        // The column's cells of the rows of a short range: null for a null cell and for NaN or an infinity (counted in
        // nonFinite), which a plot cannot draw.
        private static object RowsColumn(TableChartColumn column, TableRows rows)
        {
            var cells = rows.Columns[column.Ordinal];
            var values = new object[rows.RowCount];
            var approximate = false;

            for (int row = 0; row < values.Length; row++)
            {
                if (cells.IsNull(row))
                    continue;

                if (cells.Type == TableColumnType.Int64)
                    values[row] = Integer(cells.Int64Values[row], ref approximate);
                else if (double.IsFinite(cells.DoubleValues[row]))
                    values[row] = cells.DoubleValues[row];
            }

            return new
            {
                ordinal = column.Ordinal,
                name = column.Name,
                type = TableRowsText.TypeName(column.Type),
                approximate,
                min = (object[])null,
                max = (object[])null,
                values,
                nullCount = column.TotalNulls,
                nonFinite = column.TotalNonFinite,
            };
        }

        private static object Integer(long value, ref bool approximate)
        {
            if (value >= -MaxExactInteger && value <= MaxExactInteger)
                return value;

            approximate = true;
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private static DateTime Time(long ticks) => new(ticks, DateTimeKind.Utc);

        private static int[] DoubleColumns(TableSchema schema) =>
            Enumerable.Range(1, schema.Columns.Count - 1).Where(c => schema.Columns[c].Type == TableColumnType.Double).ToArray();


        // === The rows view ===

        /// <summary>
        /// One page of the rows of <c>[From, To)</c>, newest first (the rows view of the page). The store reads forward
        /// only, so the page is read backwards in windows that end where the rows read so far begin: the first window is
        /// <see cref="InitialRowsSpan"/> before <c>To</c>, a window with too few rows is followed by a longer one (estimated
        /// from the rows it held), a window with more rows than one read returns is read again shorter. A page never cuts
        /// the rows of one time: all of them are in it, so it can hold a few more than <c>Limit</c>. The answer's
        /// <c>before</c> is where the next page ends (asked for as its <c>To</c>); null when the range holds no more rows.
        /// </summary>
        /// <param name="bound">False when the binding of the request reported an error (a value of the wrong type).</param>
        public async Task<IActionResult> RowsAsync(HttpContext context, User user, TableRowsRequest request, bool bound)
        {
            var token = context.RequestAborted;
            NoStore(context);

            if (request is null)
                return Refuse(StatusCodes.Status400BadRequest, "The body cannot be read as a rows request.");

            if (Resolve(user, request.Id, out var table) is { } refused)
                return refused;

            // After the access check, so an outsider gets the same 404 for every id.
            if (!bound || request.From is not { } fromTime || request.To is not { } toTime)
                return Refuse(StatusCodes.Status400BadRequest, RangeRequiredText);

            if (request.Columns is { Length: > MaxChartColumns })
                return Refuse(StatusCodes.Status400BadRequest, $"At most {MaxChartColumns} columns can be named.");

            var from = Utc(fromTime);
            var to = Utc(toTime);

            if (from >= to)
                return Refuse(StatusCodes.Status400BadRequest, "From must be before To: the range is [From, To).");

            var schema = table.Schema.Columns;
            var columns = request.Columns ?? Enumerable.Range(1, schema.Count - 1).ToArray();

            if (ColumnsError(schema, columns) is { } wrong)
                return Refuse(StatusCodes.Status400BadRequest, wrong);

            var limit = request.Limit <= 0 ? DefaultRowsPage : Math.Min(request.Limit, MaxRowsPage);
            TableRowsPage page;

            try
            {
                var (read, error) = await ReadNewestAsync(table.Id, from.Ticks, to.Ticks, columns, limit, token);

                // The sensor was removed since it was resolved: answered as an unknown id (the read's text names its path).
                if (error is not null)
                {
                    _logger.Debug($"The rows of table sensor {table.Id} are answered 404: {error}");
                    return Refuse(StatusCodes.Status404NotFound, NotFoundText);
                }

                page = read;
            }
            catch (TableBlockStoreException ex)
            {
                _logger.Debug($"The rows of table sensor {table.Id} are answered 503: {ex.Message}");
                return StoreFault();
            }
            catch (TableReadChangedException ex)
            {
                _logger.Info(ex.Message);
                return new StoreChangedResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new EmptyResult();
            }

            return new JsonResult(new
            {
                from = TableRowsText.Time(from.Ticks),
                to = TableRowsText.Time(to.Ticks),
                columns = columns.Select(c => new { ordinal = c, name = schema[c].Name, type = TableRowsText.TypeName(schema[c].Type) }).ToArray(),
                rows = page.Rows,
                rowCount = page.Rows.Count,
                before = page.BeforeTicks is { } before ? TableRowsText.Time(before) : null,
                rowsAtTimeOmitted = page.RowsAtTimeOmitted,
                blocksFailed = page.BlocksFailed,
                batchesFailed = page.BatchesFailed,
            }, JsonOptions);
        }

        // A list of column ordinals the rows view can show: any column after the time, each once.
        private static string ColumnsError(IReadOnlyList<TableSchemaColumn> schema, int[] columns)
        {
            var seen = new HashSet<int>();

            foreach (var column in columns)
            {
                if (column < 1 || column >= schema.Count)
                    return $"Column {column} is not a column after the time: they are 1..{schema.Count - 1}.";

                if (!seen.Add(column))
                    return $"Column {column} is named twice.";
            }

            return null;
        }

        /// <summary>
        /// The rows of a page, newest first, each the time and the cells of <paramref name="columns"/> as text; read
        /// backwards from <paramref name="toTicks"/> as <see cref="RowsAsync"/> describes. An error text when the read
        /// refused the request (the sensor was removed meanwhile).
        /// </summary>
        internal async Task<(TableRowsPage Page, string Error)> ReadNewestAsync(Guid sensorId, long fromTicks, long toTicks, IReadOnlyList<int> columns,
            int limit, CancellationToken token)
        {
            var rows = new List<string[]>(limit);
            var cap = Math.Max(1, Math.Min(_maxReadRows, RowsWindowReadRows));
            var end = toTicks;
            var span = Math.Min(InitialRowsSpan.Ticks, toTicks - fromTicks);
            int blocksFailed = 0, batchesFailed = 0, reads = 0;
            var omitted = false;

            // A bound on the reads of one page: a page that needs more ends early and says where the next one ends.
            while (end > fromTicks && rows.Count < limit && reads++ < MaxRowsReads)
            {
                var start = Math.Max(fromTicks, end - span);
                var result = await ReadAsync(sensorId, Time(start), Time(end), cap, token);

                if (!result.IsOk)
                    return (null, result.Error);

                var window = result.Value;
                blocksFailed += window.BlocksFailed;
                batchesFailed += window.BatchesFailed;

                if (window.Truncated)
                {
                    // One tick, one time with more rows than a read returns: its first ones are shown, the rest left out.
                    if (end - start <= 1)
                    {
                        AddNewestFirst(rows, window, 0, columns);
                        omitted = true;
                        end = start;
                        continue;
                    }

                    // More rows than one read returns: read a shorter window, from the density of the rows read.
                    var covered = (window.NextFromTicks ?? end) - start;
                    var need = limit - rows.Count;
                    var estimate = window.RowCount > 0 ? (long)Math.Min(span, (double)covered * 2 * need / window.RowCount) : span / 4;
                    span = Math.Max(1, Math.Min(span / 2, estimate));
                    continue;
                }

                var wanted = limit - rows.Count;

                if (window.RowCount > wanted)
                {
                    // The newest rows of the window, never a part of the rows of one time.
                    var time = window.Time;
                    var first = window.RowCount - wanted;

                    while (first > 0 && time[first - 1] == time[first])
                        first--;

                    AddNewestFirst(rows, window, first, columns);
                    end = first > 0 ? time[first] : start;
                    break;
                }

                AddNewestFirst(rows, window, 0, columns);
                end = start;

                // Too few rows: a longer window next, by the rows this one held (at most 16 times as long).
                var remaining = limit - rows.Count;
                var factor = window.RowCount == 0 ? 16 : Math.Clamp((int)Math.Ceiling(1.5 * remaining / window.RowCount), 2, 16);
                span = span > (toTicks - fromTicks) / factor ? toTicks - fromTicks : span * factor;
            }

            return (new TableRowsPage(rows, end > fromTicks ? end : null, omitted, blocksFailed, batchesFailed), null);
        }

        private static void AddNewestFirst(List<string[]> page, TableRows window, int first, IReadOnlyList<int> columns)
        {
            var time = window.Time;

            for (int row = window.RowCount - 1; row >= first; row--)
            {
                var cells = new string[columns.Count + 1];
                cells[0] = TableRowsText.Time(time[row]);

                for (int c = 0; c < columns.Count; c++)
                    cells[c + 1] = columns[c] < window.Columns.Count ? Cell(window.Columns[columns[c]], row) : null;

                page.Add(cells);
            }
        }

        // A cell as text, as the CSV writes it; null for a null cell.
        private static string Cell(TableRowsColumn column, int row)
        {
            if (column.IsNull(row))
                return null;

            return column.Type switch
            {
                TableColumnType.Time => TableRowsText.Time(column.Int64Values[row]),
                TableColumnType.Int64 => column.Int64Values[row].ToString(CultureInfo.InvariantCulture),
                _ => TableRowsText.NonFinite(column.DoubleValues[row]) ?? column.DoubleValues[row].ToString("R", CultureInfo.InvariantCulture),
            };
        }

        /// <summary>A page of the rows view: its rows newest first, and where the next page ends (null: no more rows).</summary>
        internal sealed record TableRowsPage(List<string[]> Rows, long? BeforeTicks, bool RowsAtTimeOmitted, int BlocksFailed, int BatchesFailed);


        // === The download ===

        /// <summary>
        /// The rows of <c>[from, to)</c> as CSV, the form of the read route's CSV. The first page is read before anything
        /// is written, so what is known then is answered with a status and a text: failed blocks or batches (500), more
        /// rows than <c>TableSensors.MaxDownloadRows</c> (400), a store that cannot be read now (503). Past the first byte
        /// the same findings cut the connection off, so the browser shows a failed download and never a file that looks
        /// complete without being so.
        /// </summary>
        /// <param name="bound">False when the binding of the query reported an error (a time that is not one).</param>
        public async Task<IActionResult> DownloadAsync(HttpContext context, User user, string id, DateTime? from, DateTime? to, bool bound)
        {
            var token = context.RequestAborted;
            NoStore(context);

            if (Resolve(user, id, out var table) is { } refused)
                return refused;

            // After the access check, so an outsider gets the same 404 for every id.
            if (!bound || from is not { } fromTime || to is not { } toTime)
                return Refuse(StatusCodes.Status400BadRequest, RangeRequiredText);

            var fromUtc = Utc(fromTime);
            var toUtc = Utc(toTime);

            if (fromUtc >= toUtc)
                return Refuse(StatusCodes.Status400BadRequest, "From must be before To: the range is [From, To).");

            TableRows first;

            try
            {
                var (rows, error) = await ReadPageAsync(table.Id, fromUtc, toUtc, token);

                // The sensor was removed since it was resolved: answered as an unknown id. The read's text names the
                // sensor's path, which may by now be in a product the user cannot see; it is logged, never answered.
                if (error is not null)
                {
                    _logger.Debug($"A download of table sensor {table.Id} is answered 404: {error}");
                    return Refuse(StatusCodes.Status404NotFound, NotFoundText);
                }

                first = rows;
            }
            catch (TableBlockStoreException ex)
            {
                _logger.Debug($"A download of table sensor {table.Id} is answered 503: {ex.Message}");
                return StoreFault();
            }
            catch (TableReadChangedException ex)
            {
                // The merge committed hours under each plan of the read: the same request soon is answered.
                _logger.Info(ex.Message);
                return new StoreChangedResult();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new EmptyResult();
            }

            if (Incomplete(first) is { } damage)
                return Refuse(StatusCodes.Status500InternalServerError, $"The range cannot be downloaded whole: {damage}");

            if (first.RowsAtTimeOmitted)
                return Refuse(StatusCodes.Status400BadRequest, TooManyAtOneTime(first));

            // A first page at the limit that was cut (a row was left out) already shows a row past the limit.
            if (first.RowCount > _maxDownloadRows || (first.RowCount >= _maxDownloadRows && first.Truncated))
                return Refuse(StatusCodes.Status400BadRequest, TooMany());

            return new TableDownloadResult(this, user, table.Id, toUtc, first, FileName(table.FullPath, fromUtc, toUtc));
        }

        internal long MaxDownloadRows => _maxDownloadRows;

        /// <summary>
        /// Why a download may not go on (the access check of the first page, made again for a later one): the sensor is
        /// gone, is not a table sensor, or is in a product the user may not see now; null when it may.
        /// </summary>
        internal string AccessLost(User user, Guid sensorId) => _cache.GetSensor(sensorId) switch
        {
            null => "the sensor was removed",
            not TableSensorModel => "the sensor is not a table sensor",
            var sensor when user is null || !user.IsProductAvailable(sensor.Root.Id) => "the user may not see the sensor's product any more",
            _ => null,
        };

        /// <summary>
        /// One page of a download from <paramref name="from"/>: at most the text page of the read route, read again at
        /// <c>MaxReadRows</c> when one time has more rows than the page (so no row of that time is skipped). An error text
        /// when the read refused the request (the sensor was removed meanwhile).
        /// </summary>
        internal async Task<(TableRows Rows, string Error)> ReadPageAsync(Guid sensorId, DateTime from, DateTime to, CancellationToken token)
        {
            var page = await ReadAsync(sensorId, from, to, _pageRows, token);

            if (page.IsOk && page.Value.RowsAtTimeOmitted && _pageRows < _maxReadRows)
                page = await ReadAsync(sensorId, from, to, _maxReadRows, token);

            return page.IsOk ? (page.Value, null) : (null, page.Error);
        }

        // One read, in a turn of the shared gate: a turn per page, so a client that reads slowly does not hold a turn.
        private async Task<TaskResult<TableRows>> ReadAsync(Guid sensorId, DateTime from, DateTime to, int maxRows, CancellationToken token)
        {
            await _reads.WaitAsync(token);

            try
            {
                return await Task.Run(() => _blocks.Read(sensorId, from, to, maxRows, token), token);
            }
            finally
            {
                _reads.Release();
            }
        }

        internal static string Incomplete(TableRows rows) =>
            rows.BlocksFailed > 0 || rows.BatchesFailed > 0
                ? $"{rows.BlocksFailed} stored block(s) and {rows.BatchesFailed} batch(es) of it cannot be read, and their rows would be missing."
                : null;

        internal string TooMany() => $"The range holds more than {_maxDownloadRows:N0} rows (TableSensors.MaxDownloadRows); download a shorter range.";

        internal string TooManyAtOneTime(TableRows rows) =>
            $"One time of the range holds more than {_maxReadRows:N0} rows (TableSensors.MaxReadRows), more than one read returns; " +
            $"they cannot be downloaded whole ({(rows.NextFromTicks is { } next ? $"the time {TableRowsText.Time(next - 1)}" : "the last time of the range")}).";

        // As ExportHistory names a history file, with the characters that are not safe in a file name replaced.
        internal static string FileName(string fullPath, DateTime from, DateTime to)
        {
            var name = $"{fullPath.Replace('/', '_')}_from_{from:s}_to{to:s}.csv";
            var safe = new StringBuilder(name.Length);

            foreach (var c in name)
                safe.Append(char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0 ? '_' : c);

            return safe.ToString();
        }


        // === Common ===

        // The sensor of the id, if the user may see it and it is a table sensor; otherwise the answer.
        private IActionResult Resolve(User user, string id, out TableSensorModel table)
        {
            table = null;

            var sensor = Guid.TryParse(id, out var sensorId) ? _cache.GetSensor(sensorId) : null;

            // Unknown and not visible are one answer.
            if (sensor is null || user is null || !user.IsProductAvailable(sensor.Root.Id))
                return Refuse(StatusCodes.Status404NotFound, NotFoundText);

            if (sensor is not TableSensorModel model)
                return Refuse(StatusCodes.Status400BadRequest, NotATableText);

            table = model;
            return null;
        }

        private static IActionResult StoreFault() => new StoreFaultResult();

        // Every answer of both routes holds a product's data or says whether a sensor exists: no cache between the browser
        // and the server may keep one and hand it to another user.
        private static void NoStore(HttpContext context) => context.Response.Headers.CacheControl = "no-store";

        private static ContentResult Refuse(int status, string text) => new() { StatusCode = status, Content = text, ContentType = "text/plain; charset=utf-8" };

        private static DateTime Utc(DateTime time) => time.Kind switch
        {
            DateTimeKind.Local => time.ToUniversalTime(),
            _ => DateTime.SpecifyKind(time, DateTimeKind.Utc),
        };


        // 503 with Retry-After of a second: the store changed under every plan of a chart or of the first page of a download
        // (TableReadChangedException).
        internal sealed class StoreChangedResult : IActionResult
        {
            public const string Text = "The table store changed during the read (hours were merged meanwhile); try again.";

            public Task ExecuteResultAsync(ActionContext context)
            {
                context.HttpContext.Response.Headers.RetryAfter = "1";
                return Refuse(StatusCodes.Status503ServiceUnavailable, Text).ExecuteResultAsync(context);
            }
        }

        // 503 with Retry-After: the block store cannot be read now; the same request later is answered.
        internal sealed class StoreFaultResult : IActionResult
        {
            public const string Text = "The table block store cannot be read now.";

            public Task ExecuteResultAsync(ActionContext context)
            {
                context.HttpContext.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return Refuse(StatusCodes.Status503ServiceUnavailable, Text).ExecuteResultAsync(context);
            }
        }
    }


    /// <summary>
    /// The CSV of a download, page by page: the first page was read before the headers, the next ones are read as the
    /// previous is written, one page in memory at a time, the header line once. Each later page is written only after the
    /// user's access to the sensor's product is checked again. A finding past the first byte (failed blocks or batches,
    /// more rows than allowed, one time with more rows than a read returns, a store fault, the sensor gone, the access
    /// lost) aborts the connection and is logged.
    /// </summary>
    internal sealed class TableDownloadResult(TablePageService service, User user, Guid sensorId, DateTime to, TableRows first, string fileName) : IActionResult
    {
        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        // Taken (and cleared) by the execution: no page outlives its writing, the first one included.
        private TableRows _first = first;

        internal string FileName => fileName;

        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            var response = http.Response;
            var token = http.RequestAborted;

            var disposition = new ContentDispositionHeaderValue("attachment");
            disposition.SetHttpFileName(fileName);

            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/csv; charset=utf-8";
            response.Headers.ContentDisposition = disposition.ToString();

            var page = _first;
            _first = null;
            var header = true;
            long written = 0;

            try
            {
                while (true)
                {
                    await TableRowsText.WriteCsvAsync(response.BodyWriter, page, token, header);
                    header = false;
                    written += page.RowCount;

                    if (page.NextFromTicks is not { } next)
                        break;

                    // Written: let it go before the next page is read, which can be as large.
                    page = null;

                    var (rows, error) = await service.ReadPageAsync(sensorId, new DateTime(next, DateTimeKind.Utc), to, token);

                    if (error is not null)
                    {
                        Abort(http, $"the read refused the next page: {error}", written);
                        return;
                    }

                    // The check made before the first page holds for the first page only: the user's roles, or the
                    // sensor's product, may have changed since.
                    if (service.AccessLost(user, sensorId) is { } lost)
                    {
                        Abort(http, lost, written);
                        return;
                    }

                    if (TablePageService.Incomplete(rows) is { } damage)
                    {
                        Abort(http, damage, written);
                        return;
                    }

                    if (rows.RowsAtTimeOmitted)
                    {
                        Abort(http, service.TooManyAtOneTime(rows), written);
                        return;
                    }

                    if (written + rows.RowCount > service.MaxDownloadRows)
                    {
                        Abort(http, service.TooMany(), written);
                        return;
                    }

                    page = rows;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The browser went away.
            }
            catch (TableBlockStoreException ex)
            {
                Abort(http, $"the block store cannot be read now: {ex.Message}", written);
            }
            catch (TableReadChangedException ex)
            {
                Abort(http, $"the table store changed under every plan of the read: {ex.Message}", written);
            }
        }

        private void Abort(HttpContext http, string reason, long written)
        {
            _logger.Warn($"A download of table sensor {sensorId} ({fileName}) is cut off after {written:N0} rows: {reason}");
            http.Abort();
        }
    }
}
