namespace HSMSensorDataObjects
{
    public enum Command
    {
        AddOrUpdateSensor,

        // A module's log folder (#2118 part 4): LogFolderRequest.
        LogFolder,
    }


    public abstract class CommandRequestBase : BaseRequest
    {
        public abstract Command Type { get; }
    }
}