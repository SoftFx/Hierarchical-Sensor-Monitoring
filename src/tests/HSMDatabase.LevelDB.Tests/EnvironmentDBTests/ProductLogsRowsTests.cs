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
                Sources = [new LogSourceEntity { Id = "src-1", Kind = 0, Path = @"C:\logs", Module = "web", LogKind = "main", Enabled = true }],
                Revision = 3,
            });
            _worker.PutLogProductType(new LogProductTypeEntity
            {
                Name = "gateway",
                ParsingRules = [new LogParsingRuleEntity { Id = "rule-1", Module = "*", Kind = "*", Steps = [new LogRuleStepEntity { Kind = 1, Field = "module", Value = "api" }] }],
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
        public void TheModuleTableAndTheTypeTree_ReadBackAsWritten_AndARowWithoutThemReadsNull()
        {
            // #2118: fields added to the existing rows.
            var productId = Guid.NewGuid();

            _worker.PutProductLogs(new ProductLogsEntity
            {
                ProductId = productId,
                ModuleFolders =
                [
                    new LogModuleFolderEntity { Module = "Api", Folder = @"D:\Logs\Billing\Api" },
                    // A folder a collector reported from one host (#2118, part 4).
                    new LogModuleFolderEntity { Module = "Api", Folder = "/var/log/api", Origin = 2, Host = "host-a" },
                ],
            });
            _worker.PutLogProductType(new LogProductTypeEntity
            {
                Name = "billing",
                Modules = [new LogTypeModuleEntity { Name = "Api", Kinds = [new LogTypeKindEntity { Name = "info", Mask = "* Info.log", Parsing = "p" }] }],
                Parsings = [new LogParsingEntity { Name = "p", StartPattern = @"^\d", Vrl = ".a = 1" }],
                // The declared kinds switched off on the type (#2118, part 5e).
                SwitchedOffKinds = [new LogSwitchedOffKindEntity { Module = "Api", Kind = "counters" }],
            });

            var folders = Assert.Single(_worker.ReadAllProductLogs().Rows).ModuleFolders;
            Assert.Equal([(@"D:\Logs\Billing\Api", (byte)0, null), ("/var/log/api", (byte)2, "host-a")], folders.Select(f => (f.Folder, f.Origin, f.Host)));

            // A module row an older server wrote has no host.
            var olderId = Guid.NewGuid();
            _adapter.Put(Encoding.UTF8.GetBytes($"ProductLogs_{olderId}"), Encoding.UTF8.GetBytes(
                $$"""{"ProductId":"{{olderId}}","ModuleFolders":[{"Module":"Api","Folder":"/var/log/api","Origin":0}]}"""));
            Assert.Contains(_worker.ReadAllProductLogs().Rows, r => r.ModuleFolders?.Count == 1 && r.ModuleFolders[0].Folder == "/var/log/api" && r.ModuleFolders[0].Host is null);

            var type = Assert.Single(_worker.ReadAllLogProductTypes().Rows);
            Assert.Equal(("info", "* Info.log", "p"), (type.Modules[0].Kinds[0].Name, type.Modules[0].Kinds[0].Mask, type.Modules[0].Kinds[0].Parsing));
            Assert.Equal((@"^\d", ".a = 1"), (type.Parsings[0].StartPattern, type.Parsings[0].Vrl));
            Assert.Equal(("Api", "counters"), (type.SwitchedOffKinds.Single().Module, type.SwitchedOffKinds.Single().Kind));

            // A row an older server wrote has none.
            _adapter.Put(Encoding.UTF8.GetBytes("LogProductType_older"), Encoding.UTF8.GetBytes("""{"Name":"older"}"""));
            var older = _worker.ReadAllLogProductTypes().Rows.Single(t => t.Name == "older");
            Assert.Null(older.Modules);
            Assert.Null(older.Parsings);
            Assert.Null(older.SwitchedOffKinds);
        }

        [Fact]
        public void ARowWrittenBeforeTheRename_ReadsItsApplicationAndLog_AsModuleAndKind()
        {
            // #2118 renamed the fields to module and kind; the rows keep the first names, so a row of an older server reads.
            var productId = Guid.NewGuid();
            _adapter.Put(Encoding.UTF8.GetBytes($"ProductLogs_{productId}"), Encoding.UTF8.GetBytes(
                $$"""{"ProductId":"{{productId}}","Sources":[{"Id":"src-1","Kind":0,"Application":"web","Log":"main"}]}"""));
            _adapter.Put(Encoding.UTF8.GetBytes("LogProductType_gateway"), Encoding.UTF8.GetBytes(
                """{"Name":"gateway","ParsingRules":[{"Id":"r","Application":"api*","Log":"audit"}],"ClassRoutes":[{"Application":"a","Log":"b","Class":"long"}]}"""));

            var source = Assert.Single(Assert.Single(_worker.ReadAllProductLogs().Rows).Sources);
            Assert.Equal(("web", "main"), (source.Module, source.LogKind));

            var type = Assert.Single(_worker.ReadAllLogProductTypes().Rows);
            Assert.Equal(("api*", "audit"), (type.ParsingRules[0].Module, type.ParsingRules[0].Kind));
            Assert.Equal(("a", "b"), (type.ClassRoutes[0].Module, type.ClassRoutes[0].Kind));

            var written = JsonSerializer.Serialize(new LogSourceEntity { Module = "web", LogKind = "main" });
            Assert.Contains("\"Application\":\"web\"", written, StringComparison.Ordinal);
            Assert.Contains("\"Log\":\"main\"", written, StringComparison.Ordinal);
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
            _worker.PutLogTypeSensors(new LogTypeSensorsEntity { TypeName = "gateway", Revision = 1 });
            _worker.PutLogTypeQueries(new LogTypeQueriesEntity { TypeName = "gateway", Revision = 1 });
            _worker.PutLogSensorState(new LogSensorStateEntity());

            Assert.Equal(before, _worker.GetSensorTypes().Count);
        }


        // === The sensors from logs (#2041) ===

        [Fact]
        public void TheLogBasedSensorsOfAType_ReadBackAsWritten_AndAreRemoved()
        {
            _worker.PutLogTypeSensors(new LogTypeSensorsEntity
            {
                TypeName = "gateway",
                Revision = 4,
                Definitions =
                [
                    new LogSensorDefinitionEntity
                    {
                        Id = "sensor-1", Name = "Errors", Description = "d", Filter = "level:=error", Stat = 0, Group = 0,
                        PeriodMinutes = 5, WindowMinutes = 15, Unit = 1100, AlertOperation = 0, AlertTarget = 10,
                    },
                    new LogSensorDefinitionEntity { Id = "sensor-2", Name = "Bytes", Stat = 1, Field = "bytes", Group = 1, PeriodMinutes = 1, WindowMinutes = 1 },
                ],
            });

            var row = Assert.Single(_worker.ReadAllLogTypeSensors().Rows);

            Assert.Equal("gateway", row.TypeName);
            Assert.Equal(4, row.Revision);
            Assert.Equal(["sensor-1", "sensor-2"], row.Definitions.Select(d => d.Id));
            Assert.Equal("level:=error", row.Definitions[0].Filter);
            Assert.Equal((byte)0, row.Definitions[0].AlertOperation);
            Assert.Equal(10, row.Definitions[0].AlertTarget);
            Assert.Equal(1100, row.Definitions[0].Unit);
            Assert.Null(row.Definitions[1].AlertOperation);
            Assert.Equal("bytes", row.Definitions[1].Field);

            _worker.RemoveLogTypeSensors("gateway");

            Assert.Empty(_worker.ReadAllLogTypeSensors().Rows);
        }

        [Fact]
        public void ALogBasedSensorsRow_OfAnotherType_IsReportedByItsKey()
        {
            _adapter.Put(Encoding.UTF8.GetBytes("LogTypeSensors_gateway"), JsonSerializer.SerializeToUtf8Bytes(new LogTypeSensorsEntity { TypeName = "other" }));
            _adapter.Put(Encoding.UTF8.GetBytes("LogTypeSensors_broken"), [0x7B, 0xFF]);

            var rows = _worker.ReadAllLogTypeSensors();

            Assert.Empty(rows.Rows);
            Assert.Equal(["LogTypeSensors_broken", "LogTypeSensors_gateway"], rows.UnreadableKeys.Order());
        }

        // === The saved queries of a type (#2043) ===

        [Fact]
        public void TheSavedQueriesOfAType_ReadBackAsWritten_AndAreRemoved()
        {
            _worker.PutLogTypeQueries(new LogTypeQueriesEntity
            {
                TypeName = "gateway",
                Revision = 3,
                Queries =
                [
                    new LogSavedQueryEntity { Id = "query-1", Name = "Errors", Description = "d", Language = "logsql", Query = "level:=error | stats count()" },
                    new LogSavedQueryEntity { Id = "slow", Name = "Slow", Language = "logsql", Query = "latency:>500" },
                ],
            });
            _worker.PutLogTypeSensors(new LogTypeSensorsEntity { TypeName = "gateway", Revision = 1 });

            var row = Assert.Single(_worker.ReadAllLogTypeQueries().Rows);

            Assert.Equal(("gateway", 3L), (row.TypeName, row.Revision));
            Assert.Equal(["query-1", "slow"], row.Queries.Select(q => q.Id));
            Assert.Equal(("Errors", "d", "logsql", "level:=error | stats count()"), (row.Queries[0].Name, row.Queries[0].Description, row.Queries[0].Language, row.Queries[0].Query));
            Assert.Null(row.Queries[1].Description);

            // The rows of the type's sensors are not taken for queries, nor the other way round.
            Assert.Equal(1, Assert.Single(_worker.ReadAllLogTypeSensors().Rows).Revision);

            _worker.RemoveLogTypeQueries("gateway");

            Assert.Empty(_worker.ReadAllLogTypeQueries().Rows);
            Assert.Single(_worker.ReadAllLogTypeSensors().Rows);
        }

        [Fact]
        public void ASavedQueriesRow_OfAnotherType_OrThatDoesNotRead_IsReportedByItsKey()
        {
            _adapter.Put(Encoding.UTF8.GetBytes("LogTypeQueries_gateway"), JsonSerializer.SerializeToUtf8Bytes(new LogTypeQueriesEntity { TypeName = "other" }));
            _adapter.Put(Encoding.UTF8.GetBytes("LogTypeQueries_broken"), [0x7B, 0xFF]);

            var rows = _worker.ReadAllLogTypeQueries();

            Assert.Empty(rows.Rows);
            Assert.Equal(["LogTypeQueries_broken", "LogTypeQueries_gateway"], rows.UnreadableKeys.Order());
            Assert.Throws<ArgumentException>(() => _worker.PutLogTypeQueries(new LogTypeQueriesEntity()));
        }

        [Fact]
        public void TheLogSensorState_ReadsBackAsWritten()
        {
            var productId = Guid.NewGuid();

            Assert.Null(_worker.ReadLogSensorState());

            _worker.PutLogSensorState(new LogSensorStateEntity
            {
                Cursors = [new LogSensorCursorEntity { Job = "streams|short|0:0", EndTicks = 638_000_000_000_000_000 }],
                Streams =
                [
                    new LogSensorStreamEntity
                    {
                        ProductId = productId, Module = "web", Kind = "-", Class = "short", Tenant = "0:0",
                        SeenTicks = 5, LastLineTicks = 4, Posting = ["credentials", "gateway/sensor-1"],
                    },
                ],
                Products = [new LogSensorPostingEntity { ProductId = productId, Key = "gateway/sensor-2" }],
            });

            var state = _worker.ReadLogSensorState();

            Assert.Equal(638_000_000_000_000_000, Assert.Single(state.Cursors).EndTicks);
            var stream = Assert.Single(state.Streams);
            Assert.Equal(productId, stream.ProductId);
            Assert.Equal(["credentials", "gateway/sensor-1"], stream.Posting);
            Assert.Equal("gateway/sensor-2", Assert.Single(state.Products).Key);
        }
    }
}
