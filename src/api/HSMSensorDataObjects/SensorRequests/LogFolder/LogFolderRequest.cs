using System.Collections.Generic;
using System.ComponentModel;

namespace HSMSensorDataObjects.SensorRequests
{
    /// <summary>
    /// A module reports where it keeps its logs (#2118 part 4): the folder of the module <see cref="Module"/> on the
    /// computer <see cref="ComputerName"/>, both the collector's own. The server keeps it per product (the access key's),
    /// host and module, and reads the folder through the kinds the product's type names for the module.
    /// <see cref="BaseRequest.Path"/> names the module's node (<c>computer/module</c>, or the module alone without a
    /// computer name); a refusal is answered under it. A collector sends it in a request of its own: a server that does
    /// not know the command refuses the whole request. Members may be added later; a server ignores members it does not
    /// know.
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

        /// <summary>
        /// The kinds the module declares for its logs (#2118 part 5, HSMSensorDataObjects 3.5.0): the module's whole
        /// declaration, which replaces the one it reported before. Null (and never empty) when it declares none: the
        /// collectors then omit the member from the wire, so a report without kinds is byte-identical to the one of a
        /// collector before it. A server before 3.5.0 ignores the member.
        /// </summary>
        public List<LogKindDeclaration> Kinds { get; set; }
    }


    /// <summary>
    /// A kind a module declares for its logs (#2118 part 5), shaped as a kind of a product type's tree together with the
    /// parsing it chooses: <see cref="Name"/> is the value of the field <c>kind</c> of its lines, <see cref="Mask"/> the
    /// files it reads under the module's folder, <see cref="StartPattern"/> and <see cref="Vrl"/> its parsing. The server
    /// checks it as it checks an administrator's kind and parsing, and refuses a bad kind alone.
    /// </summary>
    public sealed class LogKindDeclaration
    {
        // 1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit; once per report.
        public string Name { get; set; }

        // A file mask relative to the module's folder, valid on Linux and Windows, naming .log or .csv files (*.log, Core\*.log).
        public string Mask { get; set; }

        // Optional: the regular expression a record starts with (the lines up to the next match are one record); 1 to 2000 characters.
        public string StartPattern { get; set; }

        // Optional: VRL run on the kind's lines; at most 64 KiB, without the functions the agents deny.
        public string Vrl { get; set; }
    }
}
