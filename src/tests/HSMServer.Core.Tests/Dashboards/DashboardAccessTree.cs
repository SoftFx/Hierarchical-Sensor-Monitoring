using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities.VisualEntity;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Dashboards;
using HSMServer.Folders;
using HSMServer.Model.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Dashboards
{
    /// <summary>
    /// The dashboards the access tests read and change, and the users who ask (#2212):
    /// <code>
    /// own/cpu                  integer sensor with a value stamped at T
    /// foreign/cpu              integer sensor with a value stamped at T + 1 min: the newer one
    /// own board               panels: mixed (own/cpu, foreign/cpu; a template), theirs (foreign/cpu), empty
    /// foreign board           panels: theirs (foreign/cpu) only
    /// member                   Viewer of own
    /// outsider                 Viewer of foreign
    /// manager                  Manager of own
    /// nobody                   signed in, no role at all
    /// admin                    the author of both boards
    /// </code>
    /// Built by a real <see cref="DashboardManager"/> over the real cache, as a server builds them.
    /// </summary>
    internal sealed class DashboardAccessTree : IDisposable
    {
        private static readonly DateTime Stamp = DateTime.UtcNow.AddMinutes(-5);

        private readonly Mock<IUserManager> _users = new();
        private readonly List<User> _known;

        public DashboardManager Dashboards { get; }

        public Mock<IFolderManager> Folders { get; } = new();


        public ProductModel Own { get; }

        public ProductModel Foreign { get; }

        public BaseSensorModel OwnCpu { get; }

        public BaseSensorModel ForeignCpu { get; }


        public Dashboard Board { get; }

        public Panel Mixed { get; }

        public Panel Theirs { get; }

        public Panel Empty { get; }

        public Dashboard ForeignBoard { get; }


        public User Member { get; } = new("member");

        public User Outsider { get; } = new("outsider");

        public User Manager { get; } = new("manager");

        public User Nobody { get; } = new("nobody");

        public User Admin { get; } = new("admin") { IsAdmin = true };


        /// <summary>Everyone with no right to change a dashboard: every role but the admin's, and no role at all.</summary>
        public IEnumerable<User> NonAdmins => [Member, Outsider, Manager, Nobody];


        private DashboardAccessTree(TreeValuesCache cache, IDatabaseCore database, ProductModel own, ProductModel foreign, BaseSensorModel ownCpu, BaseSensorModel foreignCpu)
        {
            Own = own;
            Foreign = foreign;
            OwnCpu = ownCpu;
            ForeignCpu = foreignCpu;

            _known = [Member, Outsider, Manager, Nobody, Admin];

            Member.ProductsRoles.Add((own.Id, ProductRoleEnum.ProductViewer));
            Manager.ProductsRoles.Add((own.Id, ProductRoleEnum.ProductManager));
            Outsider.ProductsRoles.Add((foreign.Id, ProductRoleEnum.ProductViewer));

            Dashboards = new DashboardManager(database, cache);

            Folders.Setup(f => f.GetValues()).Returns([]);

            // The list page names the author of a dashboard.
            _users.Setup(u => u.TryGetValueById(It.IsAny<Guid?>(), out It.Ref<User>.IsAny))
                .Returns((Guid? id, User _) => _known.Any(user => user.Id == id))
                .Callback(new TryGetUser((Guid? id, out User user) => user = _known.FirstOrDefault(u => u.Id == id)));

            Board = AddBoard("own board", onlyTheirs: false, out var mixed, out var theirs, out var empty);
            Mixed = mixed;
            Theirs = theirs;
            Empty = empty;

            ForeignBoard = AddBoard("foreign board", onlyTheirs: true, out _, out _, out _);
        }

        public static async Task<DashboardAccessTree> BuildAsync(TreeValuesCache cache, IDatabaseCore database)
        {
            var suffix = Guid.NewGuid().ToString("N");

            var (own, ownKey) = await AddProductAsync(cache, $"own_{suffix}");
            var (foreign, foreignKey) = await AddProductAsync(cache, $"foreign_{suffix}");

            var ownCpu = await AddSensorAsync(cache, own, ownKey, "cpu", Stamp);
            var foreignCpu = await AddSensorAsync(cache, foreign, foreignKey, "cpu", Stamp.AddMinutes(1));

            return new DashboardAccessTree(cache, database, own, foreign, ownCpu, foreignCpu);
        }

        public DashboardsController Controller(User user) =>
            new(Dashboards, _users.Object, Folders.Object) { ControllerContext = Context(user) };

        public void Dispose() => Dashboards.Dispose();


        // The foreign board is the own board without its own sources: the panel "theirs" only.
        private Dashboard AddBoard(string name, bool onlyTheirs, out Panel mixed, out Panel theirs, out Panel empty)
        {
            if (!Dashboards.TryAdd(new DashboardAdd { Name = name, AuthorId = Admin.Id }, out var board).GetAwaiter().GetResult())
                throw new InvalidOperationException($"the dashboard {name} was not added");

            mixed = onlyTheirs ? null : AddPanel(board, "mixed");
            theirs = AddPanel(board, "theirs");
            empty = onlyTheirs ? null : AddPanel(board, "empty");

            if (!theirs.TryAddSource(ForeignCpu.Id, out _, out var error))
                throw new InvalidOperationException($"the source {ForeignCpu.Path} was not added to {name}/theirs: {error}");

            if (mixed is null)
                return board;

            foreach (var sensor in new[] { OwnCpu, ForeignCpu })
                if (!mixed.TryAddSource(sensor.Id, out _, out error))
                    throw new InvalidOperationException($"the source {sensor.Path} was not added to {name}/mixed: {error}");

            if (!mixed.TryAddSubscription(out var subscription))
                throw new InvalidOperationException("the template was not added");

            subscription.NotifyUpdate(new PanelSubscriptionUpdate
            {
                PathTemplate = "*/cpu",
                Property = nameof(PlottedProperty.Value),
                Shape = nameof(PlottedShape.linear),
            });

            return board;
        }

        private static Panel AddPanel(Dashboard board, string name)
        {
            var panel = new Panel(board);

            if (!board.TryAddPanel(panel))
                throw new InvalidOperationException($"the panel {name} was not added");

            panel.NotifyUpdate(new PanelUpdate(panel.Id) { Name = name });

            return panel;
        }

        private static async Task<(ProductModel Product, Guid Key)> AddProductAsync(TreeValuesCache cache, string name)
        {
            var product = await cache.AddProductAsync(name, Guid.Empty);

            var key = cache.AddAccessKey(new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(productId: product.Id.ToString()))).Id;

            return (product, key);
        }

        private static async Task<BaseSensorModel> AddSensorAsync(TreeValuesCache cache, ProductModel product, Guid key, string path, DateTime stamp)
        {
            var result = await cache.AddSensorValueAsync(key, product.Id, SensorValuesFactory.BuildSensorValue(SensorType.Integer, path, stamp));

            if (!result.IsOk)
                throw new InvalidOperationException($"the value of {path} was not added: {result.Error}");

            if (!cache.TryGetSensorByPath(product.Id, path, out var sensor))
                throw new InvalidOperationException($"the sensor {path} was not created");

            return sensor;
        }


        private static ControllerContext Context(User user) =>
            new() { HttpContext = new DefaultHttpContext { User = user } };


        private delegate void TryGetUser(Guid? id, out User user);
    }
}
