using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// What the log model needs to know of the store connection (step 1, #2036): the shared default tenant, the storage
    /// classes and their retention. Until a store is configured: the tenant 0:0 and no classes (a class name is then
    /// checked by its shape only).
    /// </summary>
    public interface ILogStoreSettings
    {
        LogTenant DefaultTenant { get; }

        // Empty when unknown.
        IReadOnlyCollection<string> StorageClasses { get; }

        string DefaultClass { get; }

        // The retention of a class; null when unknown.
        TimeSpan? RetentionOf(string storageClass);
    }


    /// <summary>
    /// The values of the name field found in a store (step 1's store client lists them): an adapter over it is wired when
    /// step 1 lands; until then no store is configured and nothing is listed.
    /// </summary>
    public interface ILogStoreNameSource
    {
        bool IsConfigured { get; }

        IReadOnlyList<LogTenant> Tenants { get; }

        Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant tenant, TimeSpan window, CancellationToken token);
    }


    public sealed record StoreNameValue(string Name, long Lines);


    /// <summary>A value of the name field found in a store, and the product it belongs to (null: attached to none).</summary>
    public sealed record StoreNameState(LogTenant Tenant, string Name, long Lines, Guid? ProductId, bool AttachedNow);


    public sealed class UnconfiguredLogStore : ILogStoreSettings, ILogStoreNameSource
    {
        public LogTenant DefaultTenant => LogTenant.Default;

        public IReadOnlyCollection<string> StorageClasses => [];

        public string DefaultClass => null;

        public bool IsConfigured => false;

        public IReadOnlyList<LogTenant> Tenants => [];

        public TimeSpan? RetentionOf(string storageClass) => null;

        public Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant tenant, TimeSpan window, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<StoreNameValue>>([]);
    }


    /// <summary>
    /// What the host configuration of a product's agents is composed from (step 3): every source in effect for the product, with the
    /// minimum age before the agent may delete an uploaded file of it (the retention of its log's storage class), and the
    /// ages for the files under the conventional root, by application and log. The revision changes with any of it.
    /// </summary>
    public sealed record AgentLogConfig(string Revision, IReadOnlyList<AgentLogSource> Sources, IReadOnlyList<AgentRetentionRule> ConventionRetention);

    public sealed record AgentLogSource(LogSource Source, bool FromProductType, TimeSpan? MinDeleteAge);

    public sealed record AgentRetentionRule(string Application, string Log, TimeSpan MinDeleteAge);
}
