using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.LogStore
{
    // How the server reaches the store of product logs (ADR-0026, #2036). Off: every log feature is off.
    public enum LogStoreMode
    {
        Off,
        // VictoriaLogs that already runs elsewhere, behind its own proxy: hosts write to it with its write logins, HSM
        // reads it with its read logins. Nothing is installed there.
        Existing,
        // One VictoriaLogs per storage class in the HSM compose deployment; hosts write through HSM's Caddy, HSM reads it
        // inside the compose network.
        Bundled,
    }


    // A login to a store: the user and the name of the file in the secrets folder that holds the password. The password
    // itself is never part of the options, so it cannot reach a log line, a view model or an API answer.
    public sealed record LogStoreLogin(string User, string PasswordSecret)
    {
        public override string ToString() => $"user {User} (password in the secret file {PasswordSecret})";
    }


    // One storage class in one tenant: where hosts write its lines and how, and where HSM reads them (ADR-0026, points 2,
    // 5, 6, 20). A class with several tenants (an existing store whose proxy chooses the tenant by login) has one target
    // per tenant.
    public sealed class LogStoreTarget
    {
        // The storage class: short, long, or the name an existing store appears under.
        public required string ClassName { get; init; }

        // The address hosts post to, including any path prefix, without a trailing slash: a host's sink appends
        // /insert/jsonline. For the bundled store it is HSM's own address, where Caddy checks the write login.
        public required Uri WriteUri { get; init; }

        // Null when the store takes writes without a login.
        public LogStoreLogin Write { get; init; }

        public required uint AccountId { get; init; }

        public required uint ProjectId { get; init; }

        // Exactly the stream fields the tenant's lines use (ADR-0026, point 2).
        public required IReadOnlyList<string> StreamFields { get; init; }

        // The field that holds the log name (ADR-0026, point 1).
        public required string NameField { get; init; }

        // The address HSM reads from (/select/logsql/..., /metrics, /health appended). For the bundled store the
        // instance inside the compose network.
        public required Uri ReadUri { get; init; }

        public LogStoreLogin Read { get; init; }

        // The login HSM deletes lines by filter with (#2043, step 8.7, D4): sent to ReadUri's /delete endpoints. An existing
        // store's is optional (null: no deletion in this class and tenant); the bundled instance needs none inside the
        // compose network, where it runs with -delete.enable.
        public LogStoreLogin Delete { get; init; }

        // The address readers outside HSM query (people, AI agents through the log catalog, #2042): an existing store's
        // QueryUrl, else its ReadUrl, never its write address: null when neither is set, and for the bundled store, which
        // is read from outside only through HSM's read gate (step 4).
        public Uri QueryUri { get; init; }

        // The store's web UI (vmui) for links; null when not set.
        public Uri UiUri { get; init; }

        // The bundled instances answer /health; an existing store's proxy may not route it.
        public required bool IsBundled { get; init; }

        // How long the store keeps the class's lines; null when unknown. An agent deletes an uploaded file only after it
        // (ADR-0026), so it is never shorter than the store's own -retentionPeriod.
        public TimeSpan? Retention { get; init; }

        // The disk the class's store may take before it drops its oldest days (-retention.maxDiskSpaceUsageBytes), as
        // set: 50GiB. For display only (the admin page, #2043); null when unknown (an existing store).
        public string MaxDisk { get; init; }


        public string Tenant => $"{AccountId}:{ProjectId}";

        // Lines of this class and tenant can be deleted by filter: the bundled store, or an existing one with a delete login.
        public bool CanDelete => IsBundled || Delete is not null;


        public override string ToString() => $"class {ClassName} tenant {Tenant} (reads {ReadUri})";
    }


    // A retention as VictoriaLogs reads -retentionPeriod: a bare number counts months (31 days), otherwise one or more
    // <number><unit> with the units ms, s, m, h, d, w, y (a year is 365 days): 60d, 1y, 4w, 1y6d.
    public static partial class LogStoreRetention
    {
        [System.Text.RegularExpressions.GeneratedRegex(@"^(?:(\d+(?:\.\d+)?)(ms|s|m|h|d|w|y))+$")]
        private static partial System.Text.RegularExpressions.Regex DurationRegex();


        public static bool TryParse(string text, out TimeSpan retention)
        {
            try
            {
                return TryParseCore(text, out retention);
            }
            catch (OverflowException)
            {
                retention = default;
                return false;
            }
        }

        private static bool TryParseCore(string text, out TimeSpan retention)
        {
            retention = default;
            text = text?.Trim();

            if (string.IsNullOrEmpty(text))
                return false;

            var styles = System.Globalization.NumberStyles.AllowDecimalPoint;
            var culture = System.Globalization.CultureInfo.InvariantCulture;

            if (double.TryParse(text, styles, culture, out var months))
                return Positive(TimeSpan.FromDays(31 * months), out retention);

            var match = DurationRegex().Match(text);

            if (!match.Success)
                return false;

            var total = TimeSpan.Zero;

            for (var i = 0; i < match.Groups[1].Captures.Count; i++)
            {
                var value = double.Parse(match.Groups[1].Captures[i].Value, styles, culture);

                total += match.Groups[2].Captures[i].Value switch
                {
                    "ms" => TimeSpan.FromMilliseconds(value),
                    "s" => TimeSpan.FromSeconds(value),
                    "m" => TimeSpan.FromMinutes(value),
                    "h" => TimeSpan.FromHours(value),
                    "d" => TimeSpan.FromDays(value),
                    "w" => TimeSpan.FromDays(7 * value),
                    _ => TimeSpan.FromDays(365 * value),
                };
            }

            return Positive(total, out retention);
        }

        private static bool Positive(TimeSpan value, out TimeSpan retention)
        {
            retention = value;
            return value > TimeSpan.Zero;
        }
    }


    // The store setting after validation. Built from the server's LogStore section; the rest of the server reads only this.
    public sealed class LogStoreOptions
    {
        public const string BundledNameField = "product";

        // The stream fields of a bundled store (ADR-0026, point 2).
        public static readonly IReadOnlyList<string> BundledStreamFields = ["product", "host", "application", "log"];

        public static LogStoreOptions Off { get; } = new() { Mode = LogStoreMode.Off, Targets = [] };


        public required LogStoreMode Mode { get; init; }

        // Every (class, tenant); the first target of a class is its default tenant.
        public required IReadOnlyList<LogStoreTarget> Targets { get; init; }

        // An existing store with a certificate the server does not trust (its own CA): reads skip verification.
        public bool AllowUntrustedCertificate { get; init; }


        public bool IsOn => Mode != LogStoreMode.Off;

        // In the order of the settings; the first is the default class.
        public IReadOnlyList<string> Classes => Targets.Select(t => t.ClassName).Distinct(StringComparer.Ordinal).ToList();

        public string DefaultClass => Targets.Count == 0 ? null : Targets[0].ClassName;

        // Every tenant some class is written in, in the order of the settings; the first is the shared default tenant.
        public IReadOnlyList<(uint AccountId, uint ProjectId)> Tenants => Targets.Select(t => (t.AccountId, t.ProjectId)).Distinct().ToList();

        // 0:0 while no store is configured.
        public (uint AccountId, uint ProjectId) DefaultTenant => Targets.Count == 0 ? (0u, 0u) : (Targets[0].AccountId, Targets[0].ProjectId);


        public LogStoreTarget Find(string className, uint accountId, uint projectId) =>
            Targets.FirstOrDefault(t => t.ClassName == className && t.AccountId == accountId && t.ProjectId == projectId);

        public LogStoreTarget DefaultOf(string className) => Targets.FirstOrDefault(t => t.ClassName == className);

        // The targets of one tenant, one per class that is written in it.
        public IReadOnlyList<LogStoreTarget> TargetsOf(uint accountId, uint projectId) =>
            Targets.Where(t => t.AccountId == accountId && t.ProjectId == projectId).ToList();

        public TimeSpan? RetentionOf(string className) => className is null ? null : DefaultOf(className)?.Retention;


        public override string ToString() => Mode switch
        {
            LogStoreMode.Off => "off",
            _ => $"{Mode.ToString().ToLowerInvariant()}: {string.Join("; ", Targets)}",
        };
    }
}
