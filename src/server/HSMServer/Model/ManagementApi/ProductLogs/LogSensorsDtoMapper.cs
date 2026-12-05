using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogSensors;
using HSMServer.Core.Model;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    internal static class LogSensorsDtoMapper
    {
        private static readonly Dictionary<LogSensorStat, string> Stats = new()
        {
            [LogSensorStat.Count] = "count",
            [LogSensorStat.Sum] = "sum",
            [LogSensorStat.Min] = "min",
            [LogSensorStat.Max] = "max",
            [LogSensorStat.Avg] = "avg",
            [LogSensorStat.Rate] = "rate",
        };

        private static readonly Dictionary<LogSensorGroup, string> Groups = new()
        {
            [LogSensorGroup.Stream] = "stream",
            [LogSensorGroup.Product] = "product",
        };

        private static readonly Dictionary<LogSensorAlertOperation, string> Operations = new()
        {
            [LogSensorAlertOperation.GreaterThan] = ">",
            [LogSensorAlertOperation.GreaterThanOrEqual] = ">=",
            [LogSensorAlertOperation.LessThan] = "<",
            [LogSensorAlertOperation.LessThanOrEqual] = "<=",
            [LogSensorAlertOperation.Equal] = "=",
            [LogSensorAlertOperation.NotEqual] = "!=",
        };


        public static LogTypeSensorsDto ToDto(LogTypeSensors sensors) => new()
        {
            ProductType = sensors.TypeName,
            Revision = sensors.Revision,
            Sensors = [.. sensors.Definitions.Select(ToDto)],
        };

        public static ProductLogStreamDto ToDto((string Application, string Log, string Class, string Tenant, DateTime Seen, DateTime? LastLine) stream) => new()
        {
            Application = stream.Application,
            Log = stream.Log,
            Class = stream.Class,
            Tenant = stream.Tenant,
            Seen = stream.Seen,
            LastLine = stream.LastLine,
        };

        public static ProductLogSensorJobDto ToDto(LogSensorJobStatus job) => new()
        {
            Kind = job.Kind switch
            {
                LogSensorJobKind.Streams => "streams",
                LogSensorJobKind.Credentials => "credentials",
                _ => "definition",
            },
            Class = job.Class,
            Tenant = job.Tenant,
            DefinitionId = job.DefinitionId,
            Names = job.Names,
            PostedUpTo = job.PostedUpTo,
            LastError = job.LastError,
            NextAttempt = job.NextAttempt,
        };

        public static LogSensorDefinitionDto ToDto(LogSensorDefinition definition) => new()
        {
            Id = definition.Id,
            Name = definition.Name,
            Description = definition.Description,
            Filter = definition.Filter,
            Stat = Stats.GetValueOrDefault(definition.Stat),
            Field = definition.Field,
            Group = Groups.GetValueOrDefault(definition.Group),
            PeriodMinutes = definition.PeriodMinutes,
            WindowMinutes = definition.WindowMinutes,
            Unit = definition.Unit?.ToString(),
            Alert = definition.Alert is { } alert ? new LogSensorAlertDto { Operation = Operations.GetValueOrDefault(alert.Operation), Target = alert.Target } : null,
        };

        /// <summary>The definitions of a request; a missing group is "stream", a missing window the period, an empty filter, field or unit none.</summary>
        public static IReadOnlyList<LogSensorDefinition> ToModel(IReadOnlyList<LogSensorDefinitionDto> sensors, ProductLogsDtoMapper.Errors errors)
        {
            var result = new List<LogSensorDefinition>();

            for (var i = 0; i < (sensors?.Count ?? 0); i++)
            {
                var dto = sensors[i];
                var key = $"sensors[{i}]";

                if (dto is null)
                {
                    errors.Add(key, "A log-based sensor is required.");
                    continue;
                }

                var valid = true;

                if (!TryParse(Stats, dto.Stat, out var stat))
                {
                    errors.Add($"{key}.stat", $"One of {Names(Stats)}.");
                    valid = false;
                }

                var group = LogSensorGroup.Stream;

                if (!string.IsNullOrEmpty(dto.Group) && !TryParse(Groups, dto.Group, out group))
                {
                    errors.Add($"{key}.group", $"One of {Names(Groups)}.");
                    valid = false;
                }

                Unit? unit = null;

                if (!string.IsNullOrEmpty(dto.Unit))
                {
                    if (Enum.TryParse<Unit>(dto.Unit, true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(dto.Unit, out _))
                        unit = parsed;
                    else
                    {
                        errors.Add($"{key}.unit", $"One of {string.Join(", ", Enum.GetNames<Unit>().Select(n => $"'{n}'"))}.");
                        valid = false;
                    }
                }

                LogSensorAlert alert = null;

                if (dto.Alert is { } alertDto)
                {
                    if (TryParse(Operations, alertDto.Operation, out var operation))
                        alert = new LogSensorAlert(operation, alertDto.Target);
                    else
                    {
                        errors.Add($"{key}.alert.operation", $"One of {Names(Operations)}.");
                        valid = false;
                    }
                }

                if (!valid)
                    continue;

                result.Add(new LogSensorDefinition
                {
                    Id = string.IsNullOrEmpty(dto.Id) ? null : dto.Id,
                    Name = dto.Name,
                    Description = string.IsNullOrEmpty(dto.Description) ? null : dto.Description,
                    Filter = string.IsNullOrWhiteSpace(dto.Filter) ? null : dto.Filter,
                    Stat = stat,
                    Field = string.IsNullOrEmpty(dto.Field) ? null : dto.Field,
                    Group = group,
                    PeriodMinutes = dto.PeriodMinutes,
                    WindowMinutes = dto.WindowMinutes ?? dto.PeriodMinutes,
                    Unit = unit,
                    Alert = alert,
                });
            }

            return result;
        }


        private static bool TryParse<T>(Dictionary<T, string> names, string text, out T value) where T : struct
        {
            foreach (var (key, name) in names)
                if (string.Equals(name, text?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    value = key;
                    return true;
                }

            value = default;
            return false;
        }

        private static string Names<T>(Dictionary<T, string> names) => string.Join(", ", names.Values.Select(n => $"'{n}'"));
    }
}
