using HSMServer.Core.ProductLogs;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.LogStore
{
    // The configured store as the log model (#2037) sees it: its settings and the names found in it, forwarded to the
    // store options and the read client (#2036). Registered instead of UnconfiguredLogStore when a store is configured.
    public sealed class ConfiguredLogStore : ILogStoreSettings, ILogStoreNameSource
    {
        // The names one listing asks a class for. A store with more log names in one tenant is far outside what the
        // listing is for; the rest are reported as cut off.
        public const int NameLimit = 10_000;

        private static readonly Logger _logger = LogManager.GetLogger("LogStore");

        private readonly LogStoreOptions _options;
        private readonly ILogStoreClient _client;


        public ConfiguredLogStore(LogStoreOptions options, ILogStoreClient client)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _client = client ?? throw new ArgumentNullException(nameof(client));
        }


        public LogTenant DefaultTenant => ToTenant(_options.DefaultTenant);

        public IReadOnlyCollection<string> StorageClasses => _options.Classes;

        public string DefaultClass => _options.DefaultClass;

        public bool IsConfigured => _options.IsOn;

        public IReadOnlyList<LogTenant> Tenants => _options.Tenants.Select(ToTenant).ToList();


        public TimeSpan? RetentionOf(string storageClass) => _options.RetentionOf(storageClass);

        // A class that cannot be read throws: the listing logs it and goes on with the next tenant.
        public async Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant tenant, TimeSpan window, CancellationToken token)
        {
            var to = DateTime.UtcNow;
            var answer = await _client.GetTenantNameValuesAsync(_options, tenant.AccountId, tenant.ProjectId, to - window, to, NameLimit, token);

            if (!answer.IsOk)
                throw new LogStoreUnavailableException(answer.Status, answer.Message);

            if (answer.Value.Truncated)
                _logger.Warn($"Product logs: tenant {tenant} has more than {NameLimit} log names in a class; the listing holds the first {NameLimit} of each.");

            return answer.Value.Values.Select(v => new StoreNameValue(v.Value, v.Hits)).ToList();
        }


        private static LogTenant ToTenant((uint AccountId, uint ProjectId) tenant) => new(tenant.AccountId, tenant.ProjectId);
    }


    // A read of the store failed; the message names the class and tenant, never a password.
    public sealed class LogStoreUnavailableException(LogStoreCallStatus status, string message) : Exception(message)
    {
        public LogStoreCallStatus Status { get; } = status;
    }
}
