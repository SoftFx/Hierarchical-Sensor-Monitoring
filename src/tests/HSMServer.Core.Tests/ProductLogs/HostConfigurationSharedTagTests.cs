using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Journal;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.SensorApi;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // Two stored products whose ids begin with the same 8 hex digits, the older one created a day before.
    public sealed class SharedTagFixture : DatabaseFixture
    {
        internal Guid Older { get; } = Guid.Parse("5eed7a90-0000-4000-8000-000000000001");

        internal Guid Newer { get; } = Guid.Parse("5eed7a90-0000-4000-8000-000000000002");

        protected override string DatabaseFolder => nameof(HostConfigurationSharedTagTests);


        internal override void InitializeDatabase(IDatabaseCore dbCore)
        {
            var now = DateTime.UtcNow;

            foreach (var (id, created) in new[] { (Older, now.AddDays(-2)), (Newer, now.AddDays(-1)) })
                dbCore.AddProduct(new ProductEntity
                {
                    Id = id.ToString(),
                    DisplayName = $"shared-tag-{id:N}",
                    CreationDate = created.Ticks,
                    State = (int)ProductState.FullAccess,
                });
        }
    }


    /// <summary>
    /// #2115 (#2118 part 6c): the tag names everything of an additional configuration, so of two products whose ids share
    /// it only the older one's configuration is served as an additional one. The newer one's request gets 503 with why,
    /// while its own configuration is served to its own agents; once the older product is deleted the newer one's
    /// additional configuration is served (the cached refusal does not outlive the deletion).
    /// </summary>
    public sealed class HostConfigurationSharedTagTests : MonitoringCoreTestsBase<SharedTagFixture>, IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private static readonly KeyPermissions LogKey = AccessKeyModel.FullPermissions | KeyPermissions.CanSendLogs;

        private readonly SharedTagFixture _fixture;
        private readonly List<IDisposable> _disposables = [];


        public HostConfigurationSharedTagTests(SharedTagFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _fixture = fixture;
        }

        public void Dispose()
        {
            foreach (var disposable in Enumerable.Reverse(_disposables))
                disposable.Dispose();
        }


        [Fact]
        public async Task TheNewerProductOfATag_IsUnavailableAsAnAdditionalOne_UntilTheOlderIsDeleted()
        {
            Assert.Equal(HostNaming.TagOf(_fixture.Older), HostNaming.TagOf(_fixture.Newer));

            var store = HostConfigurationComposerTests.Store();
            var logs = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, new Mock<IJournalService>().Object,
                new ConfiguredLogStore(store, new Mock<ILogStoreClient>().Object));
            var hosts = new HostLogConfigurationService(logs, _valuesCache, store, HostConfigurationComposerTests.Secrets(), new ManualTimeProvider(),
                HostConfigurationComposerTests.VersionKey);
            _disposables.Add(logs);
            _disposables.Add(hosts);

            var type = $"type_{Guid.NewGuid():N}";
            Assert.True(logs.CreateType(type, null, Admin).Success);
            var gateway = HostConfigurationComposerTests.GatewayType();
            var rules = logs.SetTypeRules(type, new LogTypeRules
            {
                MaskingRules = gateway.MaskingRules,
                ParsingRules = gateway.ParsingRules,
                ClassRoutes = gateway.ClassRoutes,
                DefaultClass = gateway.DefaultClass,
            }, null, Admin);
            Assert.True(rules.Success, rules.Message);

            foreach (var product in new[] { _fixture.Older, _fixture.Newer })
            {
                Assert.True(logs.SetProductType(product, type, Admin).Success);
                Assert.True(logs.SetProductSources(product, [HostLogConfigurationServiceTests.ListedRoot], null, Admin).Success);
            }

            var olderKey = AddKey(_fixture.Older);
            var newerKey = AddKey(_fixture.Newer);
            HostConfigurationAnswer Serve(AccessKeyModel key, HostConfigurationVariant variant) =>
                hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux, "0.18.13", variant);

            Assert.Equal(HostConfigurationAnswerStatus.Ok, Serve(olderKey, HostConfigurationVariant.Additional).Status);

            var refused = Serve(newerKey, HostConfigurationVariant.Additional);
            Assert.Equal(HostConfigurationAnswerStatus.Unavailable, refused.Status);
            Assert.Null(refused.Configuration);
            Assert.Contains($"An older product on this server has the same tag {HostNaming.TagOf(_fixture.Newer)}", refused.Message);
            Assert.DoesNotContain(newerKey.Id.ToString(), refused.Message, StringComparison.OrdinalIgnoreCase);

            // Its own agents are served as before: the own configuration has no tag.
            var own = Serve(newerKey, HostConfigurationVariant.Own);
            Assert.Equal(HostConfigurationAnswerStatus.Ok, own.Status);
            Assert.NotNull(own.Configuration);

            // The older product deleted: the tag is the newer one's, at once (the refusal was cached).
            await _valuesCache.RemoveProductAsync(_fixture.Older, Admin);
            Assert.Null(_valuesCache.GetProduct(_fixture.Older));

            var served = Serve(newerKey, HostConfigurationVariant.Additional);
            Assert.Equal(HostConfigurationAnswerStatus.Ok, served.Status);
            Assert.All(served.Configuration.Files, file => Assert.StartsWith($"{HostNaming.TagOf(_fixture.Newer)}-", file.Name));
        }


        private AccessKeyModel AddKey(Guid product)
        {
            var key = new AccessKeyModel(Guid.NewGuid(), product) { ExpirationTime = DateTime.MaxValue }
                .Update(new AccessKeyUpdate(Guid.Empty, KeyState.Active) { Permissions = LogKey, DisplayName = $"key_{Guid.NewGuid():N}" });

            Assert.NotNull(_valuesCache.AddAccessKey(key));

            return key;
        }
    }
}
