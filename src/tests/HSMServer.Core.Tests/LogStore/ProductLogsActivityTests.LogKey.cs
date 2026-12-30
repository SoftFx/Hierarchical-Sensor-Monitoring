using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Model.AccessKeysViewModels;
using HSMServer.Model.Authentication;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ProductLogs;
using Moq;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The log key of a product (#2034, owner 2026-12-29).
    public sealed partial class ProductLogsActivityTests
    {
        private static readonly IProductLogsAccess Writer = Mock.Of<IProductLogsAccess>(a => a.CanRead == true && a.CanWrite == true);


        [Fact]
        public async Task TheLogKey_GetsTheLogSettingsOnly_AndIsMadeOnce()
        {
            var product = await _valuesCache.AddProductAsync($"key_{Guid.NewGuid():N}"[..20], Guid.Empty);
            var journal = new Mock<IJournalService>();
            JournalRecordModel record = null;
            journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(r => record = r);
            var keys = new ProductLogKeyService(_valuesCache, journal.Object);
            var others = product.AccessKeys.Values.ToDictionary(k => k.Id, k => k.Permissions);

            var made = keys.GetOrCreate(product.Id, Guid.Empty, Admin, Writer).Value;
            var key = _valuesCache.GetAccessKey(made.Id);

            Assert.Equal(("Logs", KeyPermissions.CanSendLogs, false), (key.DisplayName, key.Permissions, key.IsExpired));
            Assert.True(key.IsValid(KeyPermissions.CanSendLogs, out _));
            Assert.False(key.IsValid(KeyPermissions.CanSendSensorData, out _));
            Assert.All(others, k => Assert.Equal(k.Value, _valuesCache.GetAccessKey(k.Key).Permissions));

            // The key is a credential: neither the journal nor a formatted answer holds it.
            Assert.Equal("Logs", record.NewValue);
            Assert.DoesNotContain(made.Id.ToString(), made.ToString());

            Assert.Equal(made.Id, keys.GetOrCreate(product.Id, Guid.Empty, Admin, Writer).Value.Id);

            // A blocked one is not handed out again.
            _valuesCache.UpdateAccessKey(new AccessKeyUpdate { Id = made.Id, State = KeyState.Blocked });
            var second = keys.GetOrCreate(product.Id, Guid.Empty, Admin, Writer).Value;
            Assert.NotEqual(made.Id, second.Id);
            Assert.Equal("Logs 2", second.Name);
            journal.Verify(j => j.AddRecord(It.IsAny<JournalRecordModel>()), Times.Exactly(2));
        }

        [Fact]
        public async Task TheLogKey_IsForAdministrators_AndForAProductThatIsThere()
        {
            var product = await _valuesCache.AddProductAsync($"key_{Guid.NewGuid():N}"[..20], Guid.Empty);
            var keys = new ProductLogKeyService(_valuesCache, new Mock<IJournalService>().Object);
            var before = product.AccessKeys.Count;

            Assert.Equal(PolicyWriteOutcome.Forbidden, keys.GetOrCreate(product.Id, Guid.Empty, Admin, Reader).Failure.Outcome);
            Assert.Equal(PolicyWriteOutcome.NotFound, keys.GetOrCreate(Guid.NewGuid(), Guid.Empty, Admin, Writer).Failure.Outcome);
            Assert.Equal(before, _valuesCache.GetProduct(product.Id).AccessKeys.Count);
        }

        [Fact]
        public void TheKeyTables_ShowAKeyWithTheRight_ToAdministratorsOnly()
        {
            var table = new AccessKeyTableViewModel
            {
                Keys = [.. new[] { KeyPermissions.CanSendSensorData, KeyPermissions.CanSendLogs, KeyPermissions.CanSendSensorData | KeyPermissions.CanSendLogs }
                    .Select(p => new AccessKeyViewModel(new AccessKeyModel(Guid.Empty, Guid.NewGuid()).Update(new AccessKeyUpdate { DisplayName = "k", Permissions = p }), null, null))],
            };

            Assert.Equal(3, table.KeysFor(new User("admin") { IsAdmin = true }).Count());
            Assert.Equal("CanSendSensorData", Assert.Single(table.KeysFor(new User("manager"))).Permissions);
        }

        [Theory]
        [InlineData(KeyPermissions.CanSendLogs, "Log settings only (for an agent)")]
        [InlineData(KeyPermissions.CanSendSensorData | KeyPermissions.CanSendLogs, "CanSendSensorData, log settings")]
        public void TheKeysPage_SaysWhatTheRightIs(KeyPermissions permissions, string expected)
        {
            var key = new AccessKeyModel(Guid.Empty, Guid.NewGuid()).Update(new AccessKeyUpdate { DisplayName = "k", Permissions = permissions });

            Assert.Equal(expected, AccessKeyViewModel.BuildPermissions(key.Permissions));
        }
    }
}
