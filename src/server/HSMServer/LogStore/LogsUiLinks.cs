using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace HSMServer.LogStore
{
    /// <summary>A link to the web UI (vmui) of one storage class, opened from a product or sensor page.</summary>
    public sealed record LogsUiLink(string Class, string Url);


    /// <summary>
    /// The links from HSM's pages to vmui (#2039, ADR-0026 point 23): one per storage class of the bundled store, at
    /// <c>/logs/&lt;class&gt;/select/vmui/</c> on HSM's own address (or the origin of the setting "VictoriaLogs address"), with the product's log names as the query, its tenant,
    /// and a time range. Only for the bundled store and a product whose logs are in use. The query only narrows what the
    /// reader sees: the read gate forces the reader's own filter on every request whatever the link says.
    /// </summary>
    // vmui (VictoriaLogs v1.55.0) routes in the URL's fragment: #/?query=..&g0.range_input=..&g0.end_input=..
    // &g0.relative_time=..&accountID=..&projectID=.. ; relative_time is a preset id (last_1_hour) or "none", the end is
    // written as vmui writes it (UTC, nanoseconds, Z).
    public sealed class LogsUiLinks
    {
        public const string RelativeLastHour = "last_1_hour";
        public const string RelativeLastDay = "last_24_hours";

        // The errors the product logs page counts and opens.
        public static readonly TimeSpan ErrorsRange = TimeSpan.FromHours(24);

        // A sensor page opens the hour before the sensor's last update and a few minutes after it.
        public static readonly TimeSpan SensorBefore = TimeSpan.FromHours(1);
        public static readonly TimeSpan SensorAfter = TimeSpan.FromMinutes(5);

        private readonly LogStoreOptions _options;
        private readonly ProductLogsService _model;
        private readonly Func<string> _address;


        /// <param name="address">
        /// The setting "VictoriaLogs address" (<see cref="HSMServer.ServerConfiguration.LogsUiConfig"/>), read for every
        /// link: an origin the links get as a prefix; empty, or a value it refuses, keeps them on HSM's own address.
        /// </param>
        public LogsUiLinks(LogStoreOptions options, ProductLogsService model, Func<string> address = null)
        {
            _options = options ?? LogStoreOptions.Off;
            _model = model;
            _address = address;
        }


        /// <summary>The product page: the last hour.</summary>
        public IReadOnlyList<LogsUiLink> ForProduct(Guid productId) => Links(productId, null);

        /// <summary>A sensor page: from an hour before the sensor's last update to five minutes after; the last hour when it has none.</summary>
        public IReadOnlyList<LogsUiLink> ForSensor(Guid productId, DateTime lastUpdateUtc) =>
            Links(productId, lastUpdateUtc > DateTime.MinValue.Add(SensorBefore) ? lastUpdateUtc : null);

        /// <summary>The errors of the last 24 hours in one class: of a module, or of the whole product (null).</summary>
        public LogsUiLink ForErrors(Guid productId, string className, string module) =>
            Links(productId, null, ErrorsRange, (module is null ? string.Empty : $" module:={LogsQlFilter.Quote(module)}") + $" {LogsQlFilter.Errors}")
                .FirstOrDefault(l => l.Class == className);


        /// <summary>The address of vmui of a class, on HSM's own origin.</summary>
        public static string Build(string className, string query, LogTenant tenant, DateTime? endUtc, TimeSpan range)
        {
            ArgumentException.ThrowIfNullOrEmpty(className);
            ArgumentException.ThrowIfNullOrEmpty(query);

            var url = new StringBuilder("/logs/").Append(Uri.EscapeDataString(className)).Append(LogGateQueryAddresses.UiPath)
                                                 .Append("#/?query=").Append(Uri.EscapeDataString(query))
                                                 .Append("&g0.range_input=").Append(Duration(range));

            url.Append(endUtc is { } end
                ? "&g0.end_input=" + Uri.EscapeDataString(VmuiTime(end)) + "&g0.relative_time=none"
                : "&g0.relative_time=" + (range == ErrorsRange ? RelativeLastDay : RelativeLastHour));

            return url.Append(CultureInfo.InvariantCulture, $"&accountID={tenant.AccountId}&projectID={tenant.ProjectId}").ToString();
        }


        private IReadOnlyList<LogsUiLink> Links(Guid productId, DateTime? lastUpdateUtc, TimeSpan? lastRange = null, string filter = null)
        {
            if (_options.Mode != LogStoreMode.Bundled || _model is null)
                return [];

            var view = _model.GetProduct(productId);

            if (!view.Success || !view.Value.Model.HasLogs)
                return [];

            var tenant = view.Value.Tenant;

            if (!_model.GetReadableNames([productId]).TryGetValue(tenant, out var names) || names.Count == 0)
                return [];

            var origin = HSMServer.ServerConfiguration.LogsUiConfig.Origin(_address?.Invoke(), out _);
            var end = lastUpdateUtc?.Add(SensorAfter);
            var range = lastUpdateUtc is null ? lastRange ?? TimeSpan.FromHours(1) : SensorBefore + SensorAfter;
            var links = new List<LogsUiLink>();

            foreach (var className in _options.Classes)
                if (_options.Find(className, tenant.AccountId, tenant.ProjectId) is { } target)
                    links.Add(new LogsUiLink(className, origin + Build(className, LogsQlFilter.NameFilter(target.NameField, target.StreamFields, names) + filter, tenant, end, range)));

            return links;
        }

        // vmui's own form of a duration: whole hours, minutes and seconds (1h, 1h5m).
        private static string Duration(TimeSpan range)
        {
            var text = new StringBuilder();
            var hours = (long)range.TotalHours;

            if (hours > 0)
                text.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('h');

            if (range.Minutes > 0)
                text.Append(range.Minutes.ToString(CultureInfo.InvariantCulture)).Append('m');

            if (range.Seconds > 0 || text.Length == 0)
                text.Append(range.Seconds.ToString(CultureInfo.InvariantCulture)).Append('s');

            return text.ToString();
        }

        // As vmui writes g0.end_input: 2026-12-05T14:05:00.000000000Z.
        private static string VmuiTime(DateTime utc) =>
            DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'000000Z'", CultureInfo.InvariantCulture);
    }
}
