using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Journal;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.Folders;
using HSMServer.Mcp;
using HSMServer.Model.Authentication;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.LogCatalog;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    public sealed class LogCatalogApiFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(LogCatalogApiControllerTests);
    }


    /// <summary>
    /// The log catalog (#2042) over the real log model, cache, configuration database and token evaluator: a viewer reads
    /// the catalog of the products it sees and nothing else, an unknown and an invisible product answer the same 404 (only
    /// the invisible one is a security event), a read-only token reads, and no answer holds a write address, a login, a
    /// secret, a source path or rule text.
    /// </summary>
    public sealed class LogCatalogApiControllerTests : MonitoringCoreTestsBase<LogCatalogApiFixture>, IDisposable
    {
        private static readonly string TokenId = new('C', ApiTokenMaterial.TokenIdLength);

        private readonly Guid _ownerId = Guid.NewGuid();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IApiTokenManager> _tokens = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly ConcurrentQueue<ApiTokenSecurityEvent> _events = new();
        private readonly LogStoreOptions _store = LogCatalogBuilderTests.StandardStore();
        private readonly LogStreamInventory _inventory = new();
        private readonly ProductLogsService _model;
        private readonly ApiTokenAuthorizationService _authorization;
        private readonly ClaimsPrincipal _caller;

        private User _owner;
        private ApiTokenInfo _token;


        public LogCatalogApiControllerTests(LogCatalogApiFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _owner = new User("viewer") { Id = _ownerId };
            _token = new ApiTokenInfo { EntityId = Guid.NewGuid(), OwnerUserId = _ownerId, Name = "catalog", ReadOnly = false };

            _users.Setup(u => u[_ownerId]).Returns(() => _owner);
            _tokens.Setup(t => t.IsTokenLive(TokenId)).Returns(true);
            _tokens.Setup(t => t.GetToken(TokenId)).Returns(() => _token);

            var sink = new Mock<IApiTokenSecurityEventSink>();
            sink.Setup(s => s.Record(It.IsAny<ApiTokenSecurityEvent>())).Callback<ApiTokenSecurityEvent>(_events.Enqueue);

            _authorization = new ApiTokenAuthorizationService(_users.Object, _tokens.Object, _folders.Object, _valuesCache, sink.Object);
            _model = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, new Mock<IJournalService>().Object,
                new ConfiguredLogStore(_store, new Mock<ILogStoreClient>().Object));

            _caller = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(HsmApiTokenClaims.OwnerUserId, _ownerId.ToString()), new Claim(HsmApiTokenClaims.TokenId, TokenId)],
                HsmApiTokenDefaults.AuthenticationScheme));
        }

        public void Dispose() => _model.Dispose();


        // === Who may read it ===

        [Fact]
        public void Controller_ClassCarriesManagementAreaMetadata()
        {
            var type = typeof(LogCatalogApiController);

            Assert.NotNull(type.GetCustomAttribute<ManagementApiAttribute>());
            Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Equal(HsmApiTokenDefaults.ManagementPolicy, type.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            Assert.Equal("api/v1", type.GetCustomAttribute<RouteAttribute>()?.Template);
            Assert.True(type.GetCustomAttribute<ResponseCacheAttribute>()?.NoStore);
            Assert.Equal("logs/catalog",
                typeof(LogCatalogApiController).GetMethod(nameof(LogCatalogApiController.GetLogCatalog))!.GetCustomAttribute<HttpGetAttribute>()?.Template);
        }

        [Fact]
        public async Task AViewer_ListsTheProductsItSeesWhoseLogsAreInUse_AndNothingElse()
        {
            var seen = await InUseAsync("alpha");
            var unseen = await InUseAsync("beta");
            var quiet = await AddProductAsync("gamma");
            See(seen.Id, quiet.Id);

            var catalog = Read();

            Assert.Equal([seen.Id], catalog.Items.Select(i => i.ProductId));
            Assert.Equal(1, catalog.TotalCount);
            Assert.Equal((1, 1), (catalog.Page, catalog.TotalPages));
            Assert.True(catalog.Items[0].LogsInUse);
            Assert.Empty(_events);

            _owner.IsAdmin = true;
            var all = Read(pageSize: ApiPagination.MaxPageSize).Items.Select(i => i.ProductId).ToList();

            Assert.Contains(seen.Id, all);
            Assert.Contains(unseen.Id, all);
            Assert.DoesNotContain(quiet.Id, all);
            Assert.DoesNotContain(unseen.Id.ToString(), Json(catalog));
        }

        [Fact]
        public async Task TheList_IsOrderedByName()
        {
            var b = await InUseAsync("bravo");
            var a = await InUseAsync("Alpha");
            var c = await InUseAsync("charlie");
            See(b.Id, a.Id, c.Id);

            Assert.Equal([a.Id, b.Id, c.Id], Read().Items.Select(i => i.ProductId));
        }

        [Fact]
        public async Task AnUnknownAndAnInvisibleProduct_AnswerTheSame404_OnlyTheInvisibleOneIsASecurityEvent()
        {
            var unseen = await InUseAsync("hidden");

            var unknown = Controller().GetLogCatalog(Guid.NewGuid());
            Assert.Equal(404, StatusOf(unknown));
            Assert.Empty(_events);

            var invisible = Controller().GetLogCatalog(unseen.Id);
            Assert.Equal(404, StatusOf(invisible));

            Assert.Equal(Json(BodyOf(unknown)), Json(BodyOf(invisible)));

            var recorded = Assert.Single(_events);
            Assert.Equal(ApiTokenSecurityEventKind.AuthorizationNotFound, recorded.Kind);
            Assert.Equal("read", recorded.Operation);
        }

        [Fact]
        public async Task AReadOnlyToken_Reads()
        {
            var product = await InUseAsync("readonly");
            See(product.Id);
            _token = _token with { ReadOnly = true };

            Assert.Equal(200, StatusOf(Controller().GetLogCatalog(product.Id)));
            Assert.Equal([product.Id], Read().Items.Select(i => i.ProductId));
            Assert.Empty(_events);
        }

        [Fact]
        public async Task OneProductById_IsGivenAlsoWhenItsLogsAreNotInUse()
        {
            var quiet = await AddProductAsync("quiet");
            See(quiet.Id);

            var catalog = Read(quiet.Id);

            var item = Assert.Single(catalog.Items);
            Assert.False(item.LogsInUse);
            Assert.Equal(quiet.DisplayName, item.ProductName);
            Assert.Equal([quiet.DisplayName], item.Names.Select(n => n.Name));
            Assert.Equal(["short", "long"], item.Stores.Select(s => s.Class));
            Assert.Equal((1, 1, 1), (catalog.TotalCount, catalog.Page, catalog.TotalPages));
        }

        [Fact]
        public async Task AViewerWhoSeesNothing_GetsAnEmptyPage_WithTheGuide()
        {
            await InUseAsync("nobody");

            var catalog = Read();

            Assert.Empty(catalog.Items);
            Assert.Equal((0, 0, 1), (catalog.TotalCount, catalog.TotalPages, catalog.Page));
            Assert.Equal(LogCatalogGuide.Version, catalog.GuideVersion);
            Assert.Contains(catalog.Guide, g => g.Id == "each-store");
            Assert.Contains(catalog.Guide, g => g.Id == "untrusted");
            Assert.Equal("store", catalog.ReadPath);
            Assert.True(catalog.StoreConfigured);
        }

        [Fact]
        public async Task PagingIsClamped()
        {
            var products = new[] { await InUseAsync("p1"), await InUseAsync("p2"), await InUseAsync("p3") };
            See([.. products.Select(p => p.Id)]);

            var past = Read(page: 9, pageSize: 2);
            Assert.Equal((2, 2, 2, 3), (past.Page, past.PageSize, past.TotalPages, past.TotalCount));
            Assert.Single(past.Items);

            var zero = Read(page: 0, pageSize: 0);
            Assert.Equal((1, ApiPagination.DefaultPageSize), (zero.Page, zero.PageSize));
            Assert.Equal(3, zero.Items.Count);

            Assert.Equal(ApiPagination.MaxPageSize, Read(pageSize: 100_000).PageSize);
        }

        [Fact]
        public async Task TheObservedLogs_ComeFromTheInventory()
        {
            var product = await InUseAsync("observed");
            See(product.Id);

            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.GetStreamsAsync(It.IsAny<LogStoreTarget>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(LogStoreResult<LogStoreStreams>.Ok(new LogStoreStreams(
                [
                    new LogStoreStream(new Dictionary<string, string>
                    {
                        ["product"] = product.DisplayName, ["host"] = "h1", ["application"] = "gateway", ["log"] = "main",
                    }, 17),
                ], false)));
            await _inventory.RefreshAsync(_store, client.Object, default);

            var catalog = Read(product.Id);

            Assert.NotNull(catalog.ObservedAt);
            Assert.Contains(catalog.Items[0].Logs, l => l.Application == "gateway" && l.Log == "main" && l.Observed && !l.Declared && l.Lines == 17);
            Assert.Contains(catalog.Items[0].Logs, l => l.Application == "gateway" && l.Log == "fix" && l.Declared);
        }

        [Fact]
        public async Task NoAnswer_HoldsAWriteAddressLoginSecretPathOrMask()
        {
            var product = await InUseAsync("secretive");
            See(product.Id);

            var answers = Json(Read()) + Json(Read(product.Id)) + Json(Tools().GetLogCatalog(limit: 200));

            foreach (var secret in new[] { LogCatalogBuilderTests.WriteHost, LogCatalogBuilderTests.WriteUser, LogCatalogBuilderTests.WriteSecret,
                                           LogCatalogBuilderTests.ReadUser, LogCatalogBuilderTests.ReadSecret, "vl-short.internal", "/srv/secretive", "*.secret" })
                Assert.DoesNotContain(secret, answers);
        }


        // === Saved queries (#2043) ===

        [Fact]
        public async Task TheSavedQueries_AreThoseOfTheProductsType_AndAnUnreadableRowOfThemIsNamed()
        {
            var product = await InUseAsync("queried");
            See(product.Id);
            var type = $"type-{Guid.NewGuid():N}"[..20];
            var setup = InitiatorInfo.AsUser("setup");

            Assert.True(_model.CreateType(type, null, setup).Success);
            Assert.True(_model.SetProductType(product.Id, type, setup).Success);
            Assert.Empty(Read(product.Id).Items[0].SavedQueries);

            Assert.True(_model.SetTypeQueries(type, [new LogSavedQuery { Name = "Errors", Description = "any log", Query = "level:error" }], null, setup).Success);

            var item = Assert.Single(Read(product.Id).Items);
            var query = Assert.Single(item.SavedQueries);
            Assert.Equal(("Errors", "any log", "logsql", "level:error"), (query.Name, query.Description, query.Language, query.Query));
            Assert.Equal(item.Stores.Select(s => s.Class), query.Links.Select(l => l.Class));
            Assert.Empty(item.UnreadableRows);

            // A row of them that cannot be read: the rest of the catalog, and the row's key.
            var key = ProductLogsService.TypeQueriesRowKey(type);
            var database = new Infrastructure.FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false);
            database.UnreadableProductLogsKeys.Add(key);
            using var model = new ProductLogsService(database, _valuesCache, new Mock<IJournalService>().Object,
                new ConfiguredLogStore(_store, new Mock<ILogStoreClient>().Object));

            var partial = Assert.Single(Assert.IsType<LogCatalogDto>(BodyOf(
                new LogCatalogApiController(new LogCatalogReadService(_valuesCache, _authorization, model, _store, new StoreQueryAddresses(_store), _inventory))
                {
                    ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _caller } },
                }.GetLogCatalog(product.Id, 1, 50))).Items);

            Assert.Equal([key], partial.UnreadableRows);
            Assert.Empty(partial.SavedQueries);
            Assert.Equal(item.Stores.Count, partial.Stores.Count);
        }


        // === The MCP tool ===

        [Fact]
        public async Task TheMcpTool_RendersTheSameEngine_WithItsPagingEcho()
        {
            var product = await InUseAsync("mcp");
            See(product.Id);

            var result = Tools().GetLogCatalog(limit: 1_000, page: 0);

            Assert.Equal([product.Id], result.Products.Select(p => p.ProductId));
            Assert.Equal((1, HsmMcp.MaxLimit, 1, 1), (result.TotalFound, result.Limit, result.Page, result.TotalPages));
            Assert.Equal(LogCatalogGuide.Version, result.GuideVersion);
            Assert.Equal(Read().Guide.Select(g => g.Id), result.Guide.Select(g => g.Id));

            Assert.Equal([product.Id], Tools().GetLogCatalog(product.Id).Products.Select(p => p.ProductId));
            Assert.Throws<McpException>(() => Tools().GetLogCatalog(Guid.NewGuid()));
        }


        // === The world ===

        private async Task<ProductModel> InUseAsync(string name)
        {
            var product = await AddProductAsync(name);

            var set = _model.SetProductSources(product.Id,
            [
                new LogSource
                {
                    Id = "srv",
                    Kind = LogSourceKind.Folder,
                    Application = "gateway",
                    Log = "fix",
                    Path = $"/srv/{name}/logs",
                    Include = ["*.secret"],
                },
            ], [], InitiatorInfo.AsUser("setup"));

            Assert.True(set.Success, string.Join("; ", set.Errors?.SelectMany(e => e.Value) ?? []));

            return product;
        }

        private Task<ProductModel> AddProductAsync(string name) => _valuesCache.AddProductAsync($"{name}_{Guid.NewGuid():N}"[..20], Guid.Empty);

        private void See(params Guid[] products)
        {
            foreach (var product in products)
                _owner.ProductsRoles.Add((product, ProductRoleEnum.ProductViewer));
        }

        private LogCatalogReadService Service() =>
            new(_valuesCache, _authorization, _model, _store, new StoreQueryAddresses(_store), _inventory);

        private LogCatalogApiController Controller() =>
            new(Service()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _caller } } };

        private LogCatalogMcpTools Tools() =>
            new(Service(), new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = _caller } });

        private LogCatalogDto Read(Guid? productId = null, int page = 1, int pageSize = ApiPagination.DefaultPageSize)
        {
            var result = Controller().GetLogCatalog(productId, page, pageSize);

            Assert.Equal(200, StatusOf(result));
            return Assert.IsType<LogCatalogDto>(BodyOf(result));
        }

        private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        private static int StatusOf(IActionResult result) =>
            result switch
            {
                ObjectResult objectResult => objectResult.StatusCode ?? 200,
                StatusCodeResult codeResult => codeResult.StatusCode,
                _ => throw new InvalidOperationException($"unexpected result type {result.GetType().Name}"),
            };

        private static object BodyOf(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).Value;
    }
}
