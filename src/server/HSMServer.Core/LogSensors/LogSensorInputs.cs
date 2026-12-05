using System;
using System.Collections.Generic;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>A root product whose logs are in use, as the sensors from logs see it: its log names, each with its tenant.</summary>
    public sealed record LogSensorProduct(Guid ProductId, string Name, string ProductType, IReadOnlyList<(string Name, LogTenant Tenant)> LogNames);


    /// <summary>
    /// What the sensors from logs run on at a tick, read from the log model under one lock: the products, the log-based
    /// sensors of every type, the masking rules in force (of all types and of every type) and the types whose sensors' row
    /// cannot be read.
    /// </summary>
    public sealed record LogSensorInputs(
        IReadOnlyList<LogSensorProduct> Products,
        IReadOnlyDictionary<string, LogTypeSensors> TypeSensors,
        IReadOnlyList<LogMaskingRule> MaskingRules,
        IReadOnlyList<string> UnreadableTypes)
    {
        public static LogSensorInputs Empty { get; } = new([], new Dictionary<string, LogTypeSensors>(), [], []);
    }
}
