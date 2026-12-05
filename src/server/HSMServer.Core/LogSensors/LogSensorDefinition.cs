using System.Collections.Generic;
using HSMServer.Core.Model;

namespace HSMServer.Core.LogSensors
{
    /// <summary>The statistic a log-based sensor posts over the lines its filter selects in a window (#2041).</summary>
    public enum LogSensorStat : byte
    {
        // Lines; an Integer sensor. No field.
        Count = 0,

        // Of the numeric field over the lines that carry it; a Double sensor.
        Sum = 1,
        Min = 2,
        Max = 3,
        Avg = 4,

        // Lines per second over the window; with a field, the field's sum per second. A Double sensor.
        Rate = 5,
    }


    /// <summary>What a log-based sensor is posted for: each stream (application and log) of a product, or the product.</summary>
    public enum LogSensorGroup : byte
    {
        Stream = 0,
        Product = 1,
    }


    public enum LogSensorAlertOperation : byte
    {
        GreaterThan = 0,
        GreaterThanOrEqual = 1,
        LessThan = 2,
        LessThanOrEqual = 3,
        Equal = 4,
        NotEqual = 5,
    }


    /// <summary>
    /// The condition under which the server posts a log-based sensor's value with the Error status. The sensor gets the
    /// default alert "status changed to Error" when it is created; the condition itself is the server's, not an alert's.
    /// </summary>
    public sealed record LogSensorAlert(LogSensorAlertOperation Operation, double Target)
    {
        public bool IsMet(double value) => Operation switch
        {
            LogSensorAlertOperation.GreaterThan => value > Target,
            LogSensorAlertOperation.GreaterThanOrEqual => value >= Target,
            LogSensorAlertOperation.LessThan => value < Target,
            LogSensorAlertOperation.LessThanOrEqual => value <= Target,
            LogSensorAlertOperation.Equal => value == Target,
            _ => value != Target,
        };

        public string Symbol => Operation switch
        {
            LogSensorAlertOperation.GreaterThan => ">",
            LogSensorAlertOperation.GreaterThanOrEqual => ">=",
            LogSensorAlertOperation.LessThan => "<",
            LogSensorAlertOperation.LessThanOrEqual => "<=",
            LogSensorAlertOperation.Equal => "=",
            _ => "!=",
        };
    }


    /// <summary>
    /// A log-based sensor of a product type (#2041, owner decision 3): a structured statistics query, never a free LogsQL
    /// pipe, so that no value from the logs reaches HSM. Run on its period over the window that ends at each period
    /// boundary, against the lines of every product of the type; posted under <c>.logs/&lt;application&gt;/&lt;log&gt;/&lt;Name&gt;</c>
    /// (group stream) or <c>.logs/&lt;Name&gt;</c> (group product).
    /// </summary>
    public sealed record LogSensorDefinition
    {
        public string Id { get; init; }

        public string Name { get; init; }

        public string Description { get; init; }

        // A LogsQL filter (no pipe, no time filter): the lines the statistic is taken over; empty: every line.
        public string Filter { get; init; }

        public LogSensorStat Stat { get; init; }

        public string Field { get; init; }

        public LogSensorGroup Group { get; init; }

        public int PeriodMinutes { get; init; }

        public int WindowMinutes { get; init; }

        public Unit? Unit { get; init; }

        public LogSensorAlert Alert { get; init; }


        public bool IsInteger => Stat == LogSensorStat.Count;
    }


    /// <summary>The log-based sensors of a product type, replaced as a whole; stored in their own row.</summary>
    public sealed record LogTypeSensors(string TypeName, IReadOnlyList<LogSensorDefinition> Definitions, long Revision)
    {
        public static LogTypeSensors Empty(string typeName) => new(typeName, [], 0);
    }
}
