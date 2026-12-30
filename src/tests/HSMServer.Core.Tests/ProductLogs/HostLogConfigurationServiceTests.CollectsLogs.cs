using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // A product's hosts get a configuration when someone set up the collection of its logs (#2118, ProductLogs.CollectsLogs).
    // A name the server adds itself says only that old lines exist: they stay the product's, and start nothing.
    public sealed partial class HostLogConfigurationServiceTests
    {
        private sealed class StoreWith(LogTenant tenant, string name) : ILogStoreNameSource
        {
            public bool IsConfigured => true;

            public IReadOnlyList<LogTenant> Tenants => [tenant];

            public Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant asked, TimeSpan window, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<StoreNameValue>>(asked == tenant ? [new StoreNameValue(name, 10)] : []);
        }

        private static void AssertNothingToSend(HostLogConfigurationService hosts, Guid productId)
        {
            foreach (var variant in new[] { HostConfigurationVariant.Own, HostConfigurationVariant.Additional })
                foreach (var platform in new[] { HostPlatform.Linux, HostPlatform.Windows })
                {
                    var composition = hosts.Get(productId, platform, variant);

                    Assert.Equal(HostCompositionOutcome.NothingToSend, composition.Outcome);
                    Assert.Contains("is not set up", composition.Reason);
                }
        }

        // A product nobody set anything up for (AddProductAsync gives one without a type a log name).
        private Task<ProductModel> AddUnusedProductAsync() => _valuesCache.AddProductAsync(Unique("product"), Guid.Empty);

        private static IReadOnlyList<string> Readable(ProductLogsService logs, Guid productId) =>
            [.. logs.GetReadableNames([productId]).SelectMany(t => t.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

        // The story of a real host: the type and every source of a product are removed, its agent stops Vector; later the
        // server finds the product's old lines in the store and keeps their name. The agent must stay stopped.
        [Fact]
        public async Task OldLinesFoundInTheStore_DoNotStartTheCollectionOfAProductWhoseSetupWasRemoved()
        {
            var (logs, hosts) = CreateServices();
            var product = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(product, LogKey);
            var name = product.DisplayName;
            Assert.NotEqual(HostLogConfigurationService.NoConfiguration, hosts.DirectiveFor(key, HostPlatform.Linux));

            Assert.True(logs.SetProductType(product.Id, null, Admin).Success);
            _time.Advance(HostLogConfigurationService.MaxAge);
            Assert.Equal(HostLogConfigurationService.NoConfiguration, hosts.DirectiveFor(key, HostPlatform.Linux));

            var attached = await logs.AttachStoreNamesAsync(new StoreWith(new LogTenant(_store.DefaultTenant.AccountId, _store.DefaultTenant.ProjectId), name), TimeSpan.FromDays(1), default);
            Assert.True(attached.Single().AttachedNow);
            _time.Advance(HostLogConfigurationService.MaxAge);

            var model = logs.GetProduct(product.Id).Value.Model;
            Assert.Equal((true, false), (model.HasLogs, model.CollectsLogs));
            Assert.Equal(HostLogConfigurationService.NoConfiguration, hosts.DirectiveFor(key, HostPlatform.Linux));
            AssertNothingToSend(hosts, product.Id);

            // A rename keeps the old name, also the server's own entry: still nothing is collected, and the old lines are read.
            var renamed = Unique("renamed");
            Assert.True((await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, Name = renamed, Initiator = Admin }, default)).IsOk);
            _time.Advance(HostLogConfigurationService.MaxAge);

            model = logs.GetProduct(product.Id).Value.Model;
            Assert.Contains(model.Names, n => n.Name == name);
            Assert.Equal((true, false), (model.HasLogs, model.CollectsLogs));
            AssertNothingToSend(hosts, product.Id);
            Assert.Equal(new[] { name, renamed }.Order(StringComparer.Ordinal), Readable(logs, product.Id));
            Assert.Equal(product.Id, _valuesCache.GetNameHolder(name));
        }

        // Each thing someone sets up starts it: an administrator's name alone as well.
        [Fact]
        public async Task ANameAnAdministratorAdded_AModuleFolderOrASource_StartsTheCollection()
        {
            var (logs, hosts) = CreateServices();

            var named = await AddUnusedProductAsync();
            AssertNothingToSend(hosts, named.Id);
            var legacy = Unique("legacy");
            // At once, not when the composed configuration is old: the clock stands still.
            Assert.True(logs.AddLogName(named.Id, legacy, null, Admin).Success);
            Assert.Contains(Composed(hosts, named).Files, f => f.Name.Contains("root"));
            Assert.True(logs.RemoveLogName(named.Id, legacy, null, Admin).Success);
            AssertNothingToSend(hosts, named.Id);

            var withFolder = await AddUnusedProductAsync();
            Assert.True(logs.SetModuleFolders(withFolder.Id, [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }], Admin).Success);
            Composed(hosts, withFolder);

            var withSource = await AddUnusedProductAsync();
            Assert.True(logs.SetProductSources(withSource.Id, [new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/srv/app", Include = ["*.log"], Module = "api", LogKind = "main" }], null, Admin).Success);
            Composed(hosts, withSource);
        }

        // A name the server found in the store starts nothing; the same name added by hand is the administrator's from then on.
        [Fact]
        public async Task ANameTheServerAdded_AddedByHand_IsTheAdministrators_AndStartsTheCollection()
        {
            var (logs, hosts) = CreateServices();
            var product = await AddUnusedProductAsync();
            var name = Unique("legacy");
            Assert.True(logs.AddLogName(product.Id, name, null, Admin, LogNameOrigin.Store).Success);
            AssertNothingToSend(hosts, product.Id);

            Assert.True(logs.AddLogName(product.Id, name, null, Admin).Success);
            Assert.Equal(LogNameOrigin.Administrator, logs.GetProduct(product.Id).Value.Model.Names.Single().Origin);
            Composed(hosts, product);

            // Never the other way round.
            Assert.True(logs.AddLogName(product.Id, name, null, Admin, LogNameOrigin.Store).Success);
            Assert.Equal(LogNameOrigin.Administrator, logs.GetProduct(product.Id).Value.Model.Names.Single().Origin);
        }

        // The sources a host reads under its short name only are still the product's: its agent keeps their read positions.
        [Fact]
        public async Task SourcesReadUnderTheShortHostName_StayKnown()
        {
            var (logs, hosts) = CreateServices();
            var product = await AddUnusedProductAsync();

            foreach (var host in new[] { "web", "web.example" })
                Assert.Null(logs.ReportModuleFolder(product.Id, host, "Api", "/var/log/api", InitiatorInfo.AsCollector("api-key", false),
                    [new LogDeclaredKind { Name = "main", Mask = "*.log" }]));

            string[] Ids() => [.. hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Own).Sources.Where(s => s.ModuleFolder).Select(s => s.SourceId)];
            Assert.Equal(["module:Api@web/main", "module:Api@web.example/main"], Ids());
            var position = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Own).Sources.Single(s => s.SourceId == "module:Api@web.example/main").ComponentId;

            Assert.True(logs.SetModuleFolders(product.Id, [new LogModuleFolder { Module = "Api", Folder = "/opt/api" }], Admin).Success);
            Assert.Equal(["module:Api@web/main"], Ids());
            Assert.Contains(position, Composed(hosts, product).KnownSources);
        }

        // A rename to the product's only administrator's name makes that name its own: its entry stays, since it is what
        // started the collection, and a rename must not stop the product's agents.
        [Fact]
        public async Task ARenameToTheOnlyNameAnAdministratorAdded_KeepsTheCollection()
        {
            var (logs, hosts) = CreateServices();
            var product = await AddUnusedProductAsync();
            var old = product.DisplayName;
            var added = Unique("legacy");
            Assert.True(logs.AddLogName(product.Id, added, null, Admin).Success);

            Assert.True((await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, Name = added, Initiator = Admin }, default)).IsOk);
            _time.Advance(HostLogConfigurationService.MaxAge);

            Composed(hosts, product);
            Assert.Equal(new[] { added, old }.Order(StringComparer.Ordinal), Readable(logs, product.Id));

            // With a type, the entry says nothing more and goes, as before.
            var typed = await AddProductAsync(logs, CreateType(logs));
            var typedName = Unique("legacy");
            Assert.True(logs.AddLogName(typed.Id, typedName, null, Admin).Success);
            Assert.True((await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = typed.Id, Name = typedName, Initiator = Admin }, default)).IsOk);
            Assert.DoesNotContain(logs.GetProduct(typed.Id).Value.Model.Names, n => n.Name == typedName);
        }
    }
}
