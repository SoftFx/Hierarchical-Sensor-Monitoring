using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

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

        // In the answer of a save only: the sensors the log store could not check in time (away, busy, slow), saved unchecked;
        // their runs report what the store says then. Absent when every sensor was checked.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string> Unchecked { get; init; }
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


    /// <summary>
    /// The sensors from logs of a product: its type's definitions, the streams found in its logs, and the jobs that read
    /// them with how they ran. Running is false while no log store is configured (nothing reads the logs).
    /// </summary>
    public sealed record ProductLogSensorsDto
    {
        public Guid ProductId { get; init; }

        public bool Running { get; init; }

        // The product's type and its log-based sensors; null while the product has no type.
        public LogTypeSensorsDto TypeSensors { get; init; }

        public IReadOnlyList<ProductLogStreamDto> Streams { get; init; }

        public IReadOnlyList<ProductLogSensorJobDto> Jobs { get; init; }
    }


    /// <summary>A stream of a product's logs: posted under .logs/&lt;application&gt;/&lt;log&gt;.</summary>
    public sealed record ProductLogStreamDto
    {
        public string Application { get; init; }

        public string Log { get; init; }

        public string Class { get; init; }

        public string Tenant { get; init; }

        // The end of the last window with a line of the stream.
        public DateTime Seen { get; init; }

        public DateTime? LastLine { get; init; }
    }


    /// <summary>A job that reads a product's logs: "streams", "credentials" or "definition" (of DefinitionId).</summary>
    public sealed record ProductLogSensorJobDto
    {
        public string Kind { get; init; }

        public string Class { get; init; }

        public string Tenant { get; init; }

        public string DefinitionId { get; init; }

        // The product's log names the job reads.
        public IReadOnlyList<string> Names { get; init; }

        // The end of the last window the job posted; null before its first.
        public DateTime? PostedUpTo { get; init; }

        // The last error of the job or of its class and tenant, and when it is asked again; null while it runs.
        public string LastError { get; init; }

        public DateTime? NextAttempt { get; init; }
    }


    public sealed record SetLogProductTypeSensorsRequestDto
    {
        public IReadOnlyList<LogSensorDefinitionDto> Sensors { get; init; }

        // The revision the sensors were read at; a newer stored one answers 409. Null: no check.
        public long? ExpectedRevision { get; init; }
    }
}
