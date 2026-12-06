using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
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

        // Lines of the class can be deleted by filter (step 8.7, D4): always in the bundled store; in an existing one where a
        // tenant has a delete login (each tenant says so in Tenants).
        public bool DeletionAvailable { get; init; }

        // The last sample of the class's instance (every 5 minutes); null before the first or while no store is configured.
        public LogStoreDiskDto Disk { get; init; }

        // The lines per day and the oldest day kept; only when asked (?hits=true), else null.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public LogStoreHitsDto Hits { get; init; }
    }


    /// <summary>The last sample of a class's instance: whether it answered and its disk as its /metrics gives it.</summary>
    public sealed record LogStoreDiskDto
    {
        public DateTime SampledAt { get; init; }

        public bool Available { get; init; }

        // How the sample's call went: ok, or the failure's kind (unreachable, timeout, unauthorized, ...). Never the
        // store's own message.
        public string Status { get; init; }

        public long? FreeBytes { get; init; }

        public long? TotalBytes { get; init; }

        // What the class's data takes on the disk (storage and index).
        public long? StoredBytes { get; init; }

        // The storage turned read-only (a full disk): the store refuses every write.
        public bool ReadOnly { get; init; }
    }


    /// <summary>
    /// The lines a class holds per UTC day over its retention (at most 400 days), every tenant added up, and the oldest day
    /// it still holds a line of. Kept for 10 minutes.
    /// </summary>
    public sealed record LogStoreHitsDto
    {
        // ok, partial (some tenants did not answer), unavailable, timeout, off.
        public string Status { get; init; }

        public DateTime From { get; init; }

        public DateTime To { get; init; }

        public DateTime ComputedAt { get; init; }

        // yyyy-MM-dd; null when the class holds no line.
        public string OldestDay { get; init; }

        public long TotalLines { get; init; }

        public IReadOnlyList<LogStoreDayHitsDto> Days { get; init; } = [];

        // "tenant: status" of each tenant that did not answer; never the store's message.
        public IReadOnlyList<string> Failures { get; init; } = [];
    }


    public sealed record LogStoreDayHitsDto
    {
        // yyyy-MM-dd (UTC).
        public string Day { get; init; }

        public long Lines { get; init; }
    }


    /// <summary>
    /// The volumes of the store over a window (#2043, D5: on demand): per class, the lines and bytes of the message per log
    /// name, application and log, largest first, with the product the name belongs to. Kept for 10 minutes per class and
    /// window.
    /// </summary>
    public sealed record LogVolumesDto
    {
        // 1h, 24h or 7d.
        public string Window { get; init; }

        // off, existing, bundled.
        public string Mode { get; init; }

        public IReadOnlyList<LogClassVolumesDto> Classes { get; init; } = [];
    }


    public sealed record LogClassVolumesDto
    {
        public string Name { get; init; }

        // ok, partial, unavailable, timeout, off.
        public string Status { get; init; }

        public DateTime From { get; init; }

        public DateTime To { get; init; }

        public DateTime ComputedAt { get; init; }

        // A tenant had more than the rows kept (1000 per tenant, the largest).
        public bool Truncated { get; init; }

        // "tenant: status" of each tenant that did not answer; never the store's message.
        public IReadOnlyList<string> Failures { get; init; } = [];

        public IReadOnlyList<LogVolumeDto> Volumes { get; init; } = [];
    }


    public sealed record LogVolumeDto
    {
        // "AccountID:ProjectID".
        public string Tenant { get; init; }

        // The value of the class's name field: any text a write login holder sent.
        public string Name { get; init; }

        public string Application { get; init; }

        public string Log { get; init; }

        public long Lines { get; init; }

        // The bytes of the message (sum_len(_msg)), not of the stored line.
        public long Bytes { get; init; }

        // The product the name belongs to in the tenant; null when it is attached to none.
        public Guid? ProductId { get; init; }

        public string ProductName { get; init; }
    }


    public sealed record LogStoreTenantDto
    {
        // "AccountID:ProjectID".
        public string Tenant { get; init; }

        public IReadOnlyList<string> StreamFields { get; init; } = [];

        // The tenant's lines can be deleted by filter: the bundled store, or an existing one with a delete login for it.
        public bool DeletionAvailable { get; init; }
    }


    // Built field by field from the options: a target's addresses and logins have no field here to land in.
    internal static class LogStoreDtoMapper
    {
        // disk: the last sample of a class (null: none); hits: the lines per day of a class, when asked.
        public static LogStoreDto ToDto(LogStoreOptions options, string readPath, Func<string, LogStoreDiskSample> disk = null,
            IReadOnlyDictionary<string, LogStoreClassHits> hits = null) => new()
        {
            Mode = ModeOf(options),
            ReadPath = readPath,
            DefaultClass = options.DefaultClass,
            Classes = [.. options.Classes.Select(name => ToDto(options.Targets.Where(t => t.ClassName == name).ToList(), disk?.Invoke(name),
                hits is not null && hits.TryGetValue(name, out var classHits) ? classHits : null))],
        };

        public static string ModeOf(LogStoreOptions options) => options.Mode switch
        {
            LogStoreMode.Existing => "existing",
            LogStoreMode.Bundled => "bundled",
            _ => "off",
        };

        public static string StatusOf(LogUsageStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

        public static string Day(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // The targets of one class, its default tenant first.
        private static LogStoreClassDto ToDto(IReadOnlyList<LogStoreTarget> targets, LogStoreDiskSample disk, LogStoreClassHits hits) => new()
        {
            Name = targets[0].ClassName,
            RetentionDays = targets[0].Retention?.TotalDays,
            MaxDisk = targets[0].MaxDisk,
            NameField = targets[0].NameField,
            StreamFields = [.. targets[0].StreamFields],
            Tenants = [.. targets.Select(t => new LogStoreTenantDto { Tenant = t.Tenant, StreamFields = [.. t.StreamFields], DeletionAvailable = t.CanDelete })],
            DeletionAvailable = targets.Any(t => t.CanDelete),
            Disk = disk is null ? null : new LogStoreDiskDto
            {
                SampledAt = disk.At,
                Available = disk.Available,
                Status = JsonNamingPolicy.CamelCase.ConvertName(disk.Status.ToString()),
                FreeBytes = disk.FreeBytes,
                TotalBytes = disk.TotalBytes,
                StoredBytes = disk.StoredBytes,
                ReadOnly = disk.ReadOnly,
            },
            Hits = hits is null ? null : new LogStoreHitsDto
            {
                Status = StatusOf(hits.Status),
                From = hits.FromUtc,
                To = hits.ToUtc,
                ComputedAt = hits.ComputedAt,
                OldestDay = hits.OldestDay is { } oldest ? Day(oldest) : null,
                TotalLines = hits.Days.Sum(d => d.Lines),
                Days = [.. hits.Days.Select(d => new LogStoreDayHitsDto { Day = Day(d.Day), Lines = d.Lines })],
                Failures = hits.Failures,
            },
        };
    }
}
