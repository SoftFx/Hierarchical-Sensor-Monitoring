using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.DataLayer;

namespace HSMServer.Core.LogSensors
{
    /// <summary>The state of the sensors from logs in its row of the configuration database (LogSensorState_).</summary>
    public sealed class DatabaseLogSensorStateStore(IDatabaseCore database) : ILogSensorStateStore
    {
        public LogSensorStateEntity Read() => database.GetLogSensorState();

        public void Write(LogSensorStateEntity entity) => database.PutLogSensorState(entity);
    }
}
