using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs.LogsQl;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.ProductLogs.Read
{
    public enum LogReadOutcome
    {
        // Read this tenant with this mandatory filter.
        Allowed,

        // The reader has no log name in the class: nothing to read (403).
        NoAccess,

        // The store has no such class (404).
        UnknownClass,
    }


    /// <summary>
    /// What the read gate answers (#2039, ADR-0026 points 21 and 23): the tenant the query runs in, the filter the proxy
    /// puts into it, and the tenants the reader may switch to, the first being the one it lands on.
    /// </summary>
    public sealed record LogReadDecision
    {
        public required LogReadOutcome Outcome { get; init; }

        public LogTenant Tenant { get; init; }

        // Printable ASCII, never empty when allowed: "*" for an administrator, else the reader's names in the tenant.
        public string Filter { get; init; }

        public IReadOnlyList<LogTenant> Tenants { get; init; } = [];


        public static LogReadDecision UnknownClass { get; } = new() { Outcome = LogReadOutcome.UnknownClass };

        public static LogReadDecision NoAccess { get; } = new() { Outcome = LogReadOutcome.NoAccess };
    }


    /// <summary>
    /// The read gate's decision, a pure function of the reader and the store setting (#2039). An administrator reads every
    /// line of the class, unnamed lines and the names deleted products left included, with the explicit filter
    /// <c>*</c>. Any other reader reads the lines of its own log names only, in the tenants where it has some; a reader
    /// with no name in the class reads nothing. A tenant the reader asks for is taken only where it may read; otherwise
    /// the first of its tenants, the store's default tenant first.
    /// </summary>
    public static class LogReadGate
    {
        public const string AdministratorFilter = "*";


        /// <param name="isAdministrator">An HSM administrator.</param>
        /// <param name="names">The reader's log names per tenant (ProductLogsService.GetReadableNames of the products it sees).</param>
        /// <param name="className">The storage class asked for.</param>
        /// <param name="requested">The tenant the client asked for (vmui sends one with every request); null for none.</param>
        /// <param name="options">The store setting.</param>
        public static LogReadDecision Decide(bool isAdministrator, IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> names, string className,
            LogTenant? requested, LogStoreOptions options)
        {
            if (options is null || !options.IsOn || string.IsNullOrEmpty(className) || !options.Classes.Contains(className, StringComparer.Ordinal))
                return LogReadDecision.UnknownClass;

            var classTenants = TenantsOf(className, options);

            if (isAdministrator)
                return new LogReadDecision
                {
                    Outcome = LogReadOutcome.Allowed,
                    Tenant = Choose(requested, classTenants),
                    Filter = AdministratorFilter,
                    Tenants = classTenants,
                };

            names ??= new Dictionary<LogTenant, IReadOnlyList<string>>();

            var readable = classTenants.Where(t => names.TryGetValue(t, out var list) && list is { Count: > 0 }).ToList();

            if (readable.Count == 0)
                return LogReadDecision.NoAccess;

            var tenant = Choose(requested, readable);
            var target = options.Find(className, tenant.AccountId, tenant.ProjectId);
            var filter = LogsQlFilter.NameFilter(target.NameField, target.StreamFields, names[tenant]);

            // The filter travels in an HTTP header and is put into the query as it is: anything else fails closed.
            if (!IsPrintableAscii(filter))
                return LogReadDecision.NoAccess;

            return new LogReadDecision
            {
                Outcome = LogReadOutcome.Allowed,
                Tenant = tenant,
                Filter = filter,
                Tenants = readable,
            };
        }


        // The tenants the class is written in: the store's default tenant first, then the others in the order of the settings.
        private static List<LogTenant> TenantsOf(string className, LogStoreOptions options)
        {
            var tenants = options.Targets.Where(t => t.ClassName == className)
                                 .Select(t => new LogTenant(t.AccountId, t.ProjectId))
                                 .Distinct()
                                 .ToList();

            var defaultTenant = new LogTenant(options.DefaultTenant.AccountId, options.DefaultTenant.ProjectId);

            if (tenants.Remove(defaultTenant))
                tenants.Insert(0, defaultTenant);

            return tenants;
        }

        private static LogTenant Choose(LogTenant? requested, IReadOnlyList<LogTenant> allowed) =>
            requested is { } wanted && allowed.Contains(wanted) ? wanted : allowed[0];

        private static bool IsPrintableAscii(string text) => !string.IsNullOrEmpty(text) && text.All(c => c is >= ' ' and <= '~');
    }
}
