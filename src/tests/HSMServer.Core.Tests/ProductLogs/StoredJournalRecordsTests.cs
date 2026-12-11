using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HSMDatabase.AccessManager;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMDatabase.DatabaseWorkCore;
using HSMDatabase.LevelDB;
using HSMDatabase.Settings;
using HSMServer.Core.Cache;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The deletion of stored lines by filter (#2043) and the log-based sensors of a product type (#2041) left the server
    /// (#2034), the journal records of what was done with them did not. A server opens a journal that holds them, reads them,
    /// writes its own records beside them, and leaves every one of them byte for byte as it was.
    /// </summary>
    public sealed class StoredJournalRecordsTests : IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private static readonly Guid ProductId = new("1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2043");

        // A deletion of a name no product has, and every stop, is on the settings of all products.
        private static readonly Guid Global = ProductLogsService.GlobalSettingsEntityId;

        // Saving the sensors of a type was journaled under the type: this is the id of "gateway".
        private static readonly Guid GatewayType = new("c0c449fa-bbbd-6536-9bec-0719f1288577");

        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-journal-records-{Guid.NewGuid():N}");
        private readonly IDatabaseSettings _settings;

        // As the server that had the feature wrote them: the parameterless serializer, successive ticks for one deletion.
        private readonly Dictionary<JournalKey, string> _rows;


        public StoredJournalRecordsTests()
        {
            _settings = new DatabaseSettings { DatabaseFolder = _folder, LargeFilesFolder = Path.Combine(_folder, "LargeFiles") };

            var ticks = DateTime.UtcNow.AddMinutes(-1).Ticks;

            _rows = new()
            {
                [new JournalKey(ProductId, ticks)] =
                    """{"Enviroment":"Product logs","Initiator":"User (admin)","PropertyName":"Log deletion","OldValue":"","NewValue":"class short tenant 0:0: task 1796519614856303368, 42 line(s) counted at the preview; filter {product in (\u0022gateway\u0022)} AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z)","Path":"gateway","Kind":"productLogs","ProductId":"1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2043","ChangeSetId":null}""",
                [new JournalKey(ProductId, ticks + 1)] =
                    """{"Enviroment":"Product logs","Initiator":"User (admin)","PropertyName":"Log deletion","OldValue":"","NewValue":"class long tenant 0:0: not started (Unreachable), 7 line(s) counted at the preview; filter {product in (\u0022gateway\u0022)} AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z)","Path":"gateway","Kind":"productLogs","ProductId":"1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2043","ChangeSetId":null}""",
                [new JournalKey(Global, ticks)] =
                    """{"Enviroment":"Product logs","Initiator":"User (admin)","PropertyName":"Log deletion stopped","OldValue":"","NewValue":"class short tenant 0:0: task 1796519614856303368; filter {product in (\u0022gateway\u0022)}","Path":"product logs","Kind":"productLogs","ProductId":null,"ChangeSetId":null}""",
                [new JournalKey(GatewayType, ticks)] =
                    """{"Enviroment":"Product logs","Initiator":"User (admin)","PropertyName":"Log-based sensors","OldValue":"[]","NewValue":"[{\u0022Id\u0022:\u0022sensor-1\u0022,\u0022Name\u0022:\u0022Errors\u0022,\u0022Description\u0022:\u0022Errors of a module\u0022,\u0022Filter\u0022:\u0022level:error\u0022,\u0022Stat\u0022:0,\u0022Field\u0022:null,\u0022Group\u0022:0,\u0022PeriodMinutes\u0022:5,\u0022WindowMinutes\u0022:5,\u0022Unit\u0022:null,\u0022Alert\u0022:{\u0022Operation\u0022:0,\u0022Target\u0022:10,\u0022Symbol\u0022:\u0022\\u003E\u0022},\u0022IsInteger\u0022:true},{\u0022Id\u0022:\u0022sensor-2\u0022,\u0022Name\u0022:\u0022Fills\u0022,\u0022Description\u0022:null,\u0022Filter\u0022:\u0022level:error\u0022,\u0022Stat\u0022:0,\u0022Field\u0022:null,\u0022Group\u0022:1,\u0022PeriodMinutes\u0022:5,\u0022WindowMinutes\u0022:5,\u0022Unit\u0022:null,\u0022Alert\u0022:null,\u0022IsInteger\u0022:true},{\u0022Id\u0022:\u0022sensor-3\u0022,\u0022Name\u0022:\u0022Latency\u0022,\u0022Description\u0022:null,\u0022Filter\u0022:\u0022level:error\u0022,\u0022Stat\u0022:3,\u0022Field\u0022:\u0022latency\u0022,\u0022Group\u0022:0,\u0022PeriodMinutes\u0022:10,\u0022WindowMinutes\u0022:60,\u0022Unit\u0022:1010,\u0022Alert\u0022:null,\u0022IsInteger\u0022:false}]","Path":"product type gateway","Kind":"productLogs","ProductId":null,"ChangeSetId":null}""",
            };
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);


        [Fact]
        public void TheServer_ListsAndOpensTheRecordsOfTheRemovedFeatures_AndLeavesThemAsTheyAre()
        {
            // The journal of the week the rows are in, as a server creates it.
            WithServer((_, journal) => journal.AddRecord(new JournalRecordModel(Guid.NewGuid(), Admin, _rows.Keys.First().Time)));
            WithShard(shard =>
            {
                foreach (var (key, value) in _rows)
                    shard.Put(key.GetBytes(), Encoding.UTF8.GetBytes(value));
            });

            for (var start = 0; start < 2; start++)
            {
                WithServer((model, journal) =>
                {
                    var listed = journal.GetRecords(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));

                    Assert.Equal(2, listed.Count(r => r.PropertyName == "Log deletion" && r.ProductId == ProductId.ToString()));
                    Assert.Single(listed, r => r.PropertyName == "Log deletion stopped" && r.Key.Id == Global);

                    var opened = journal.GetRecord(_rows.Keys.First());

                    Assert.Equal(("Log deletion", "gateway", JournalKinds.ProductLogs, Admin.ToString()), (opened.PropertyName, opened.Path, opened.Kind, opened.Initiator));
                    Assert.Equal("class short tenant 0:0: task 1796519614856303368, 42 line(s) counted at the preview; " +
                                 "filter {product in (\"gateway\")} AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z)", opened.NewValue);

                    Assert.Single(listed, r => r.PropertyName == "Log-based sensors" && r.Key.Id == GatewayType);

                    var sensors = journal.GetRecord(_rows.Keys.Single(k => k.Id == GatewayType));

                    Assert.Equal(("product type gateway", JournalKinds.ProductLogs, "[]"), (sensors.Path, sensors.Kind, sensors.OldValue));
                    Assert.StartsWith("[{\"Id\":\"sensor-1\",\"Name\":\"Errors\"", sensors.NewValue);

                    // A write of today, journaled beside them.
                    Assert.True(model.CreateType($"type-{start}", null, Admin).Success);
                    Assert.Contains(journal.GetRecords(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1)), r => r.Path == $"product type type-{start}");
                });

                WithShard(shard =>
                {
                    foreach (var (key, value) in _rows)
                    {
                        Assert.True(shard.TryRead(key.GetBytes(), out var stored));
                        Assert.Equal(value, Encoding.UTF8.GetString(stored));
                    }
                });
            }
        }


        // The whole database of a server with its journal, opened, used and closed.
        private void WithServer(Action<ProductLogsService, JournalService> use)
        {
            using var database = new DatabaseCore(_settings);
            var cache = new Mock<ITreeValuesCache>();
            cache.Setup(c => c.GetProducts()).Returns([]);

            var journal = new JournalService(database);
            using var model = new ProductLogsService(database, cache.Object, journal, null);

            use(model, journal);
        }

        // The journal database of the week the rows are in, while no server has it open.
        private void WithShard(Action<LevelDBDatabaseAdapter> use)
        {
            var time = _rows.Keys.First().Time;
            var path = Directory.GetDirectories(_settings.PathToJournalDb).Single(d =>
            {
                var parts = Path.GetFileName(d).Split('_');

                return long.Parse(parts[^2]) <= time && time < long.Parse(parts[^1]);
            });

            using var shard = new LevelDBDatabaseAdapter(path);

            use(shard);
        }
    }
}
