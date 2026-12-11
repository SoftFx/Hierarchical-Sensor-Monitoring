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
    /// The deletion of stored lines by filter (#2043) left the server (#2034). It kept no row of its own; what it left in the
    /// database are the journal records of the deletions it ran and stopped. A server opens a journal that holds them, reads
    /// them, writes its own records beside them, and leaves every one of them byte for byte as it was.
    /// </summary>
    public sealed class StoredLogDeletionRecordsTests : IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private static readonly Guid ProductId = new("1c3f6f0e-7a55-4c53-9d0f-0f6f6a2b2043");

        // A deletion of a name no product has, and every stop, is on the settings of all products.
        private static readonly Guid Global = ProductLogsService.GlobalSettingsEntityId;

        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-log-deletions-{Guid.NewGuid():N}");
        private readonly IDatabaseSettings _settings;

        // As the server that had the feature wrote them: the parameterless serializer, successive ticks for one deletion.
        private readonly Dictionary<JournalKey, string> _rows;


        public StoredLogDeletionRecordsTests()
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
            };
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);


        [Fact]
        public void TheServer_ListsAndOpensTheRecordsOfTheDeletions_AndLeavesThemAsTheyAre()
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
