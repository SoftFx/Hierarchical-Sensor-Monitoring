using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The store as the log model sees it (#2036 for #2037): ILogStoreSettings and ILogStoreNameSource forwarded to the
    // configured store and its read client.
    public class ConfiguredLogStoreTests
    {
        private static LogStoreTarget Target(string className, uint account, TimeSpan? retention = null) => new()
        {
            ClassName = className,
            WriteUri = new Uri($"https://hsm.example.com/logs/{className}"),
            AccountId = account,
            ProjectId = 0,
            StreamFields = LogStoreOptions.BundledStreamFields,
            NameField = "product",
            ReadUri = new Uri($"http://logs-{className}:9428/logs/{className}"),
            IsBundled = true,
            Retention = retention,
        };

        private static LogStoreOptions Options() => new()
        {
            Mode = LogStoreMode.Bundled,
            Targets =
            [
                Target("short", 3, TimeSpan.FromDays(60)),
                Target("long", 3, TimeSpan.FromDays(365)),
                Target("short", 0, TimeSpan.FromDays(60)),
            ],
        };


        private sealed class FakeClient(Func<LogStoreTarget, LogStoreResult<LogStoreFieldValues>> answer) : ILogStoreClient
        {
            public List<(LogStoreTarget Target, string Field, DateTime From, DateTime To, int Limit)> Calls { get; } = [];

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc,
                                                                                 int limit, CancellationToken token)
            {
                lock (Calls)
                    Calls.Add((target, field, fromUtc, toUtc, limit));

                return Task.FromResult(answer(target));
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit,
                                                                         CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows,
                                                                 TimeSpan timeout, CancellationToken token) => throw new NotSupportedException();
        }

        private static LogStoreResult<LogStoreFieldValues> Values(params (string Name, long Hits)[] values) =>
            LogStoreResult<LogStoreFieldValues>.Ok(new LogStoreFieldValues(values.Select(v => new LogStoreFieldValue(v.Name, v.Hits)).ToList(), false));


        [Fact]
        public void Settings_AreTheStoresOwn()
        {
            var store = new ConfiguredLogStore(Options(), new FakeClient(_ => Values()));

            Assert.Equal(new LogTenant(3, 0), store.DefaultTenant);
            Assert.Equal(["short", "long"], store.StorageClasses);
            Assert.Equal("short", store.DefaultClass);
            Assert.Equal(TimeSpan.FromDays(365), store.RetentionOf("long"));
            Assert.Null(store.RetentionOf("audit"));
            Assert.Null(store.RetentionOf(null));
            Assert.True(store.IsConfigured);
            Assert.Equal([new LogTenant(3, 0), new LogTenant(0, 0)], store.Tenants);
        }

        [Fact]
        public void Off_IsNotConfigured()
        {
            var store = new ConfiguredLogStore(LogStoreOptions.Off, new FakeClient(_ => Values()));

            Assert.False(store.IsConfigured);
            Assert.Equal(LogTenant.Default, store.DefaultTenant);
            Assert.Empty(store.StorageClasses);
            Assert.Null(store.DefaultClass);
            Assert.Empty(store.Tenants);
        }

        [Fact]
        public async Task NameValues_AreTheTenantsOverItsClasses_InTheWindow()
        {
            var client = new FakeClient(t => t.ClassName == "short" ? Values(("web", 5), ("billing", 1)) : Values(("web", 2)));
            var store = new ConfiguredLogStore(Options(), client);
            var before = DateTime.UtcNow;

            var values = await store.GetNameValuesAsync(new LogTenant(3, 0), TimeSpan.FromDays(7), CancellationToken.None);

            Assert.Equal([new StoreNameValue("billing", 1), new StoreNameValue("web", 7)], values);
            Assert.Equal(2, client.Calls.Count);
            Assert.All(client.Calls, c =>
            {
                Assert.Equal(3u, c.Target.AccountId);
                Assert.Equal("product", c.Field);
                Assert.Equal(TimeSpan.FromDays(7), c.To - c.From);
                Assert.InRange(c.To, before, DateTime.UtcNow);
                Assert.Equal(ConfiguredLogStore.NameLimit, c.Limit);
            });
        }

        [Fact]
        public async Task NameValues_OfATenantWithoutClasses_AreNone()
        {
            var client = new FakeClient(_ => Values(("web", 5)));

            var values = await new ConfiguredLogStore(Options(), client).GetNameValuesAsync(new LogTenant(9, 9), TimeSpan.FromDays(7), CancellationToken.None);

            Assert.Empty(values);
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task AFailedRead_IsAnException_TheListingCatches()
        {
            var client = new FakeClient(_ => LogStoreResult<LogStoreFieldValues>.Fail(LogStoreCallStatus.Unreachable, "class short tenant 0:0: no route"));

            var error = await Assert.ThrowsAsync<LogStoreUnavailableException>(() =>
                new ConfiguredLogStore(Options(), client).GetNameValuesAsync(LogTenant.Default, TimeSpan.FromDays(7), CancellationToken.None));

            Assert.Equal(LogStoreCallStatus.Unreachable, error.Status);
            Assert.Contains("no route", error.Message);
        }
    }
}
