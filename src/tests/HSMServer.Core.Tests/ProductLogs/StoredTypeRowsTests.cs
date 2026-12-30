using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HSMDatabase.AccessManager;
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
    /// The saved queries (#2043) and the log-based sensors (#2041) of a product type left the server (#2034), and the rows
    /// earlier builds stored did not: a server opens a database that holds them, loads and changes the product types, and
    /// leaves every one of those rows byte for byte as it was.
    /// </summary>
    public sealed class StoredTypeRowsTests : IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        // As the server that had the features wrote them: the parameterless serializer, "LogTypeQueries_<type name>" and
        // "LogTypeSensors_<type name>". The last two of each could not be read by it either.
        private static readonly Dictionary<string, byte[]> Rows = new()
        {
            ["LogTypeQueries_gateway"] = Encoding.UTF8.GetBytes(
                """{"TypeName":"gateway","Queries":[{"Id":"query-1","Name":"Errors","Description":"Errors by host","Language":"logsql","Query":"level:error | stats by (host) count()"},{"Id":"slow","Name":"Slow","Description":null,"Language":"logsql","Query":"latency:>500"}],"Revision":3}"""),
            ["LogTypeQueries_renamed"] = Encoding.UTF8.GetBytes(
                """{"TypeName":"renamed","Queries":[{"Id":"query-1","Name":"Fills","Description":null,"Language":"logsql","Query":"fill"}],"Revision":1}"""),
            ["LogTypeQueries_no-such-type"] = Encoding.UTF8.GetBytes("""{"TypeName":"no-such-type","Queries":[],"Revision":2}"""),
            ["LogTypeQueries_other"] = Encoding.UTF8.GetBytes("""{"TypeName":"another","Queries":null,"Revision":1}"""),
            ["LogTypeQueries_broken"] = [0x7B, 0xFF],

            ["LogTypeSensors_gateway"] = Encoding.UTF8.GetBytes(
                """{"TypeName":"gateway","Definitions":[{"Id":"sensor-1","Name":"Errors","Description":"Errors of a module","Filter":"level:error","Stat":0,"Field":null,"Group":0,"PeriodMinutes":5,"WindowMinutes":5,"Unit":null,"AlertOperation":0,"AlertTarget":10},{"Id":"sensor-2","Name":"Fills","Description":null,"Filter":"level:error","Stat":0,"Field":null,"Group":1,"PeriodMinutes":5,"WindowMinutes":5,"Unit":null,"AlertOperation":null,"AlertTarget":null},{"Id":"sensor-3","Name":"Latency","Description":null,"Filter":"level:error","Stat":3,"Field":"latency","Group":0,"PeriodMinutes":10,"WindowMinutes":60,"Unit":1010,"AlertOperation":null,"AlertTarget":null}],"Revision":1}"""),
            ["LogTypeSensors_renamed"] = Encoding.UTF8.GetBytes(
                """{"TypeName":"renamed","Definitions":[{"Id":"fills","Name":"Fills","Description":null,"Filter":null,"Stat":0,"Field":null,"Group":1,"PeriodMinutes":5,"WindowMinutes":5,"Unit":null,"AlertOperation":null,"AlertTarget":null}],"Revision":4}"""),
            ["LogTypeSensors_no-such-type"] = Encoding.UTF8.GetBytes("""{"TypeName":"no-such-type","Definitions":[],"Revision":2}"""),
            ["LogTypeSensors_other"] = Encoding.UTF8.GetBytes("""{"TypeName":"another","Definitions":null,"Revision":1}"""),
            ["LogTypeSensors_broken"] = [0x7B, 0xFF],
        };

        private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hsm-type-rows-{Guid.NewGuid():N}");
        private readonly IDatabaseSettings _settings;


        public StoredTypeRowsTests()
        {
            _settings = new DatabaseSettings { DatabaseFolder = _folder, LargeFilesFolder = Path.Combine(_folder, "LargeFiles") };
        }

        public void Dispose() => Directory.Delete(_folder, recursive: true);


        [Fact]
        public void TheServer_LoadsAndChangesTheTypes_AndLeavesTheRowsOfTheRemovedFeaturesAsTheyAre()
        {
            WithModel(model =>
            {
                Assert.True(model.CreateType("gateway", null, Admin).Success);
                Assert.True(model.CreateType("spare", null, Admin).Success);
            });
            WithRows(database =>
            {
                foreach (var (key, value) in Rows)
                    database.Put(Encoding.UTF8.GetBytes(key), value);
            });

            WithModel(model =>
            {
                // The rows hold nothing up: they are no part of the model, the unreadable ones included.
                Assert.Empty(model.UnreadableRows);
                Assert.Equal(["gateway", "spare"], model.GetProductTypes().Where(t => t.Name is not (ProductLogsService.AgentTemplateName or ProductLogsService.ServerTemplateName)).Select(t => t.Name).Order());

                // Saved.
                Assert.True(model.UpdateTypeDescription("gateway", "changed", Admin).Success);
                Assert.True(model.SetTypeRules("gateway", new LogTypeRules { DefaultClass = "long" }, null, Admin).Success);
                Assert.True(model.SetTypeSources("gateway", [], Admin).Success);

                // Renamed the one way a type can be: created under the new name and deleted under the old one. Both names
                // have a row of their own.
                Assert.True(model.CreateType("renamed", "changed", Admin).Success);
                Assert.True(model.DeleteType("gateway", Admin).Success);
            });
            AssertRowsAsStored();

            // A restart after the changes, and a type of the deleted one's name again.
            WithModel(model =>
            {
                Assert.Empty(model.UnreadableRows);
                Assert.Equal(["renamed", "spare"], model.GetProductTypes().Where(t => t.Name is not (ProductLogsService.AgentTemplateName or ProductLogsService.ServerTemplateName)).Select(t => t.Name).Order());
                Assert.True(model.CreateType("gateway", null, Admin).Success);
            });
            AssertRowsAsStored();
        }


        private void AssertRowsAsStored() => WithRows(database =>
        {
            var stored = database.GetAllKeyValuePairsStartingWith("LogTypeQueries_"u8.ToArray())
                .Concat(database.GetAllKeyValuePairsStartingWith("LogTypeSensors_"u8.ToArray()))
                .ToDictionary(r => Encoding.UTF8.GetString(r.Key), r => r.Value);

            Assert.Equal(Rows.Keys.Order(), stored.Keys.Order());

            foreach (var (key, value) in Rows)
                Assert.Equal(value, stored[key]);
        });

        // The whole database of a server, opened, used and closed.
        private void WithModel(Action<ProductLogsService> use)
        {
            using var database = new DatabaseCore(_settings);
            var cache = new Mock<ITreeValuesCache>();
            cache.Setup(c => c.GetProducts()).Returns([]);

            using var model = new ProductLogsService(database, cache.Object, new Mock<IJournalService>().Object, null);

            use(model);
        }

        // The configuration database itself, while no server has it open.
        private void WithRows(Action<LevelDBDatabaseAdapter> use)
        {
            using var database = new LevelDBDatabaseAdapter(_settings.PathToEnvironmentDb);

            use(database);
        }
    }
}
