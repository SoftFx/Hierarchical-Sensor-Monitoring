using HSMSensorDataObjects.SensorRequests;
using System;
using System.Collections.Generic;

namespace HSMDataCollector.Core
{
    /// <summary>
    /// Optional collector capability (#2118): the module says where it keeps its logs. Kept apart from
    /// <see cref="IDataCollector"/> so external implementations of that interface stay compatible; <see cref="DataCollector"/>
    /// implements it.
    /// </summary>
    public interface ILogFolderCollector
    {
        /// <summary>
        /// Reports the log folder of this collector's module (<see cref="CollectorOptions.Module"/>) on this computer
        /// (<see cref="CollectorOptions.ComputerName"/>) to the HSM server, which keeps it per product, host and module and
        /// shows it on the product's logs page. HSM reads the folder only on a host whose agent allows it (the host's own
        /// list of folders) and only the files the product type's kinds of the module name. Needs an HSM server that takes
        /// log folder reports: later than 3.46.0.
        /// <para>
        /// The folder is sent at every Start and, while the collector starts or runs, at once; the last folder reported
        /// wins. It goes in a request of its own, apart from the registrations and the values: a server that does not take
        /// it costs the report and nothing else. A 4xx (the answer of a server that does not know the report) is final and
        /// logged. After a 5xx or no answer the report is sent again in 15 s, then twice as long each time, up to 30 min,
        /// and each status is logged once. Stop does not wait for a retry; the next Start sends the folder again.
        /// </para>
        /// <para>
        /// Which host reads the folder follows <see cref="CollectorOptions.ComputerName"/>: the host whose name equals it
        /// (compared case-insensitively; the agent on Linux compares the first label of its host name too). Without a
        /// computer name the report names no host, and every host of the product reads the folder. A computer name that is
        /// not this machine's host name (a display label such as <c>Billing server</c> or <c>Prod-EU-1</c>) means no host
        /// reads the folder; one that is not a host name at all (a space, or another character outside
        /// <c>A-Z a-z 0-9 . _ -</c>) makes the server refuse the report, which is logged. Set the computer name to the
        /// machine's host name, or leave it unset, for the folder to be read.
        /// </para>
        /// <para>
        /// Returns false, and says why in the collector's errors (the log and the <c>Collector errors</c> sensor), when the
        /// collector has no module, the folder is null or blank, or the collector is disposed; the folder reported before
        /// is kept. Never throws. May be called from any thread, in any state of the collector.
        /// </para>
        /// </summary>
        /// <param name="folder">An absolute folder of this computer, as the module writes its logs into it
        /// (<c>D:\Logs\Api</c>, <c>/var/log/api</c>). The server refuses a folder that is not absolute or not printable ASCII.</param>
        bool ReportLogFolder(string folder);

        /// <summary>
        /// Reports the log folder as <see cref="ReportLogFolder(string)"/> does, together with the kinds of logs the module
        /// declares in it (#2118 part 5b): the module's whole declaration, sent in the same report, which replaces the one
        /// it reported before. Without kinds (null or empty) the call declares none, as <see cref="ReportLogFolder(string)"/>
        /// does, and the report carries none; the last call wins, so it also takes back the kinds declared before.
        /// <para>
        /// The kinds are copied at the call, in their order: changing the objects afterwards changes nothing sent. Only an
        /// obviously broken kind is refused here: a null kind, or a kind whose name or mask is null or blank. The whole call
        /// is then refused (false, the reason in the collector's errors), and the folder and kinds reported before are kept.
        /// Everything else is the server's to check (the name's characters, the mask, the start pattern, the VRL, the caps):
        /// it takes the folder and the kinds that pass, refuses each bad kind alone and says so in its answer, which the
        /// collector logs. Nothing is normalized: an empty <see cref="LogKindDeclaration.StartPattern"/> or
        /// <see cref="LogKindDeclaration.Vrl"/> is sent empty, a null one as null (none).
        /// </para>
        /// <para>
        /// The server stores and shows the declared kinds and reads the module's files through them. Never throws (an
        /// enumeration of <paramref name="kinds"/> that throws refuses the call). May be called from any thread, in any state
        /// of the collector.
        /// </para>
        /// </summary>
        /// <param name="folder">As for <see cref="ReportLogFolder(string)"/>.</param>
        /// <param name="kinds">The kinds the module declares, in the order to send them; null or empty for none.</param>
        bool ReportLogFolder(string folder, IEnumerable<LogKindDeclaration> kinds);
    }


    public static class LogFolderExtensions
    {
        /// <summary>
        /// Reports the module's log folder on a collector that has the <see cref="ILogFolderCollector"/> capability (every
        /// <see cref="DataCollector"/>). See <see cref="ILogFolderCollector.ReportLogFolder(string)"/>.
        /// </summary>
        /// <exception cref="NotSupportedException"><paramref name="collector"/> is another implementation of <see cref="IDataCollector"/>.</exception>
        public static bool ReportLogFolder(this IDataCollector collector, string folder)
        {
            if (collector == null)
                throw new ArgumentNullException(nameof(collector));

            if (collector is ILogFolderCollector logs)
                return logs.ReportLogFolder(folder);

            throw new NotSupportedException($"{collector.GetType().FullName} does not implement {nameof(ILogFolderCollector)}: log folder reports need the DataCollector of this package.");
        }

        /// <summary>
        /// Reports the module's log folder and the kinds it declares on a collector that has the
        /// <see cref="ILogFolderCollector"/> capability (every <see cref="DataCollector"/>). See
        /// <see cref="ILogFolderCollector.ReportLogFolder(string, IEnumerable{LogKindDeclaration})"/>.
        /// </summary>
        /// <exception cref="NotSupportedException"><paramref name="collector"/> is another implementation of <see cref="IDataCollector"/>.</exception>
        public static bool ReportLogFolder(this IDataCollector collector, string folder, IEnumerable<LogKindDeclaration> kinds)
        {
            if (collector == null)
                throw new ArgumentNullException(nameof(collector));

            if (collector is ILogFolderCollector logs)
                return logs.ReportLogFolder(folder, kinds);

            throw new NotSupportedException($"{collector.GetType().FullName} does not implement {nameof(ILogFolderCollector)}: log folder reports need the DataCollector of this package.");
        }
    }
}
