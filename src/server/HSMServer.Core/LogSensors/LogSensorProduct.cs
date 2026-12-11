using System;
using System.Collections.Generic;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>A root product whose logs are in use, as the sensors from logs see it: its log names, each with its tenant.</summary>
    public sealed record LogSensorProduct(Guid ProductId, string Name, IReadOnlyList<(string Name, LogTenant Tenant)> LogNames);
}
