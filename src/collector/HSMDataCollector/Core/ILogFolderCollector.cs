using System;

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
        /// list of folders) and only the files the product type's kinds of the module name.
        /// <para>
        /// The folder is sent at every Start and, while the collector starts or runs, at once; the last folder reported
        /// wins. It goes in a request of its own: a server that does not know the report refuses it, which is logged, and
        /// nothing else is lost.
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
    }


    public static class LogFolderExtensions
    {
        /// <summary>
        /// Reports the module's log folder on a collector that has the <see cref="ILogFolderCollector"/> capability (every
        /// <see cref="DataCollector"/>). See <see cref="ILogFolderCollector.ReportLogFolder"/>.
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
    }
}
