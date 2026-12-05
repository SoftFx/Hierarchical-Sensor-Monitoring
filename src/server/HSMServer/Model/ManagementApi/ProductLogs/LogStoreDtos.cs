using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogStore;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// The store of product logs as this server is set up for it (#2043): what the admin page shows of it. No address,
    /// login, user part or secret is part of it.
    /// </summary>
    public sealed record LogStoreDto
    {
        // "off", "existing", "bundled".
        public string Mode { get; init; }

        // How readers outside HSM reach the store, as the log catalog says: "store", "gate" (the bundled store, through
        // HSM's read gate), "none", "off" (no store).
        public string ReadPath { get; init; }

        // The class of lines no route picks: the first of the settings; null while no store is configured.
        public string DefaultClass { get; init; }

        public IReadOnlyList<LogStoreClassDto> Classes { get; init; } = [];
    }


    public sealed record LogStoreClassDto
    {
        public string Name { get; init; }

        // How long the store keeps the class's lines; null when unknown.
        public double? RetentionDays { get; init; }

        // The disk the class's store may take before it drops its oldest days, as set (50GiB); null when unknown (an
        // existing store).
        public string MaxDisk { get; init; }

        // The field the class's lines carry the log name in.
        public string NameField { get; init; }

        // The stream fields of the class's default tenant (the first); each tenant's own are in Tenants.
        public IReadOnlyList<string> StreamFields { get; init; } = [];

        public IReadOnlyList<LogStoreTenantDto> Tenants { get; init; } = [];

        // Deletion of lines by filter (step 8.7); not offered yet, so always false.
        public bool DeletionAvailable { get; init; }
    }


    public sealed record LogStoreTenantDto
    {
        // "AccountID:ProjectID".
        public string Tenant { get; init; }

        public IReadOnlyList<string> StreamFields { get; init; } = [];
    }


    // Built field by field from the options: a target's addresses and logins have no field here to land in.
    internal static class LogStoreDtoMapper
    {
        public static LogStoreDto ToDto(LogStoreOptions options, string readPath) => new()
        {
            Mode = options.Mode switch
            {
                LogStoreMode.Existing => "existing",
                LogStoreMode.Bundled => "bundled",
                _ => "off",
            },
            ReadPath = readPath,
            DefaultClass = options.DefaultClass,
            Classes = [.. options.Classes.Select(name => ToDto(options.Targets.Where(t => t.ClassName == name).ToList()))],
        };

        // The targets of one class, its default tenant first.
        private static LogStoreClassDto ToDto(IReadOnlyList<LogStoreTarget> targets) => new()
        {
            Name = targets[0].ClassName,
            RetentionDays = targets[0].Retention?.TotalDays,
            MaxDisk = targets[0].MaxDisk,
            NameField = targets[0].NameField,
            StreamFields = [.. targets[0].StreamFields],
            Tenants = [.. targets.Select(t => new LogStoreTenantDto { Tenant = t.Tenant, StreamFields = [.. t.StreamFields] })],
            DeletionAvailable = false,
        };
    }
}
