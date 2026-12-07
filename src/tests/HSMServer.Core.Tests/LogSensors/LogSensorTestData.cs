using System;
using System.Collections.Generic;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>The stores, products and rows the tests of the sensors from logs share.</summary>
    internal static class LogSensorTestData
    {
        public static readonly LogTenant Tenant = new(0, 0);

        public static LogStoreTarget Target(string storageClass = "standard", uint account = 0, uint project = 0, TimeSpan? retention = null, string ui = null) => new()
        {
            ClassName = storageClass,
            WriteUri = new Uri($"https://logs.example.com/{storageClass}"),
            AccountId = account,
            ProjectId = project,
            StreamFields = LogStoreOptions.BundledStreamFields,
            NameField = LogStoreOptions.BundledNameField,
            ReadUri = new Uri($"http://logs-{storageClass}:9428"),
            UiUri = ui is null ? null : new Uri(ui),
            IsBundled = false,
            Retention = retention,
        };

        public static LogStoreOptions Store(params LogStoreTarget[] targets) =>
            new() { Mode = LogStoreMode.Existing, Targets = targets.Length == 0 ? [Target()] : targets };

        public static LogSensorProduct Product(Guid id, string name, string type = null, params (string Name, LogTenant Tenant)[] extra)
        {
            var names = new List<(string, LogTenant)> { (name, Tenant) };
            names.AddRange(extra);
            return new LogSensorProduct(id, name, type, names);
        }

        public static LogSensorDefinition Definition(string name, LogSensorStat stat = LogSensorStat.Count, string field = null,
            LogSensorGroup group = LogSensorGroup.Stream, int period = 5, int window = 5, LogSensorAlert alert = null, string id = null) => new()
        {
            Id = id ?? name.ToLowerInvariant().Replace(' ', '-'),
            Name = name,
            Filter = "level:error",
            Stat = stat,
            Field = field,
            Group = group,
            PeriodMinutes = period,
            WindowMinutes = window,
            Alert = alert,
        };

        public static LogSensorInputs Inputs(IReadOnlyList<LogSensorProduct> products, params (string Type, LogSensorDefinition[] Definitions)[] types)
        {
            var sensors = new Dictionary<string, LogTypeSensors>(StringComparer.Ordinal);

            foreach (var (type, definitions) in types)
                sensors[type] = new LogTypeSensors(type, definitions, 1);

            return new LogSensorInputs(products, sensors, [], []);
        }

        public static IReadOnlyDictionary<string, string> Row(params (string Key, string Value)[] cells)
        {
            var row = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (key, value) in cells)
                row[key] = value;

            return row;
        }

        // A null bytes leaves the column out, as a store that does not answer it.
        public static IReadOnlyDictionary<string, string> StreamRow(string name, string application, string log, long lines, string last = null, long failed = 0,
            string bytes = "0")
        {
            var row = (Dictionary<string, string>)Row(("product", name), ("application", application), ("log", log), ("lines", lines.ToString()), ("last", last ?? ""),
                ("rule_failed", failed.ToString()), ("masking_failed", "0"));

            if (bytes is not null)
                row["bytes"] = bytes;

            return row;
        }
    }
}
