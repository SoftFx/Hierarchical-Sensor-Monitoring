using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // The wire shapes of the rules preview (#2043, D1 and D2). Classes, not records: a record's generated ToString would
    // print the lines, and a request's arguments may be written to a log by the framework. Every ToString here names the
    // type and counts, never a line.


    /// <summary>
    /// A preview of a product type's rules: the draft (or the saved rules) run over pasted lines or over the most recent lines
    /// of the type's products in the store. Exactly one of Lines and FromStore.
    /// </summary>
    public sealed class PreviewLogProductTypeRulesRequestDto
    {
        // The draft rules, as a save would send them (expectedRevision is ignored). Null: the saved rules. Its masking rules
        // run after the masking in force, never instead of it.
        public SetLogProductTypeRulesRequestDto Rules { get; init; }

        // The lines to preview: at most 50, each message at most 32 KB (UTF-8).
        public IReadOnlyList<LogPreviewLineRequestDto> Lines { get; init; }

        // True: preview the most recent lines (at most 50, of the last 24 hours) of the type's products in the store instead.
        public bool FromStore { get; init; }

        public override string ToString() => $"{nameof(PreviewLogProductTypeRulesRequestDto)} {{ Lines = {Lines?.Count ?? 0}, FromStore = {FromStore} }}";
    }


    /// <summary>One pasted line: its message, and the application and log it would come from (the rules match on them).</summary>
    public sealed class LogPreviewLineRequestDto
    {
        public string Message { get; init; }

        public string Application { get; init; }

        public string Log { get; init; }

        public override string ToString() => nameof(LogPreviewLineRequestDto);
    }


    /// <summary>
    /// What the rules make of the lines. Engine "dotnet", approximate: the server computes it in .NET by mirroring the
    /// generated VRL (no Vector in the server, decision 14), so a host may differ where the answer's notes and ruleProblems
    /// say so. A line is never answered as it came: its message is the masked one, with what still looks like a credential
    /// redacted.
    /// </summary>
    public sealed class LogRulesPreviewDto
    {
        public string Engine { get; init; }

        public bool Approximate { get; init; }

        public string ProductType { get; init; }

        // "lines" (pasted) or "store".
        public string Source { get; init; }

        public IReadOnlyList<LogPreviewLineDto> Lines { get; init; } = [];

        // The rules the preview cannot evaluate as Vector would (a pattern .NET reads otherwise): kind, scope, id, problem.
        public IReadOnlyList<LogPreviewRuleProblemDto> RuleProblems { get; init; } = [];

        // The lines not previewed because the preview's deadline passed (the line it cut among them).
        public int NotPreviewed { get; init; }

        // The preview's deadline passed: the lines are those done before it, and the rest (NotPreviewed) are not previewed.
        public bool DeadlinePassed { get; init; }

        // How the read of the store went; null for pasted lines.
        public LogPreviewStoreDto Store { get; init; }

        public override string ToString() => $"{nameof(LogRulesPreviewDto)} {{ Lines = {Lines.Count} }}";
    }


    public sealed class LogPreviewLineDto
    {
        public string Application { get; init; }

        public string Log { get; init; }

        // The product's log name and the host, for a line from the store.
        public string Product { get; init; }

        public string Host { get; init; }

        // The message after the masking (and the credentials check); the masking-failed marker when the masking failed.
        public string Message { get; init; }

        // The fields the rules produced.
        public JsonObject Fields { get; init; }

        // The rules that fired: kind (masking, parsing), scope (all, type, draft), id, and count (values replaced, or 1).
        public IReadOnlyList<LogPreviewRuleHitDto> Rules { get; init; } = [];

        // The id of the rule whose step failed on the line, if any.
        public string RuleFailed { get; init; }

        public bool MaskingFailed { get; init; }

        // A drop step dropped the line: the host would not send it.
        public bool Dropped { get; init; }

        // The storage class the line would be written to; null when no route, type default or store default picks one.
        public string Class { get; init; }

        // Values the preview's credentials check redacted after the masking (the host does not run it: the masking missed them).
        public int Redactions { get; init; }

        public IReadOnlyList<string> Notes { get; init; } = [];

        public override string ToString() => nameof(LogPreviewLineDto);
    }


    public sealed class LogPreviewRuleHitDto
    {
        public string Kind { get; init; }

        public string Scope { get; init; }

        public string Id { get; init; }

        public int Count { get; init; }
    }


    public sealed class LogPreviewRuleProblemDto
    {
        public string Kind { get; init; }

        public string Scope { get; init; }

        public string Id { get; init; }

        public string Problem { get; init; }
    }


    public sealed class LogPreviewStoreDto
    {
        // ok, off, noNames, partial, unavailable.
        public string Status { get; init; }

        public int WindowHours { get; init; }

        // Lines longer than 32 KB, left out.
        public int Skipped { get; init; }

        // The classes that did not answer, by status: never the store's own message.
        public IReadOnlyList<string> Failures { get; init; } = [];
    }
}
