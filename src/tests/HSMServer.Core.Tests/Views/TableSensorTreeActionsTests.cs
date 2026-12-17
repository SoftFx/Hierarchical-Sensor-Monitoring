using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ColPack.Batches;
using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Authentication;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Folders;
using HSMServer.Model.Authentication;
using HSMServer.Model.TreeViewModel;
using HSMServer.Model.UserTreeShallowCopy;
using HSMServer.Model.ViewModel;
using HSMServer.Notifications.Chats;
using HSMTableBlocks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Views
{
    // #2156: a table sensor has no value, no status and nothing Grafana can read. The tree's context menu is
    // built from the metadata the server writes into each tree item, and the sensor page from its view model:
    // neither offers "Edit last value" (the status pencil) or "Enable Grafana" for a table sensor, and a table
    // sensor does not keep its node from showing Grafana as switched on for all its sensors.
    public class TableSensorTreeActionsTests
    {
        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly User _admin = new("admin") { IsAdmin = true };

        private readonly ProductModel _product;
        private readonly BaseSensorModel _integer;
        private readonly BaseSensorModel _table;
        private readonly TreeViewModel _tree;


        public TableSensorTreeActionsTests()
        {
            _product = new ProductModel(EntitiesFactory.BuildProductEntity(name: "product") with { Id = Guid.NewGuid().ToString() });

            _integer = AddSensor(Infrastructure.SensorModelFactory.Build(
                EntitiesFactory.BuildSensorEntity(name: "cpu", type: (byte)SensorType.Integer) with { Id = Guid.NewGuid().ToString() }));

            var schema = new TableSchema([new TableSchemaColumn("time", TableColumnType.Time), new TableSchemaColumn("bid", TableColumnType.Double)]);
            _table = AddSensor(new TableSensorModel(
                EntitiesFactory.BuildSensorEntity(name: "quotes", type: (byte)SensorType.Table) with
                {
                    Id = Guid.NewGuid().ToString(),
                    Table = TableSensorModel.ToEntity(schema, 1),
                }));

            _cache.Setup(c => c.GetProducts()).Returns([_product]);
            _users.Setup(u => u.GetUsers(It.IsAny<Func<User, bool>>())).Returns([]);
            _users.Setup(u => u.GetManagers(It.IsAny<Guid>())).Returns([]);

            _tree = new TreeViewModel(_cache.Object, _folders.Object, _users.Object);
        }


        [Fact]
        public void TreeMetadata_TellsTheMenuWhichSensorIsATable()
        {
            Assert.Equal("True", JsTreeField(_table, "isTableSensor"));
            Assert.Equal("False", JsTreeField(_integer, "isTableSensor"));
        }

        [Fact]
        public void A_table_sensor_does_not_keep_its_node_from_showing_Grafana_on()
        {
            // The node's "Enable/Disable Grafana" follows its sensors; a table sensor cannot take Grafana, so a node
            // whose other sensors all have it shows it as on (and offers "Disable Grafana").
            Assert.True(_integer.TryUpdate(new SensorUpdate { Id = _integer.Id, Integration = Integration.Grafana, Initiator = InitiatorInfo.System }, out var error), error);
            _tree.Sensors[_integer.Id].Update(_integer);

            var node = new NodeShallowModel(_tree.Nodes[_product.Id], _admin, _ => true, _ => true);
            node.AddChild(new SensorShallowModel(_tree.Sensors[_integer.Id], _admin), _admin);
            node.AddChild(new SensorShallowModel(_tree.Sensors[_table.Id], _admin), _admin);

            Assert.True(node.IsGrafanaEnabled);
        }

        [Fact]
        public async Task SensorPage_OffersNoStatusPencilForATableSensor()
        {
            var tableHtml = await Render("~/Views/Home/Sensor/_SensorGeneralInfo.cshtml", new SensorInfoViewModel(_tree.Sensors[_table.Id]));
            var integerHtml = await Render("~/Views/Home/Sensor/_SensorGeneralInfo.cshtml", new SensorInfoViewModel(_tree.Sensors[_integer.Id]));

            Assert.DoesNotContain("loadEditSensorStatusModal", tableHtml);
            Assert.Contains("loadEditSensorStatusModal", integerHtml);
        }


        private string JsTreeField(BaseSensorModel sensor, string name)
        {
            using var document = JsonDocument.Parse(new SensorShallowModel(_tree.Sensors[sensor.Id], _admin).ToJSTree());

            return document.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        }

        private Task<string> Render(string view, object model) =>
            ViewRenderer.RenderAsync(view, model, _admin, services =>
            {
                services.AddSingleton(_users.Object);
                var chats = new Mock<IChatsManager>();

                chats.Setup(c => c.GetValues()).Returns([]);
                services.AddSingleton(chats.Object);
            });

        private BaseSensorModel AddSensor(BaseSensorModel sensor)
        {
            _product.AddSensor(sensor);
            _cache.Setup(c => c.GetSensor(sensor.Id)).Returns(sensor);

            return sensor;
        }
    }
}
