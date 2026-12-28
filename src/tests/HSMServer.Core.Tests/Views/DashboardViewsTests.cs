using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HSMServer.Core.Tests.Dashboards;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Dashboards;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Views
{
    public sealed class DashboardViewsFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(DashboardViewsTests);
    }


    /// <summary>
    /// #2212: the pages of the dashboards as a browser receives them. The top menu, the list and the
    /// dashboard page carry what the signed-in user may see: for a Viewer the lines of their products,
    /// for an account without a role nothing, and the controls that change a dashboard for an admin only.
    /// </summary>
    public sealed class DashboardViewsTests : MonitoringCoreTestsBase<DashboardViewsFixture>
    {
        public DashboardViewsTests(DashboardViewsFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false) { }


        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Menu_ListsTheBoardsTheUserHasASourceToSee()
        {
            using var tree = await Tree();

            var member = await Menu(tree, tree.Member);
            var outsider = await Menu(tree, tree.Outsider);
            var admin = await Menu(tree, tree.Admin);

            AssertBoard(member, "own board");
            AssertNoBoard(member, "foreign board");

            AssertBoard(outsider, "own board");
            AssertBoard(outsider, "foreign board");

            AssertBoard(admin, "own board");
            AssertBoard(admin, "foreign board");
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Menu_ForAUserWithoutAnyRole_HasNoBoardAndNoListToOpen()
        {
            using var tree = await Tree();

            var menu = await Menu(tree, tree.Nobody);

            Assert.DoesNotContain("dropdown-item", menu);
            Assert.DoesNotContain("dropdown-toggle-split", menu);
        }


        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAMember_NamesThePanelsTheySee_AndOffersNoChange()
        {
            using var tree = await Tree();

            var html = await Render(tree, tree.Member, "~/Views/Dashboards/Index.cshtml", tree.Controller(tree.Member).Index());

            Assert.Contains("own board", html);
            Assert.DoesNotContain("foreign board", html);

            // The board's panels are mixed, theirs and empty; the member sees own/cpu on mixed only.
            Assert.Contains("Panels: mixed", html);
            Assert.DoesNotContain("theirs", html);
            Assert.DoesNotContain("empty", html);

            Assert.Matches(">\\s*View\\s*</a>", html);
            Assert.DoesNotContain("View/Edit", html);
            Assert.DoesNotContain("Add dashboard", html);
            Assert.DoesNotContain("Remove", html);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAUserWithoutAnyRole_SaysThereIsNothing()
        {
            using var tree = await Tree();

            var html = await Render(tree, tree.Nobody, "~/Views/Dashboards/Index.cshtml", tree.Controller(tree.Nobody).Index());

            Assert.Contains("No dashboards", html);
            Assert.DoesNotContain("own board", html);
            Assert.DoesNotContain("foreign board", html);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task List_ForAnAdmin_NamesEveryPanel_AndOffersToChange()
        {
            using var tree = await Tree();

            var html = await Render(tree, tree.Admin, "~/Views/Dashboards/Index.cshtml", tree.Controller(tree.Admin).Index());

            Assert.Contains("own board", html);
            Assert.Contains("foreign board", html);

            // The order of the panels is the storage's, not the page's.
            Assert.Matches("Panels: (?=[^<]*\\bmixed\\b)(?=[^<]*\\btheirs\\b)(?=[^<]*\\bempty\\b)", html);

            Assert.Contains("View/Edit", html);
            Assert.Contains("Add dashboard", html);
            Assert.Contains("Remove", html);
        }


        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_ForAMember_CarriesTheirLinesOnly_AndNoControlToChangeTheBoard()
        {
            using var tree = await Tree();

            // Asked for with the link that opens the edit mode: that mode is the admin's.
            var page = await tree.Controller(tree.Member).EditDashboard(tree.Board.Id, isModify: true);

            var html = await Render(tree, tree.Member, "~/Views/Dashboards/EditDashboard.cshtml", page);

            Assert.Contains(Quoted(tree.OwnCpu.FullPath), html);
            Assert.DoesNotContain(Quoted(tree.ForeignCpu.FullPath), html);

            Assert.Contains("if (true)", html);
            Assert.DoesNotContain("relayout_one", html);
            Assert.DoesNotContain("id=\"addPanel\"", html);

            // The board's name and description are shown; the form that changes them is not.
            Assert.Matches("id=\"dashboardSettings\" class=\"my-2 ?\"", html);
            Assert.Matches("id=\"editableDashboardSettings\" class=\"my-2 ?d-none\"", html);
            Assert.DoesNotContain("action-button", html);
        }

        [Fact]
        [Trait("Category", "Dashboard access")]
        public async Task Page_ForAnAdminInEditMode_CarriesEveryLine_AndTheControls()
        {
            using var tree = await Tree();

            var page = await tree.Controller(tree.Admin).EditDashboard(tree.Board.Id, isModify: true);

            var html = await Render(tree, tree.Admin, "~/Views/Dashboards/EditDashboard.cshtml", page);

            Assert.Contains(Quoted(tree.OwnCpu.FullPath), html);
            Assert.Contains(Quoted(tree.ForeignCpu.FullPath), html);

            Assert.Contains("if (false)", html);
            Assert.Contains("relayout_one", html);
            Assert.Contains("id=\"addPanel\"", html);
            Assert.Contains("action-button", html);
        }


        private async Task<DashboardAccessTree> Tree() => await DashboardAccessTree.BuildAsync(_valuesCache, _databaseCoreManager.DatabaseCore);

        private static Task<string> Menu(DashboardAccessTree tree, User user) =>
            ViewRenderer.RenderAsync("~/Views/Shared/_DashboardMenu.cshtml", null, user,
                services => services.AddSingleton<IDashboardManager>(tree.Dashboards));

        private static Task<string> Render(DashboardAccessTree tree, User user, string view, IActionResult result) =>
            ViewRenderer.RenderAsync(view, Assert.IsType<ViewResult>(result).Model, user);

        // A board's entry of the menu, by the whole text of its link.
        private static void AssertBoard(string menu, string name) =>
            Assert.True(Regex.IsMatch(menu, $"<a class=\"dropdown-item\"[^>]*>\\s*{Regex.Escape(name)}\\s*</a>"), $"no entry '{name}' in the menu");

        private static void AssertNoBoard(string menu, string name) =>
            Assert.False(Regex.IsMatch(menu, $"<a class=\"dropdown-item\"[^>]*>\\s*{Regex.Escape(name)}\\s*</a>"), $"an entry '{name}' in the menu");

        // A string inside the page's JSON, as the serializer writes it.
        private static string Quoted(string text) => $"\"{text}\"";
    }
}
