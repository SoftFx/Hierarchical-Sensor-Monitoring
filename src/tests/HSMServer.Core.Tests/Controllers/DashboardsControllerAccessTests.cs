using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HSMServer.Attributes;
using HSMServer.Controllers;
using HSMServer.Core.Tests.Dashboards;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Dashboards;
using HSMServer.Model.Dashboards;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    public sealed class DashboardAccessFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(DashboardsControllerAccessTests);
    }


    /// <summary>
    /// #2212: dashboards had no role check. Any signed-in user, one without a role on any product
    /// included, could open and change every dashboard, and read the sensors of any product through
    /// one. Reading is filtered by the products the user has a role on; changing is the admins'.
    /// </summary>
    public sealed class DashboardsControllerAccessTests : MonitoringCoreTestsBase<DashboardAccessFixture>
    {
        public DashboardsControllerAccessTests(DashboardAccessFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false) { }


        // ---- reading: the list page

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAMember_HoldsTheBoardsWithASourceOfTheirProducts_WithThosePanelsAndSourcesOnly()
        {
            using var tree = await Tree();

            // A Viewer and a Manager of the product read the same.
            foreach (var user in new[] { tree.Member, tree.Manager })
            {
                // The foreign board holds a source of a product they have no role on: not listed.
                var board = Assert.Single(Listed(tree.Controller(user)));

                Assert.Equal(tree.Board.Id, board.Id);

                // Of the board's three panels (mixed, theirs, empty) they see the one with own/cpu.
                var mixed = Assert.Single(board.Panels);

                Assert.Equal(tree.Mixed.Id, mixed.Id);
                Assert.Equal(tree.OwnCpu.Id, Assert.Single(mixed.Sources.Values).SensorId);
                Assert.Empty(mixed.Templates);
            }
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAnOutsider_HoldsTheOtherSourceOfTheSameBoard()
        {
            using var tree = await Tree();

            var boards = Listed(tree.Controller(tree.Outsider));

            Assert.Equal(new Guid?[] { tree.Board.Id, tree.ForeignBoard.Id }.Order(), boards.Select(d => d.Id).Order());

            var board = boards.Single(d => d.Id == tree.Board.Id);

            Assert.Equal(new[] { tree.Mixed.Id, tree.Theirs.Id }.Order(), board.Panels.Select(p => p.Id).Order());
            Assert.Equal(tree.ForeignCpu.Id, Assert.Single(board.Panels.Single(p => p.Id == tree.Mixed.Id).Sources.Values).SensorId);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAUserWithoutAnyRole_IsEmpty()
        {
            using var tree = await Tree();

            Assert.Empty(Listed(tree.Controller(tree.Nobody)));
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAnAdmin_HoldsEveryBoardWhole()
        {
            using var tree = await Tree();

            var boards = Listed(tree.Controller(tree.Admin));

            Assert.Equal(2, boards.Count);

            var board = boards.Single(d => d.Id == tree.Board.Id);

            Assert.Equal(tree.Admin.Name, board.Author);
            Assert.Equal(new[] { tree.Mixed.Id, tree.Theirs.Id, tree.Empty.Id }.Order(), board.Panels.Select(p => p.Id).Order());

            var mixed = board.Panels.Single(p => p.Id == tree.Mixed.Id);

            Assert.Equal(new[] { tree.OwnCpu.Id, tree.ForeignCpu.Id }.Order(), mixed.Sources.Values.Select(s => s.SensorId).Order());
            Assert.Single(mixed.Templates);
        }

        // The last update of a panel is read off the sources the viewer sees, not through one they
        // cannot see when a product they have no role on gets a value.
        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Panel_LastUpdate_IsReadOffTheVisibleSourcesOnly()
        {
            using var tree = await Tree();

            var panel = Assert.Single(Assert.Single(Listed(tree.Controller(tree.Member))).Panels);

            Assert.True(tree.ForeignCpu.LastUpdate > tree.OwnCpu.LastUpdate);
            Assert.Equal(tree.OwnCpu.LastUpdate, panel.LastUpdate);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_FollowsTheRole_WhenItIsTakenAway()
        {
            using var tree = await Tree();

            var controller = tree.Controller(tree.Member);

            Assert.Single(Listed(controller));

            tree.Member.ProductsRoles.Clear();

            Assert.Empty(Listed(controller));
        }


        // ---- reading: the dashboard page

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_ForAMember_ShowsThePanelsWithAVisibleSource_WithTheHistoryOfThoseSources()
        {
            using var tree = await Tree();

            var result = Assert.IsType<ViewResult>(await tree.Controller(tree.Member).EditDashboard(tree.Board.Id));

            Assert.Equal(nameof(DashboardsController.EditDashboard), result.ViewName);

            var mixed = Assert.Single(Assert.IsType<DashboardViewModel>(result.Model).Panels);
            var source = Assert.Single(mixed.Sources.Values);

            Assert.Equal(tree.OwnCpu.Id, source.SensorId);
            Assert.NotEmpty(source.Values);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_OfABoardTheUserSeesNoSourceOf_IsAnsweredLikeAnUnknownId()
        {
            using var tree = await Tree();

            // The member sees nothing of the foreign board; nobody sees nothing of either. Both land
            // on the list, by the action: a relative "Dashboards" sent from /Dashboards/{id} is
            // resolved by the browser to /Dashboards/Dashboards, which is no route.
            foreach (var (user, board) in new[] { (tree.Member, tree.ForeignBoard), (tree.Nobody, tree.Board), (tree.Nobody, tree.ForeignBoard) })
            {
                var controller = tree.Controller(user);

                var refused = Assert.IsType<RedirectToActionResult>(await controller.EditDashboard(board.Id));
                var unknown = Assert.IsType<RedirectToActionResult>(await controller.EditDashboard(Guid.NewGuid()));

                Assert.Equal(nameof(DashboardsController.Index), refused.ActionName);
                Assert.Equal(unknown.ActionName, refused.ActionName);
                Assert.Equal(unknown.ControllerName, refused.ControllerName);
                Assert.Equal(unknown.Permanent, refused.Permanent);
                Assert.Null(unknown.RouteValues);
                Assert.Null(refused.RouteValues);
            }
        }

        // A link with isModify=true opens the page in its edit mode, and that mode is the admin's.
        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_OpensInEditMode_ForAnAdminOnly()
        {
            using var tree = await Tree();

            var member = await Page(tree.Controller(tree.Member), tree.Board.Id, isModify: true);
            var admin = await Page(tree.Controller(tree.Admin), tree.Board.Id, isModify: true);

            Assert.False(member.IsModify);
            Assert.True(admin.IsModify);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_FollowsTheRole_WhenItIsTakenAway()
        {
            using var tree = await Tree();

            var controller = tree.Controller(tree.Member);

            Assert.IsType<ViewResult>(await controller.EditDashboard(tree.Board.Id));

            tree.Member.ProductsRoles.Clear();

            Assert.Equal(nameof(DashboardsController.Index), Assert.IsType<RedirectToActionResult>(await controller.EditDashboard(tree.Board.Id)).ActionName);
        }


        // ---- reading: the panel partial and the feeds

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task PanelPartial_ForAMember_HoldsTheVisibleSourcesOnly()
        {
            using var tree = await Tree();

            var result = Assert.IsType<PartialViewResult>(await tree.Controller(tree.Member).GetPanel(tree.Board.Id, tree.Mixed.Id));

            Assert.Equal("_Panel", result.ViewName);
            Assert.Equal(tree.OwnCpu.Id, Assert.Single(Assert.IsType<PanelViewModel>(result.Model).Sources.Values).SensorId);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task PanelPartial_OfAPanelTheUserSeesNoSourceOf_IsAnsweredLikeAnUnknownPanel()
        {
            using var tree = await Tree();

            var controller = tree.Controller(tree.Member);

            var refused = await controller.GetPanel(tree.Board.Id, tree.Theirs.Id);
            var unknown = await controller.GetPanel(tree.Board.Id, Guid.NewGuid());

            Assert.Equal(unknown.GetType(), refused.GetType());
            Assert.IsType<BadRequestResult>(refused);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task PanelUpdates_CarryTheSourcesTheUserSees()
        {
            using var tree = await Tree();

            // The feed names a source by its own id, which is not its sensor's.
            var own = tree.Mixed.Sources.Values.Single(s => s.SensorId == tree.OwnCpu.Id).Id;
            var foreign = tree.Mixed.Sources.Values.Single(s => s.SensorId == tree.ForeignCpu.Id).Id;

            Assert.Equal(new[] { own }, UpdatedSources(tree.Controller(tree.Member), tree.Board.Id, tree.Mixed.Id));
            Assert.Equal(new[] { foreign }, UpdatedSources(tree.Controller(tree.Outsider), tree.Board.Id, tree.Mixed.Id));
            Assert.Equal(new[] { own, foreign }.Order(), UpdatedSources(tree.Controller(tree.Admin), tree.Board.Id, tree.Mixed.Id).Order());
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task PanelUpdates_OfAPanelTheUserSeesNoSourceOf_AreAnsweredLikeAnUnknownPanel()
        {
            using var tree = await Tree();

            var controller = tree.Controller(tree.Member);

            var refused = controller.GetPanelUpdates(tree.Board.Id, tree.Theirs.Id);
            var unknown = controller.GetPanelUpdates(tree.Board.Id, Guid.NewGuid());

            Assert.IsType<EmptyResult>(refused.Result);
            Assert.IsType<EmptyResult>(unknown.Result);
            Assert.Null(refused.Value);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task SourceFeed_OfASourceTheUserCannotSee_IsAnsweredLikeAnUnknownSource()
        {
            using var tree = await Tree();

            var own = tree.Mixed.Sources.Values.Single(s => s.SensorId == tree.OwnCpu.Id).Id;
            var foreign = tree.Mixed.Sources.Values.Single(s => s.SensorId == tree.ForeignCpu.Id).Id;

            Assert.IsType<JsonResult>(tree.Controller(tree.Member).Source(tree.Board.Id, tree.Mixed.Id, own));

            // The member has no role on foreign; nobody on either product.
            foreach (var (user, source) in new[] { (tree.Member, foreign), (tree.Nobody, own), (tree.Nobody, foreign) })
            {
                var controller = tree.Controller(user);

                var refused = controller.Source(tree.Board.Id, tree.Mixed.Id, source);
                var unknown = controller.Source(tree.Board.Id, tree.Mixed.Id, Guid.NewGuid());

                Assert.IsType<EmptyResult>(refused);
                Assert.IsType<EmptyResult>(unknown);
            }
        }


        // ---- the admins' alone: every change, and the helper of the editor that names a folder

        public static IEnumerable<object[]> AdminOnly() => new[]
        {
            (nameof(DashboardsController.CreateDashboard), 0),            // makes a board
            (nameof(DashboardsController.EditDashboard), 2),              // POST: the board and its panels' places
            (nameof(DashboardsController.RemoveDashboard), 1),
            (nameof(DashboardsController.GetPanel), 1),                   // makes a panel
            (nameof(DashboardsController.AddDashboardPanel), 2),          // the panel's editor page
            (nameof(DashboardsController.SaveDashboardPanel), 3),
            (nameof(DashboardsController.UpdatePanelSettings), 3),
            (nameof(DashboardsController.RemovePanel), 2),
            (nameof(DashboardsController.Relayout), 2),
            (nameof(DashboardsController.DeleteSources), 3),
            (nameof(DashboardsController.GetSource), 4),                  // adds a source by a sensor id
            (nameof(DashboardsController.GetSourceSettings), 1),          // the editor's form of a source: names the folder the client posts
            (nameof(DashboardsController.UpdateSource), 4),
            (nameof(DashboardsController.DeleteSource), 3),
            (nameof(DashboardsController.AddTemplate), 2),
            (nameof(DashboardsController.UpdateTemplate), 3),
            (nameof(DashboardsController.DeleteTemplate), 3),
            (nameof(DashboardsController.ApplyTemplate), 3),              // the scan over every product
            (nameof(DashboardsController.GetResultOfApplying), 3),
            (nameof(DashboardsController.CancelApplying), 3),
            (nameof(DashboardsController.ApplySources), 3),
        }.Select(row => new object[] { row.Item1, row.Item2 });

        [Theory]
        [MemberData(nameof(AdminOnly))]
        [Trait("Category", "Dashboard access")]
        public async Task AdminOnlyAction_IsRefusedToEveryoneButAnAdmin(string action, int arguments)
        {
            using var tree = await Tree();

            // A direct call skips the filter pipeline: the gate is asserted the way MVC runs it.
            var request = Request(action, arguments);

            foreach (var user in tree.NonAdmins)
                Assert.IsType<UnauthorizedResult>(DeclaredFilters.Refusal(tree.Controller(user), action, request));

            Assert.Null(DeclaredFilters.Refusal(tree.Controller(tree.Admin), action, request));
        }

        // Every action of the controller is one or the other: a reading action that filters by the
        // user, or one behind [AuthorizeIsAdmin]. A new action is neither until it is one.
        [Fact]
        [Trait("Category", "Dashboard access")]
        public void EveryAction_IsAReadingAction_OrTheAdmins()
        {
            foreach (var action in typeof(DashboardsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var signature = $"{action.Name}({string.Join(", ", action.GetParameters().Select(p => p.ParameterType.Name))})";
                var isRead = Reads.Contains(signature);

                Assert.True(isRead != action.IsDefined(typeof(AuthorizeIsAdminAttribute), inherit: false),
                    $"{signature} is " + (isRead ? "a reading action and must stay open" : "the admins' and must carry [AuthorizeIsAdmin]"));
            }
        }

        private static readonly string[] Reads =
        [
            $"{nameof(DashboardsController.Index)}()",
            $"{nameof(DashboardsController.EditDashboard)}(Guid, Boolean)",
            $"{nameof(DashboardsController.GetPanel)}(Guid, Guid)",
            $"{nameof(DashboardsController.GetPanelUpdates)}(Guid, Guid)",
            $"{nameof(DashboardsController.Source)}(Guid, Guid, Guid)",
        ];

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task AnAdmin_StillEdits()
        {
            using var tree = await Tree();

            var controller = tree.Controller(tree.Admin);

            // The editor page of the mixed panel: both sources and the template.
            var editor = Assert.IsType<ViewResult>(await controller.AddDashboardPanel(tree.Board.Id, tree.Mixed.Id));
            var panel = Assert.IsType<PanelViewModel>(editor.Model);

            Assert.Equal("AddDashboardPanel", editor.ViewName);
            Assert.Equal(2, panel.Sources.Count);
            Assert.Single(panel.Templates);

            Assert.IsType<OkResult>(controller.RemovePanel(tree.Board.Id, tree.Empty.Id));
            Assert.False(tree.Board.Panels.ContainsKey(tree.Empty.Id));

            var created = Assert.IsType<RedirectToActionResult>(await controller.CreateDashboard());

            Assert.Equal(nameof(DashboardsController.EditDashboard), created.ActionName);
            Assert.Equal(true, created.RouteValues["isModify"]);
        }


        private async Task<DashboardAccessTree> Tree() => await DashboardAccessTree.BuildAsync(_valuesCache, _databaseCoreManager.DatabaseCore);

        private static List<DashboardViewModel> Listed(DashboardsController controller) =>
            Assert.IsType<List<DashboardViewModel>>(Assert.IsType<ViewResult>(controller.Index()).Model);

        private static async Task<DashboardViewModel> Page(DashboardsController controller, Guid boardId, bool isModify) =>
            Assert.IsType<DashboardViewModel>(Assert.IsType<ViewResult>(await controller.EditDashboard(boardId, isModify)).Model);

        // The ids of the sources a panel's update feed carries.
        private static List<Guid> UpdatedSources(DashboardsController controller, Guid boardId, Guid panelId)
        {
            var updates = controller.GetPanelUpdates(boardId, panelId);

            Assert.Null(updates.Result);

            var ids = new List<Guid>();

            foreach (dynamic update in (IEnumerable)updates.Value)
                ids.Add((Guid)update.id);

            return ids;
        }

        // What a request of the admins' action carries: a value for a value parameter, nothing for a
        // model. The action is told from a reading overload of its name (EditDashboard, GetPanel) by
        // the admin gate every one of them carries.
        private static object[] Request(string action, int arguments)
        {
            var method = typeof(DashboardsController).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m => m.Name == action && m.GetParameters().Length == arguments && m.IsDefined(typeof(AuthorizeIsAdminAttribute), inherit: false));

            return method.GetParameters()
                .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                .ToArray();
        }
    }
}
