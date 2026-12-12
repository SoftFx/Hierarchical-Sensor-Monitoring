using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMServer.Authentication;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Folders;
using HSMServer.Model.AccessKeysViewModels;
using HSMServer.Model.Authentication;
using HSMServer.Model.Folders;
using HSMServer.Model.Folders.ViewModels;
using HSMServer.Model.History;
using HSMServer.Model.TreeViewModel;
using HSMServer.Model.UserTreeShallowCopy;
using HSMServer.Model.ViewModel;
using HSMServer.Notifications.Chats;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Views
{
    // Names and paths come from outside: a sensor path from whoever holds an access key of the product,
    // a folder or key name from a manager. The views render them as text. Each test renders one compiled
    // view with a name made of markup and asserts the name arrives HTML-encoded: no element of the name
    // reaches the page.
    public class EncodedOutputViewTests
    {
        private const string Markup = "<img src=x onerror=alert(1)>";
        private const string Encoded = "&lt;img src=x onerror=alert(1)&gt;";

        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly User _admin = new("admin") { IsAdmin = true };

        private readonly FolderModel _folder;
        private readonly ProductModel _product;
        private readonly BaseSensorModel _sensor;
        private readonly BaseSensorModel _file;
        private readonly BaseSensorModel _quoted;
        private readonly TreeViewModel _tree;


        public EncodedOutputViewTests()
        {
            // A name short enough not to be cut by the tree (GetShortNodeName).
            _folder = new FolderModel(EntitiesFactory.BuildFolderEntity() with { DisplayName = Markup });
            _product = new ProductModel(EntitiesFactory.BuildProductEntity(name: Markup) with
            {
                Id = Guid.NewGuid().ToString(),
                FolderId = _folder.Id.ToString(),
            });

            _sensor = AddSensor(Markup, SensorType.Integer);
            _file = AddSensor("report", SensorType.File);
            _quoted = AddSensor("say \"hi\"", SensorType.Integer);

            var key = new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(name: Markup, productId: _product.Id.ToString()));
            _product.AccessKeys.TryAdd(key.Id, key);

            var folder = _folder;
            _folders.Setup(f => f.TryGetValueById(_folder.Id, out It.Ref<FolderModel>.IsAny))
                .Returns(true)
                .Callback(new TryGetFolderById((Guid? _, out FolderModel found) => found = folder));

            _cache.Setup(c => c.GetProducts()).Returns([_product]);
            _users.Setup(u => u.GetUsers(It.IsAny<Func<User, bool>>())).Returns([]);
            _users.Setup(u => u.GetManagers(It.IsAny<Guid>())).Returns([new User(Markup)]);

            _tree = new TreeViewModel(_cache.Object, _folders.Object, _users.Object);
        }


        [Fact]
        public async Task TreeSensor_ShowsTheSensorNameAsText()
        {
            var html = await Render("~/Views/Tree/_TreeSensor.cshtml", new SensorShallowModel(_tree.Sensors[_sensor.Id], _admin));

            AssertEncoded(html);
        }

        [Fact]
        public void TreeMetadata_CarriesANameWithQuotesAsOneJsonString()
        {
            // data-jstree is JSON the tree script parses: the title is written as a JSON string, so a
            // quote in a name stays part of the name.
            var json = new SensorShallowModel(_tree.Sensors[_quoted.Id], _admin).ToJSTree();

            using var document = System.Text.Json.JsonDocument.Parse(json);

            Assert.Equal("say \"hi\"", document.RootElement.GetProperty("title").GetString());
        }

        [Fact]
        public async Task TreeNode_ShowsNodeAndSensorNamesAsText()
        {
            var html = await Render("~/Views/Tree/_TreeNode.cshtml", BuildNode());

            AssertEncoded(html);
        }

        [Fact]
        public async Task TreeFolder_ShowsTheFolderNameAsText()
        {
            var folder = new FolderShallowModel(_folder, _admin);

            folder.AddChild(BuildNode(), _admin);

            var html = await Render("~/Views/Tree/_TreeFolder.cshtml", folder);

            AssertEncoded(html);
        }

        [Fact]
        public async Task SensorPage_ShowsThePathInTheHeaderAsText()
        {
            var html = await Render("~/Views/Home/_MetaInfo.cshtml", new SensorInfoViewModel(_tree.Sensors[_sensor.Id]));

            Assert.Contains($"{Encoded}/{Encoded}", html);
            AssertEncoded(html);
        }

        [Fact]
        public async Task AccessKeysTables_ShowProductPathAndKeyNameAsText()
        {
            foreach (var fullTable in new[] { true, false })
            {
                var model = new AccessKeyTableViewModel { FullTable = fullTable, Keys = [.. _tree.AccessKeys.Values] };

                var html = await Render("~/Views/AccessKeys/_AllAccessKeys.cshtml", model);

                AssertEncoded(html);
            }
        }

        [Fact]
        public async Task ProductList_ShowsProductAndFolderNamesAsText()
        {
            var model = new FolderViewModel(_folder, [new ProductViewModel(_tree.Nodes[_product.Id], _users.Object)]);

            AssertEncoded(await Render("~/Views/Product/_ProductList.cshtml", model));
            AssertEncoded(await Render("~/Views/Product/_FolderAccordion.cshtml", model));
        }

        [Fact]
        public async Task FolderPage_ShowsItsProductNamesAsText()
        {
            var model = new FolderProductsViewModel([], []);

            model.InitFolderProducts(new Dictionary<Guid, ProductNodeViewModel> { [_product.Id] = _tree.Nodes[_product.Id] });

            AssertEncoded(await Render("~/Views/Folders/_Products.cshtml", model));
        }

        [Fact]
        public async Task ChatPage_ShowsItsFolderNamesAsText()
        {
            var model = new HSMServer.Model.Notifications.ChatFoldersViewModel([_folder], [_folder]);

            AssertEncoded(await Render("~/Views/Notifications/_ChatFolders.cshtml", model));
        }

        [Fact]
        public async Task RecentFiles_KeepTheFileExtensionOutOfScript()
        {
            // An extension is free text from the collector. It used to be written into inline handlers as a
            // quoted script string; now it travels as a data attribute, which is only ever read as text. The list is a
            // page of the File sensor page (#1886): its handlers live in _SensorFileContent and read the attributes.
            const string extension = "x'+alert(1)+'";

            var page = new HSMServer.Model.FileSensors.FileValuesPageViewModel
            {
                EncodedId = _file.Id.ToString(),
                Rows =
                [
                    HSMServer.Model.FileSensors.FileValueRowViewModel.From(new FileValue { Name = "first", Extension = "txt", Value = [], Time = DateTime.UtcNow }),
                    HSMServer.Model.FileSensors.FileValueRowViewModel.From(new FileValue { Name = "second", Extension = extension, Value = [], Time = DateTime.UtcNow.AddSeconds(1) }),
                ],
            };

            var html = await Render("~/Views/Home/_FileAccordions.cshtml", page);

            Assert.Contains("data-extension='x&#x27;&#x2B;alert(1)&#x2B;&#x27;'", html);

            // No handler attribute at all, so none carries the extension; the raw payload and any script are absent.
            Assert.DoesNotContain("onclick", html);
            Assert.DoesNotContain(extension, html);
            Assert.DoesNotContain("<script", html);
        }


        [Fact]
        public async Task ProductLogsPage_CarriesNamesInItsJsonBlock_AsEscapedText()
        {
            // A log name or a store name can be any text a write-login holder sends (#2043): the page carries the products
            // and types as JSON in a script block of type application/json, where < and > are \u escapes, so no value can
            // close the block or open an element; the scripts then write it with textContent only.
            var model = new HSMServer.Model.ProductLogsPage.ProductLogsPageViewModel("names", _product.Id,
            [
                new HSMServer.Model.ManagementApi.ProductLogs.ProductLogsListItemDto
                {
                    ProductId = _product.Id,
                    ProductName = Markup + "</script><script>alert(2)</script>",
                    FolderName = Markup,
                    ProductType = Markup,
                    LogsInUse = true,
                },
            ], [Markup], typeName: Markup, section: "masking");

            var html = await Render("~/Views/ProductLogs/Index.cshtml", model);

            Assert.DoesNotContain("<img src=x", html);
            Assert.DoesNotContain("alert(2)</script>", html);
            Assert.Contains("\\u003Cimg src=x onerror=alert(1)\\u003E", html);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, "</script>"));
            Assert.Contains("name=\"__RequestVerificationToken\"", html);

            var start = html.IndexOf("<script id=\"productLogsData\" type=\"application/json\">", StringComparison.Ordinal);
            Assert.True(start >= 0);
            var json = html[(html.IndexOf('>', start) + 1)..html.IndexOf("</script>", start, StringComparison.Ordinal)];

            using var document = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal(Markup + "</script><script>alert(2)</script>", document.RootElement.GetProperty("products")[0].GetProperty("productName").GetString());
            Assert.Equal("names", document.RootElement.GetProperty("tab").GetString());

            // The type to open on the Product types tab (step 8.4) is in the block the same way.
            Assert.Equal(Markup, document.RootElement.GetProperty("typeName").GetString());
            Assert.Equal("masking", document.RootElement.GetProperty("section").GetString());

            // The types tab is markup of the view only: its data arrives from the JSON actions.
            Assert.Contains("id=\"pl-pane-types\"", html);
            Assert.DoesNotContain("coming in a later step", html[html.IndexOf("id=\"pl-pane-types\"", StringComparison.Ordinal)..html.IndexOf("id=\"pl-pane-hosts\"", StringComparison.Ordinal)]);

            // So is the Hosts tab (step 8.6): hosts arrive from the JSON actions.
            Assert.Contains("<option value=\"notApplied\">", html[html.IndexOf("id=\"pl-pane-hosts\"", StringComparison.Ordinal)..]);

            // The Store and Deletion tabs left the page (#2034), their buttons with them.
            Assert.DoesNotContain("pl-pane-store", html);
            Assert.DoesNotContain("pl-tab-store", html);
            Assert.DoesNotContain("pl-pane-deletion", html);
            Assert.DoesNotContain("pl-tab-deletion", html);

            // No tab is a placeholder any more.
            Assert.DoesNotContain("coming in a later step", html);
        }

        // The first version shows the two tabs of the simple path (#2118, owner 2026-12-12); the others are hidden, not
        // removed: their buttons and panes stay, so their address and the links between tabs open them, and the tab the
        // address opened is in the strip.
        [Theory]
        [InlineData("modules")]
        [InlineData("products")]
        [InlineData("hosts")]
        public async Task ProductLogsPage_ShowsTheTwoSimpleTabs_AndKeepsTheHiddenOnes(string tab)
        {
            var model = new HSMServer.Model.ProductLogsPage.ProductLogsPageViewModel(tab, null, [], []);

            var html = await Render("~/Views/ProductLogs/Index.cshtml", model);

            foreach (var each in HSMServer.Model.ProductLogsPage.ProductLogsPageViewModel.Tabs)
            {
                var button = html.IndexOf($"id=\"pl-tab-{each}\"", StringComparison.Ordinal);
                Assert.True(button > 0, each);
                Assert.Contains($"id=\"pl-pane-{each}\"", html);

                var item = html.LastIndexOf("<li", button, StringComparison.Ordinal);
                var hidden = html[item..button].Contains("d-none", StringComparison.Ordinal);
                Assert.Equal(each is not ("modules" or "kinds") && each != tab, hidden);
            }
        }

        [Fact]
        public async Task ProductLogsPage_CarriesTheHostsFiltersOfItsLink_InItsJsonBlock()
        {
            var model = new HSMServer.Model.ProductLogsPage.ProductLogsPageViewModel("hosts", null, [], [], hostPlatform: "windows", hostState: Markup);

            var html = await Render("~/Views/ProductLogs/Index.cshtml", model);
            var start = html.IndexOf("<script id=\"productLogsData\" type=\"application/json\">", StringComparison.Ordinal);
            var json = html[(html.IndexOf('>', start) + 1)..html.IndexOf("</script>", start, StringComparison.Ordinal)];

            using var document = System.Text.Json.JsonDocument.Parse(json);
            Assert.Equal("hosts", document.RootElement.GetProperty("tab").GetString());
            Assert.Equal("windows", document.RootElement.GetProperty("hostPlatform").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, document.RootElement.GetProperty("hostState").ValueKind);
            Assert.DoesNotContain("<img src=x", html);

            // The scripts find their elements by id: a tab that reused another's id would write into the other tab.
            var ids = System.Text.RegularExpressions.Regex.Matches(html, " id=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
            Assert.Empty(ids.GroupBy(id => id).Where(g => g.Count() > 1).Select(g => g.Key));
            Assert.Contains("plAllHosts", ids);
            Assert.Contains("plHosts", ids);
            Assert.Contains("pl-pane-hosts", ids);
        }

        [Fact]
        public async Task ProductPage_LinksAnAdministratorToItsLogAdministration_AndNotAViewer()
        {
            var model = new ProductInfoViewModel(_tree.Nodes[_product.Id]);

            Assert.Contains($"id=\"administerLogs_{model.EncodedId}\"", await Render("~/Views/Home/_MetaInfo.cshtml", model));
            Assert.DoesNotContain("administerLogs_", await Render("~/Views/Home/_MetaInfo.cshtml", model, new User("viewer") { IsAdmin = false }));
        }


        private static void AssertEncoded(string html)
        {
            Assert.Contains(Encoded, html);
            Assert.DoesNotContain("<img src=x", html);

            // Encoded once: a second pass would show the entities themselves.
            Assert.DoesNotContain("&amp;lt;img", html);
        }

        private Task<string> Render(string view, object model, User user = null) =>
            ViewRenderer.RenderAsync(view, model, user ?? _admin, services =>
            {
                services.AddSingleton(_users.Object);
                var chats = new Mock<IChatsManager>();

                chats.Setup(c => c.GetValues()).Returns([]);
                services.AddSingleton(chats.Object);
                // The vmui links of the sensor and product pages (#2039): none without the bundled log store.
                services.AddSingleton(new HSMServer.LogStore.LogsUiLinks(HSMServer.Core.LogStore.LogStoreOptions.Off, null));
            });

        private NodeShallowModel BuildNode()
        {
            var node = new NodeShallowModel(_tree.Nodes[_product.Id], _admin, _ => true, _ => true);
            var sensor = node.AddChild(new SensorShallowModel(_tree.Sensors[_sensor.Id], _admin), _admin);

            node.ToRenderNode(sensor.Id);

            return node;
        }

        private BaseSensorModel AddSensor(string name, SensorType type)
        {
            var sensor = Infrastructure.SensorModelFactory.Build(
                EntitiesFactory.BuildSensorEntity(name: name, type: (byte)type) with { Id = Guid.NewGuid().ToString() });

            _product.AddSensor(sensor);
            _cache.Setup(c => c.GetSensor(sensor.Id)).Returns(sensor);

            return sensor;
        }


        private delegate void TryGetFolderById(Guid? id, out FolderModel folder);
    }
}
