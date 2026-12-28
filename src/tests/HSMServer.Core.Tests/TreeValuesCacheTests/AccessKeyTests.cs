using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.TreeValuesCacheTests.Fixture;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.TreeValuesCacheTests
{
    public class AccessKeyTests : MonitoringCoreTestsBase<AccessKeyFixture>, IDisposable
    {
        private const int DefaultKeyCount = 1;
        private const int ProductAddTransactionCount = 1;

        private (int add, int update, int delete) _productTransactionCount;
        private (int add, int update, int delete) _keyTransactionCount;
        private ProductModel _product;

        private delegate ProductModel GetProduct(Guid id);
        private delegate AccessKeyModel GetAccessKey(Guid id);


        public AccessKeyTests(AccessKeyFixture fixture, DatabaseRegisterFixture dbFixture)
            : base(fixture, dbFixture)
        {
            _productTransactionCount = (0, 0, 0);
            _keyTransactionCount = (0, 0, 0);

            _valuesCache.ChangeProductEvent += EventHandler;
            _valuesCache.ChangeAccessKeyEvent += EventHandler;

            _product = _valuesCache.AddProductAsync(RandomGenerator.GetRandomString(), Guid.Empty).Result;
        }


        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(50)]
        [InlineData(100)]
        [InlineData(1000)]
        [Trait("Cetagory", "Add access key(s)")]
        public void AddAccessKeysTest(int count)
        {
            List<AccessKeyModel> keys = AddRandomKeys(count);

            AssertTransactionsCount((add: ProductAddTransactionCount,
                update: count + DefaultKeyCount, delete: 0), _productTransactionCount);

            AssertTransactionsCount((add: count + DefaultKeyCount, update: 0, delete: 0),
                _keyTransactionCount);

            TestProductAndKeys(keys, _valuesCache.GetProduct, _valuesCache.GetAccessKey);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(50)]
        [InlineData(100)]
        [InlineData(1000)]
        [Trait("Category", "Remove access key(s)")]
        public void RemoveAccessKeysTest(int count)
        {
            List<Guid> keyIds = AddRandomKeys(count).Select(k => k.Id).ToList();

            foreach (var id in keyIds)
                _valuesCache.RemoveAccessKey(id);

            // 2 * count = count (added keys) + count (removed keys)
            AssertTransactionsCount((add: ProductAddTransactionCount,
                update: (2 * count) + DefaultKeyCount, delete: 0), _productTransactionCount);

            AssertTransactionsCount((add: count + DefaultKeyCount, update: 0, delete: count),
                _keyTransactionCount);

            ModelsTester.TestProductModel(_product, _valuesCache.GetProduct(_product.Id));

            keyIds.ForEach(id => Assert.Null(_valuesCache.GetAccessKey(id)));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(50)]
        [InlineData(100)]
        [InlineData(1000)]
        [Trait("Category", "Update access key(s)")]
        public void UpdateAccessKeysTest(int count)
        {
            static AccessKeyUpdate BuildKeyUpdate(Guid id) =>
               new()
               {
                   Id = id,
                   DisplayName = RandomGenerator.GetRandomString(),
                   Comment = RandomGenerator.GetRandomString(),
                   Permissions = KeyPermissions.CanSendSensorData | KeyPermissions.CanAddSensors,
                   State = KeyState.Blocked
               };

            var updatedKeys = new List<AccessKeyModel>(count);
            for (int i = 0; i < count; i++)
            {
                var id = _valuesCache.AddAccessKey(BuildAccessKeyModel()).Id;

                updatedKeys.Add(_valuesCache.UpdateAccessKey(BuildKeyUpdate(id)));
            }

            AssertTransactionsCount((add: ProductAddTransactionCount,
                update: count + DefaultKeyCount, delete: 0), _productTransactionCount);

            AssertTransactionsCount((add: count + DefaultKeyCount, update: count, delete: 0),
                _keyTransactionCount);

            TestProductAndKeys(updatedKeys, _valuesCache.GetProduct, _valuesCache.GetAccessKey);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(10)]
        [InlineData(50)]
        [InlineData(100)]
        [InlineData(1000)]
        [Trait("Category", "GetAll access key(s)")]
        public void GetAllAccessKeysTest(int count)
        {
            var keys = new List<AccessKeyModel>(count + 1);

            keys.AddRange(_product.AccessKeys.Values);
            keys.AddRange(AddRandomKeys(count));

            AssertTransactionsCount((add: ProductAddTransactionCount,
                update: count + DefaultKeyCount, delete: 0), _productTransactionCount);

            AssertTransactionsCount((add: count + DefaultKeyCount, update: 0, delete: 0),
                _keyTransactionCount);

            TestProductAndKeys(keys, _valuesCache.GetProduct, _valuesCache.GetAccessKey);
        }


        // #1649: the unknown-key stand-in used to fall through the inherited
        // state check and answer "AccessKey expired." (its default expiration
        // is DateTime.MinValue) — the key does not exist, and its own message
        // is "Key is invalid.". The 406 body the client reads comes from this
        // message.
        [Fact]
        [Trait("Category", "Get access key")]
        public void TryGetKeyTest_UnknownKeyAnswersKeyIsInvalid()
        {
            var resolved = _valuesCache.TryGetKey(Guid.NewGuid(), out var key, out var message);

            Assert.False(resolved);
            Assert.Same(AccessKeyModel.InvalidKey, key);
            Assert.Equal("Key is invalid.", message);
        }


        // #2213: a master key (no product) is stored — the form offered "All products" until it was
        // taken out — and the server refuses it in every request, active and unexpired as it is.
        // That is why the key list marks such a key unusable instead of showing it as active.
        [Fact]
        [Trait("Category", "Get access key")]
        public void TryGetKeyTest_MasterKeyIsRefused()
        {
            var master = new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(name: "master", productId: Guid.Empty.ToString()));

            _valuesCache.AddAccessKey(master);

            var resolved = _valuesCache.TryGetKey(master.Id, out var key, out var message);

            Assert.False(resolved);
            Assert.Same(master, key);
            Assert.Equal("Master key is invalid for this request because product is not specified.", message);
        }


        public void Dispose()
        {
            _valuesCache.ChangeAccessKeyEvent -= EventHandler;
            _valuesCache.ChangeProductEvent -= EventHandler;
            _product = null;
        }

        private void EventHandler<T>(T model, ActionType type)
        {
            static void CheckTransaction(ActionType type,
            ref (int add, int update, int delete) transactionCount)
            {
                switch (type)
                {
                    case ActionType.Add:
                        transactionCount.add++;
                        break;

                    case ActionType.Update:
                        transactionCount.update++;
                        break;

                    case ActionType.Delete:
                        transactionCount.delete++;
                        break;
                }
            }

            Assert.NotNull(model);

            if (model is ProductModel)
                CheckTransaction(type, ref _productTransactionCount);

            else if (model is AccessKeyModel)
                CheckTransaction(type, ref _keyTransactionCount);
        }

        private static void AssertTransactionsCount((int add, int update, int delete) expected,
            (int add, int update, int delete) actual) => Assert.True(expected == actual);

        private void TestProductAndKeys(List<AccessKeyModel> keys, GetProduct getProduct,
            GetAccessKey getKey)
        {
            ModelsTester.TestProductModel(_product, getProduct?.Invoke(_product.Id));

            foreach (var key in keys)
                ModelsTester.TestAccessKeyModel(key, getKey?.Invoke(key.Id));
        }

        private List<AccessKeyModel> AddRandomKeys(int count)
        {
            var keys = new List<AccessKeyModel>(count);

            for (int i = 0; i < count; i++)
                keys.Add(_valuesCache.AddAccessKey(BuildAccessKeyModel()));

            return keys;
        }

        private AccessKeyModel BuildAccessKeyModel() =>
            new(EntitiesFactory.BuildAccessKeyEntity(productId: _product.Id.ToString()));
    }
}
