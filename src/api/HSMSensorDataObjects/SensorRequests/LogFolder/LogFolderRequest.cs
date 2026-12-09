using System.ComponentModel;

namespace HSMSensorDataObjects.SensorRequests
{
    /// <summary>
    /// A module reports where it keeps its logs (#2118 part 4): the folder of the module <see cref="Module"/> on the
    /// computer <see cref="ComputerName"/>, both the collector's own. The server keeps it per product (the access key's),
    /// host and module, and reads the folder through the kinds the product's type names for the module.
    /// <see cref="BaseRequest.Path"/> names the module's node (<c>computer/module</c>, or the module alone without a
    /// computer name); a refusal is answered under it. A collector sends it in a request of its own: a server that does
    /// not know the command refuses the whole request. Members may be added later (the module's kinds, part 5); a server
    /// ignores members it does not know.
    /// </summary>
    public sealed class LogFolderRequest : CommandRequestBase
    {
        [DefaultValue((int)Command.LogFolder)]
        public override Command Type => Command.LogFolder;


        // The host: the collector's computer name; null when it has none (the folder is then the module's on every host
        // of the product).
        public string ComputerName { get; set; }

        public string Module { get; set; }

        // An absolute folder of the host, as the module writes it (D:\Logs\Api, /var/log/api).
        public string Folder { get; set; }
    }
}
