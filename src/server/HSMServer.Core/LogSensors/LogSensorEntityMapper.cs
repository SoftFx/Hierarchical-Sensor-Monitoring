using System.Linq;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.Model;

namespace HSMServer.Core.LogSensors
{
    public static class LogSensorEntityMapper
    {
        public static LogTypeSensorsEntity ToEntity(LogTypeSensors sensors) => new()
        {
            TypeName = sensors.TypeName,
            Revision = sensors.Revision,
            Definitions = [.. sensors.Definitions.Select(ToEntity)],
        };

        public static LogSensorDefinitionEntity ToEntity(LogSensorDefinition definition) => new()
        {
            Id = definition.Id,
            Name = definition.Name,
            Description = definition.Description,
            Filter = definition.Filter,
            Stat = (byte)definition.Stat,
            Field = definition.Field,
            Group = (byte)definition.Group,
            PeriodMinutes = definition.PeriodMinutes,
            WindowMinutes = definition.WindowMinutes,
            Unit = (int?)definition.Unit,
            AlertOperation = (byte?)definition.Alert?.Operation,
            AlertTarget = definition.Alert?.Target,
        };

        public static LogTypeSensors FromEntity(LogTypeSensorsEntity entity) =>
            new(entity.TypeName, [.. (entity.Definitions ?? []).Where(d => d is not null).Select(FromEntity)], entity.Revision);

        public static LogSensorDefinition FromEntity(LogSensorDefinitionEntity entity) => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Filter = entity.Filter,
            Stat = (LogSensorStat)entity.Stat,
            Field = entity.Field,
            Group = (LogSensorGroup)entity.Group,
            PeriodMinutes = entity.PeriodMinutes,
            WindowMinutes = entity.WindowMinutes,
            Unit = (Unit?)entity.Unit,
            Alert = entity.AlertOperation is { } operation && entity.AlertTarget is { } target ? new LogSensorAlert((LogSensorAlertOperation)operation, target) : null,
        };
    }
}
