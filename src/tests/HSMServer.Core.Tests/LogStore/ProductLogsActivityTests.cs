using HSMServer.Core.LogStore;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.DatabaseTests;
using HSMServer.Core.Tests.DatabaseTests.Fixture;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.LogStore;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.ProductLogs;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    public sealed class ProductLogsActivityFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(ProductLogsActivityTests);
    }


    /// <summary>The errors of the last 24 hours and the last lines the product logs page shows (#2034, owner 2026-12-27).</summary>
    public sealed partial class ProductLogsActivityTests : MonitoringCoreTestsBase<ProductLogsActivityFixture>, IDisposable
    {
        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");
        private static readonly IProductLogsAccess Reader = Mock.Of<IProductLogsAccess>(a => a.CanRead == true);

        private readonly ProductLogsService _model;
        private readonly FakeStore _store = new();


        public ProductLogsActivityTests(ProductLogsActivityFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _model = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, new Mock<IJournalService>().Object, new UnconfiguredLogStore());
        }

        public void Dispose() => _model.Dispose();


        [Fact]
        public async Task TheGrid_CountsTheErrorsOfEveryProduct_OverItsNamesAndClasses_AndLinksToThem()
        {
            var (product, legacy) = await WithLogsAsync("api");
            var (calm, _) = await WithLogsAsync("api");
            var unused = await _valuesCache.AddProductAsync($"unused_{Guid.NewGuid():N}", Guid.Empty);
            _store.Answer = (target, _) => target.ClassName == "short"
                ? Rows(Row(("product", product.DisplayName), ("errors", "3")), Row(("product", legacy), ("errors", "4")), Row(("product", "somebody else"), ("errors", "9")))
                : Rows(Row(("product", product.DisplayName), ("errors", "2")));

            var answer = (await Page().GetActivityAsync(null, Reader, default)).Value;

            Assert.True(answer.Available);
            Assert.Empty(answer.Modules);

            var errors = answer.Products.Single(p => p.ProductId == product.Id);
            Assert.Equal(9, errors.Errors);
            Assert.StartsWith("/logs/short/select/vmui/#/?query=", errors.ErrorsUrl);
            Assert.Contains(Uri.EscapeDataString("} level:~\"(?i)^(error|critical|fatal)$\"") + "&g0.range_input=24h&g0.relative_time=last_24_hours", errors.ErrorsUrl);

            Assert.Equal((0L, (string)null), answer.Products.Where(p => p.ProductId == calm.Id).Select(p => (p.Errors, p.ErrorsUrl)).Single());
            Assert.DoesNotContain(answer.Products, p => p.ProductId == unused.Id);
        }

        [Fact]
        public async Task Details_GiveEachModulesErrorsAndLastLine_AndAskTheWholeStoreForSilentModulesOnly()
        {
            var (product, _) = await WithLogsAsync("api", "worker", "never");
            _store.Answer = (target, query) => target.ClassName != "short" ? Rows()
                : query.StartsWith("_time:24h") ? Rows(Row(("module", "api"), ("errors", "5"), ("last", "2026-12-27T16:40:57.560643739Z")), Row(("module", "removed"), ("errors", "1"), ("last", "2026-12-27T10:00:00Z")))
                : Rows(Row(("module", "worker"), ("last", "2026-12-01T02:03:04Z")));

            var answer = (await Page().GetActivityAsync(product.Id, Reader, default)).Value;

            // The product's number is what its link opens: the lines of a module no longer in the template count too.
            Assert.Equal(6, Assert.Single(answer.Products).Errors);
            Assert.Equal(["api", "worker", "never", "removed"], answer.Modules.Select(m => m.Module));

            var api = answer.Modules[0];
            Assert.Equal(5, api.Errors);
            Assert.Equal(new DateTime(2026, 12, 27, 16, 40, 57, DateTimeKind.Utc), api.LastLine.Value, TimeSpan.FromSeconds(1));
            Assert.Equal(DateTimeKind.Utc, api.LastLine.Value.Kind);
            Assert.Contains(Uri.EscapeDataString(" module:=\"api\" level:~"), api.ErrorsUrl);

            Assert.Equal((0L, (string)null, new DateTime(2026, 12, 1, 2, 3, 4, DateTimeKind.Utc)), (answer.Modules[1].Errors, answer.Modules[1].ErrorsUrl, answer.Modules[1].LastLine));
            Assert.Null(answer.Modules[2].LastLine);

            var anyTime = _store.Queries.Where(q => !q.Contains("_time:24h")).ToList();
            Assert.NotEmpty(anyTime);
            Assert.All(anyTime, q => Assert.StartsWith("{module in (\"never\",\"worker\")}", q));
        }

        // Details lists a module only this product has, so its last line is asked for as well.
        [Fact]
        public async Task ASilentModuleOnlyTheProductReports_IsAskedForAtAnyTime()
        {
            var (product, _) = await WithLogsAsync("api");
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "importer", "/srv/shop/importer", InitiatorInfo.AsUser("agent")));
            _store.Answer = (target, query) => target.ClassName == "short" && !query.StartsWith("_time:24h")
                ? Rows(Row(("module", "importer"), ("last", "2026-12-25T02:03:04Z"))) : Rows();

            var answer = (await Page().GetActivityAsync(product.Id, Reader, default)).Value;

            Assert.Equal(new DateTime(2026, 12, 25, 2, 3, 4, DateTimeKind.Utc), answer.Modules.Single(m => m.Module == "importer").LastLine);
        }

        // Zero is said only when the store said it.
        [Fact]
        public async Task AStoreThatDoesNotAnswer_OrAnswersInPart_IsNotZero()
        {
            var (product, _) = await WithLogsAsync("api");

            foreach (var id in new Guid?[] { null, product.Id })
            {
                _store.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "away");
                Assert.False((await Page().GetActivityAsync(id, Reader, default)).Value.Available);

                _store.Answer = (_, _) => LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], true));
                Assert.False((await Page().GetActivityAsync(id, Reader, default)).Value.Available);
            }

            Assert.False((await new ProductLogsTemplatesService(_model, null, null).GetActivityAsync(null, Reader, default)).Value.Available);
        }

        // The errors are counted before the silent modules are asked for: a store that fails there keeps them.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task TheErrorsStay_WhenTheLastLinesOfSilentModulesAreNotAnswered(bool tooSlow)
        {
            var (product, _) = await WithLogsAsync("api", "worker");
            _store.Answer = (target, query) => query.StartsWith("_time:24h")
                ? target.ClassName == "short" ? Rows(Row(("module", "api"), ("errors", "5"), ("last", "2026-12-27T16:40:57Z"))) : Rows()
                : target.ClassName == "short" ? Rows(Row(("module", "worker"), ("last", "2026-12-01T02:03:04Z"))) // one class of two
                : tooSlow ? throw new OperationCanceledException() : LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "away");

            var answer = (await Page().GetActivityAsync(product.Id, Reader, default)).Value;

            Assert.True(answer.Available);
            Assert.Equal(5, Assert.Single(answer.Products).Errors);
            Assert.Equal([("api", 5L, true), ("worker", 0L, false)], answer.Modules.Select(m => (m.Module, m.Errors, m.LastLineKnown)));
            Assert.Null(answer.Modules[1].LastLine);
        }

        [Fact]
        public async Task OnlyAReaderOfThePage_AndAnExistingProduct_IsAnswered()
        {
            Assert.Equal(ManagementReadOutcome.Forbidden, (await Page().GetActivityAsync(null, Mock.Of<IProductLogsAccess>(), default)).Failure?.Outcome);
            Assert.Equal(ManagementReadOutcome.NotFound, (await Page().GetActivityAsync(Guid.NewGuid(), Reader, default)).Failure?.Outcome);
            Assert.Empty(_store.Queries);
        }


        private ProductLogsTemplatesService Page()
        {
            var options = LogReadGateTests.Bundled();

            return new ProductLogsTemplatesService(_model, null, new LogsUiLinks(options, _model), options, _store);
        }

        private async Task<(ProductModel Product, string Legacy)> WithLogsAsync(params string[] modules)
        {
            var product = await _valuesCache.AddProductAsync($"shop_{Guid.NewGuid():N}"[..20], Guid.Empty);
            var legacy = $"legacy_{Guid.NewGuid():N}";
            Assert.True(_model.AddLogName(product.Id, legacy, null, Admin).Success);

            foreach (var module in modules)
            {
                var result = _model.GetProduct(product.Id).Value.Model.ProductType is { } type
                    ? _model.SaveTemplateModule(type, null, Module(module), null, Admin)
                    : _model.SaveOwnTemplateModule(product.Id, Module(module), Admin);
                Assert.True(result.Success, result.Message);
            }

            return (product, legacy);

            static LogTemplateModule Module(string name) => new(name, true, $"{name}-1", [new LogTemplateSource(null, null, null, null, null)]);
        }

        private static LogStoreResult<LogStoreRows> Rows(params IReadOnlyDictionary<string, string>[] rows) =>
            LogStoreResult<LogStoreRows>.Ok(new LogStoreRows(rows, false));

        private static IReadOnlyDictionary<string, string> Row(params (string Name, string Value)[] fields) => fields.ToDictionary(f => f.Name, f => f.Value);


        private sealed class FakeStore : ILogStoreClient
        {
            public List<string> Queries { get; } = [];

            public int MaxRows { get; private set; }

            public Func<LogStoreTarget, string, LogStoreResult<LogStoreRows>> Answer { get; set; } = (_, _) => Rows();

            public Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                Queries.Add(query);
                MaxRows = maxRows;
                Assert.False(string.IsNullOrEmpty(scope.ExtraStreamFilters ?? scope.ExtraFilters)); // never another product's lines

                return Task.FromResult(Answer(target, query));
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();
        }
    }
}
