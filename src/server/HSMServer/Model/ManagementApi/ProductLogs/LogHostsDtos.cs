using System;
using System.Collections.Generic;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// The health of every product's hosts in one list (#2043, step 8.6, D6: the configuration state only, before step 5):
    /// one row per host that reports its host configuration, filtered and paged. Total: the rows the filters match.
    /// </summary>
    public sealed record LogHostsListDto
    {
        public int Total { get; init; }

        public int Offset { get; init; }

        public int Limit { get; init; }

        public IReadOnlyList<LogHostsListItemDto> Hosts { get; init; } = [];
    }


    public sealed record LogHostsListItemDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        // The path of the agent's sensors under the product.
        public string Host { get; init; }

        // How a person knows the host (#2118): its name, else the path above when the agent does not say its name.
        public string Name { get; init; }

        // linux or windows: the platform whose configuration has the version the host reports; null when none has it.
        public string Platform { get; init; }

        // The version the host reports.
        public string Version { get; init; }

        // The version the server composes now for the host's platform; null when it composes none.
        public string CurrentVersion { get; init; }

        public bool Applied { get; init; }

        // current (the version composed now, applied), behind (an older version, applied), notApplied (the host could
        // not apply it), unknown (the host reports no version).
        public string State { get; init; }

        // The configuration of the host's platform: composed, storeOff, nothingToSend or refused; null when the platform
        // is unknown.
        public string Configuration { get; init; }

        // What the host reports it could not apply; text the agent sent.
        public string Problem { get; init; }

        // The status of the host's Configuration sensor.
        public string Status { get; init; }

        // The sources of the platform's configuration that were left out, and why.
        public IReadOnlyList<LogHostSkippedSourceDto> SkippedSources { get; init; } = [];

        // The sources the host reports in a state other than ok (#2101: error when Vector does not read the source or one
        // of its containers), with the host's text: the file, the container or the reason.
        public IReadOnlyList<LogHostSourceProblemDto> SourceProblems { get; init; } = [];

        // The host's line about its local Vector folder (#2118 part 8), a configuration made by hand on the host that HSM does
        // not manage: "Local Vector config on this host: N files, valid. Not managed by HSM." or the error; null when the
        // agent sends none (an agent older than the folder).
        public string LocalConfig { get; init; }

        // Whether the local folder validates with HSM's configuration; null with LocalConfig.
        public bool? LocalConfigValid { get; init; }

        // When the host last reported.
        public DateTime LastSeen { get; init; }
    }


    public sealed record LogHostSourceProblemDto
    {
        // The component id the host reports the source by.
        public string ComponentId { get; init; }

        // The source it is, when the server's configuration has it; null otherwise.
        public string SourceId { get; init; }

        // The state the host reports: error, line too long, deletion off, …
        public string State { get; init; }

        // The host's text for it: the file, the container or the reason.
        public string Detail { get; init; }
    }


    public sealed record LogHostSkippedSourceDto
    {
        public string SourceId { get; init; }

        public string Reason { get; init; }
    }
}
