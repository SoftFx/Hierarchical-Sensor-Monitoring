using System;
using System.Collections.Generic;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// What to delete from the log store (#2043, step 8.7, D4). Exactly one of productId (the product's log names, each in
    /// its tenant) and name (one value of the name field, in tenant or in every tenant) is required. The server builds the
    /// filter itself: names AND application AND log AND _time AND (extra).
    /// </summary>
    public record LogDeletionRequestDto
    {
        // A root product: its own name and the names it was given, each in its tenant.
        public Guid? ProductId { get; init; }

        // One value of the name field, as the store holds it (a name of a deleted product, or one attached to none).
        public string Name { get; init; }

        // The tenant of name, "AccountID:ProjectID"; omitted: every tenant. Not used with productId.
        public string Tenant { get; init; }

        // One storage class; omitted: every class.
        public string StorageClass { get; init; }

        // Exact values of the stream's application and log; omitted: any.
        public string Application { get; init; }

        public string Log { get; init; }

        // The window [from, to), rounded down to whole seconds. Omitted from: the oldest line; omitted to: now (never later).
        // The preview answers both: send them back as they came to run the deletion.
        public DateTime? From { get; init; }

        public DateTime? To { get; init; }

        // A LogsQL filter ANDed in parentheses: at most 4 KB, no '|' (not even inside quotes), no SECRET[, no _time, no '#'
        // comment, quotes and parentheses balanced.
        public string Extra { get; init; }
    }


    /// <summary>The request the preview was made for, with its window as the preview answered it, and the preview's token.</summary>
    public sealed record RunLogDeletionRequestDto : LogDeletionRequestDto
    {
        public string ConfirmationToken { get; init; }
    }


    /// <summary>
    /// The lines a deletion would delete, per class and tenant, and the token that confirms exactly this deletion for the
    /// caller for 10 minutes, once. No token when a class could not be counted or there is nothing to delete.
    /// </summary>
    public sealed record LogDeletionPreviewDto
    {
        // The window as the server rounded and capped it: send these back to run the deletion.
        public DateTime From { get; init; }

        public DateTime To { get; init; }

        public long Lines { get; init; }

        public IReadOnlyList<LogDeletionTaskPreviewDto> Tasks { get; init; } = [];

        public string ConfirmationToken { get; init; }

        public DateTime? ExpiresAt { get; init; }
    }


    public sealed record LogDeletionTaskPreviewDto
    {
        public string StorageClass { get; init; }

        // "AccountID:ProjectID".
        public string Tenant { get; init; }

        // The LogsQL filter the store deletes with.
        public string Filter { get; init; }

        // ok, or how the count failed (unreachable, timeout, refused, ...): never the store's message.
        public string Status { get; init; }

        public long Lines { get; init; }

        // The largest groups by name, application and log (at most 100); truncated: there are more.
        public IReadOnlyList<LogDeletionGroupDto> Groups { get; init; } = [];

        public bool Truncated { get; init; }
    }


    public sealed record LogDeletionGroupDto
    {
        public string Name { get; init; }

        public string Application { get; init; }

        public string Log { get; init; }

        public long Lines { get; init; }
    }


    /// <summary>The tasks a deletion started: the store's task id each, or the status of a call the store refused.</summary>
    public sealed record LogDeletionRunDto
    {
        public IReadOnlyList<LogDeletionStartedDto> Tasks { get; init; } = [];
    }


    public sealed record LogDeletionStartedDto
    {
        public string StorageClass { get; init; }

        public string Tenant { get; init; }

        public string Filter { get; init; }

        // Counted at the preview.
        public long Lines { get; init; }

        // Null when the store did not start it.
        public string TaskId { get; init; }

        // ok, or how the call failed.
        public string Status { get; init; }
    }


    /// <summary>
    /// The deletions the store runs now, per class (of the class's own tenants), and those this server started since it
    /// started (the store keeps no history; the journal does).
    /// </summary>
    public sealed record LogDeletionsDto
    {
        // off, existing, bundled.
        public string Mode { get; init; }

        public IReadOnlyList<LogDeletionClassDto> Classes { get; init; } = [];

        public IReadOnlyList<LogDeletionRecordDto> Recent { get; init; } = [];
    }


    public sealed record LogDeletionClassDto
    {
        public string StorageClass { get; init; }

        // False: an existing store without a delete login; nothing is asked of the store.
        public bool DeletionAvailable { get; init; }

        public IReadOnlyList<LogDeletionTaskDto> Running { get; init; } = [];

        // "tenant: status" of each listing that failed; never the store's message.
        public IReadOnlyList<string> Failures { get; init; } = [];
    }


    public sealed record LogDeletionTaskDto
    {
        public string TaskId { get; init; }

        public IReadOnlyList<string> Tenants { get; init; } = [];

        // The filter as the store normalized it.
        public string Filter { get; init; }

        public DateTime? StartedAt { get; init; }
    }


    public sealed record LogDeletionRecordDto
    {
        public DateTime At { get; init; }

        public string By { get; init; }

        public string StorageClass { get; init; }

        public string Tenant { get; init; }

        public string TaskId { get; init; }

        public long Lines { get; init; }

        public string Filter { get; init; }

        // The store still lists the task.
        public bool Running { get; init; }
    }


    public sealed record LogDeletionStoppedDto
    {
        public string StorageClass { get; init; }

        public string TaskId { get; init; }
    }
}
