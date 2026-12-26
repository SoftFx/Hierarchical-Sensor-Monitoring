using System;
using HSMServer.Core.LogSensors;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    internal static class LogSensorsDtoMapper
    {
        public static ProductLogStreamDto ToDto((string Module, string Kind, string Class, string Tenant, DateTime Seen, DateTime? LastLine) stream) => new()
        {
            Module = stream.Module,
            Kind = stream.Kind,
            Class = stream.Class,
            Tenant = stream.Tenant,
            Seen = stream.Seen,
            LastLine = stream.LastLine,
        };

        public static ProductLogSensorJobDto ToDto(LogSensorJobStatus job) => new()
        {
            Class = job.Class,
            Tenant = job.Tenant,
            Names = job.Names,
            PostedUpTo = job.PostedUpTo,
            LastError = job.LastError,
            NextAttempt = job.NextAttempt,
        };
    }
}
