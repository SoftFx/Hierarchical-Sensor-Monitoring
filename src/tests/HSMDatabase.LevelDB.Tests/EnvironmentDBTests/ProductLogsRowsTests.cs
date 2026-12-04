using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMDatabase.LevelDB.DatabaseImplementations;
using Xunit;

namespace HSMDatabase.LevelDB.Tests.EnvironmentDBTests
{
    // #2037: the log model's rows of the configuration database. Each row reads back as written, a row that cannot be
    // read is reported by its key and never taken for an absent one, and none of them is taken for a sensor.
    public sealed class ProductLogsRowsTests : IDisposable
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"hsm-product-logs-rows-{Guid.NewGuid():N}");
        private readonly LevelDBDatabaseAdapter _adapter;
        private readonly EnvironmentDatabaseWorker _worker;


        public ProductLogsRowsTests()
        {
            Directory.CreateDirectory(_dbPath);

            _adapter = new LevelDBDatabaseAdapter(_dbPath);
            _worker = new EnvironmentDatabaseWorker(_adapter);
        }

        public void Dispose()
        {
            _worker.Dispose();

            try
            {
                Directory.Delete(_dbPath, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }


        [Fact]
        public void EveryKindOfRow_ReadsBackAsWritten_AndIsRemoved()
        {
            var productId = Guid.NewGuid();
            var folderId = Guid.NewGuid();

            _worker.PutProductLogs(new ProductLogsEntity
            {
                ProductId = productId,
                ProductType = "gateway",
                LastSeenOwnName = "Alpha",
                Names = [new LogNameEntity { Name = "alpha-old", Tenant = "0:1", Origin = 1, AddedTicks = 5, AddedBy = "admin" }],
                Sources = [new LogSourceEntity { Id = "src-1", Kind = 0, Path = @"C:\logs", Application = "web", Log = "main", Enabled = true }],
                Revision = 3,
            });
            _worker.PutLogProductType(new LogProductTypeEntity
            {
                Name = "gateway",
                ParsingRules = [new LogParsingRuleEntity { Id = "rule-1", Application = "*", Log = "*", Steps = [new LogRuleStepEntity { Kind = 1, Field = "module", Value = "api" }] }],
                MaskingRules = [new LogMaskingRuleEntity { Id = "mask-1", Kind = 0, Tags = [554] }],
                DefaultClass = "long",
                Revision = 2,
            });
            _worker.PutLogSettings(new LogSettingsEntity { MaskingRules = [new LogMaskingRuleEntity { Id = "mask-1", Kind = 1, Keys = ["apiKey"] }], Revision = 7 });
            _worker.PutFolderLogTenant(new FolderLogTenantEntity { FolderId = folderId, Tenant = "1:0" });

            var product = Assert.Single(_worker.ReadAllProductLogs().Rows);
            Assert.Equal("gateway", product.ProductType);
            Assert.Equal("alpha-old", Assert.Single(product.Names).Name);
            Assert.Equal(@"C:\logs", Assert.Single(product.Sources).Path);
            Assert.Equal(3, product.Revision);

            var type = Assert.Single(_worker.ReadAllLogProductTypes().Rows);
            Assert.Equal("module", Assert.Single(Assert.Single(type.ParsingRules).Steps).Field);
            Assert.Equal([554], Assert.Single(type.MaskingRules).Tags);

            Assert.Equal(7, _worker.ReadLogSettings().Revision);
            Assert.Equal("1:0", Assert.Single(_worker.ReadAllFolderLogTenants().Rows).Tenant);

            _worker.RemoveProductLogs(productId);
            _worker.RemoveLogProductType("gateway");
            _worker.RemoveFolderLogTenant(folderId);

            Assert.Empty(_worker.ReadAllProductLogs().Rows);
            Assert.Empty(_worker.ReadAllLogProductTypes().Rows);
            Assert.Empty(_worker.ReadAllFolderLogTenants().Rows);
        }

        [Fact]
        public void NoSettingsRow_ReadsAsNull() => Assert.Null(_worker.ReadLogSettings());

        [Fact]
        public void ARowThatCannotBeRead_OrIsNotTheRowOfItsKey_IsReportedByItsKey()
        {
            var readable = Guid.NewGuid();
            var broken = Guid.NewGuid();
            var foreign = Guid.NewGuid();

            _worker.PutProductLogs(new ProductLogsEntity { ProductId = readable });
            _adapter.Put(Encoding.UTF8.GetBytes($"ProductLogs_{broken}"), [0x7B, 0x22, 0xFF, 0x00]);
            _adapter.Put(Encoding.UTF8.GetBytes($"ProductLogs_{foreign}"), JsonSerializer.SerializeToUtf8Bytes(new ProductLogsEntity { ProductId = Guid.NewGuid() }));
            _adapter.Put(Encoding.UTF8.GetBytes("LogProductType_gateway"), JsonSerializer.SerializeToUtf8Bytes(new LogProductTypeEntity { Name = "other" }));

            var products = _worker.ReadAllProductLogs();

            Assert.Equal([readable], products.Rows.Select(r => r.ProductId));
            Assert.Equal(new[] { $"ProductLogs_{broken}", $"ProductLogs_{foreign}" }.Order(), products.UnreadableKeys.Order());
            Assert.Equal(["LogProductType_gateway"], _worker.ReadAllLogProductTypes().UnreadableKeys);
        }

        [Fact]
        public void TheRows_AreNotTakenForSensors()
        {
            var before = _worker.GetSensorTypes().Count;

            _worker.PutProductLogs(new ProductLogsEntity { ProductId = Guid.NewGuid(), ProductType = "gateway" });
            _worker.PutLogProductType(new LogProductTypeEntity { Name = "gateway" });
            _worker.PutLogSettings(new LogSettingsEntity { Revision = 1 });
            _worker.PutFolderLogTenant(new FolderLogTenantEntity { FolderId = Guid.NewGuid(), Tenant = "0:1" });

            Assert.Equal(before, _worker.GetSensorTypes().Count);
        }
    }
}
