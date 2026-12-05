using System;
using System.Collections.Generic;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // The wire shapes of the sensors from logs (#2041). Enumerations are camelCase strings.


    /// <summary>The log-based sensors of a product type, replaced as a whole.</summary>
    public sealed record LogTypeSensorsDto
    {
        public string ProductType { get; init; }

        public IReadOnlyList<LogSensorDefinitionDto> Sensors { get; init; }

        // Changes with every save; pass it as expectedRevision to refuse a change made over a newer one.
        public long Revision { get; init; }
    }


    /// <summary>
    /// A log-based sensor: a statistic of the lines its LogsQL filter selects, over a window that ends at every period
    /// boundary, per stream (application and log) or per product.
    /// </summary>
    public sealed record LogSensorDefinitionDto
    {
        // Given by the server when missing ("sensor-N"); keeps the sensor's state across a rename.
        public string Id { get; init; }

        // The last segment of the sensor's path: .logs/<application>/<log>/<name>, or .logs/<name> for group "product".
        public string Name { get; init; }

        public string Description { get; init; }

        // A LogsQL filter: no pipe ('|') and no _time filter outside quotes, at most 4 KB. Empty: every line.
        public string Filter { get; init; }

        // "count" (no field), "sum", "min", "max", "avg" (a numeric field), "rate" (lines per second, or the field's sum per second).
        public string Stat { get; init; }

        public string Field { get; init; }

        // "stream" (default) or "product".
        public string Group { get; init; }

        // 1..60.
        public int PeriodMinutes { get; init; }

        // From the period to 1440; default: the period.
        public int? WindowMinutes { get; init; }

        // An HSM sensor unit, for example "Count", "Milliseconds", "bytes".
        public string Unit { get; init; }

        // When set, a value that meets the condition is posted with the Error status, and the sensor is created with the
        // default alert "status changed to Error".
        public LogSensorAlertDto Alert { get; init; }
    }


    public sealed record LogSensorAlertDto
    {
        // ">", ">=", "<", "<=", "=", "!=".
        public string Operation { get; init; }

        public double Target { get; init; }
    }


    public sealed record SetLogProductTypeSensorsRequestDto
    {
        public IReadOnlyList<LogSensorDefinitionDto> Sensors { get; init; }

        // The revision the sensors were read at; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }
}
