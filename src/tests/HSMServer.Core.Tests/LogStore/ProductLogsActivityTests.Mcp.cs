using HSMServer.Authentication;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Mcp;
using HSMServer.Model.ManagementApi.ProductLogs;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using Moq;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The page's work through MCP (#2034, owner 2026-12-29): an agent writes a script and sees what came of it.
    public sealed partial class ProductLogsActivityTests
    {
        private static readonly string _unique = Guid.NewGuid().ToString("N")[..8];


        [Fact]
        public async Task AnAgent_MakesATemplate_WritesAScript_AndGivesItToAProduct()
        {
            var tools = Tools();
            var product = await _valuesCache.AddProductAsync($"mcp_{Guid.NewGuid():N}"[..20], Guid.Empty);
            var name = $"Mcp {_unique} template";

            Assert.True(tools.GetLogsOverview().Products.Single(p => p.ProductId == product.Id).TemplateNotMade);
            Assert.Empty(tools.CreateLogTemplate(name).Modules);

            tools.SaveLogTemplateModule(name, Docker("api", ".level = \"info\""));
            var two = tools.SaveLogTemplateModule(name, new LogTemplateModuleDto
            {
                Name = "worker", Place = "logs",
                Sources = [new LogTemplateSourceDto { Name = "app", Mask = "app*.log", Vrl = ".a = 1" }, new LogTemplateSourceDto { Name = "http", Mask = "http*.log" }],
            });
            Assert.Equal(["api", "worker"], two.Modules.Select(m => m.Name));

            // The same name again replaces the module, without anybody saying it was there; the other one stays.
            var changed = tools.SaveLogTemplateModule(name, Docker("api", ".level = \"error\""), expectedRevision: two.Revision);
            Assert.Equal([".level = \"error\"", ".a = 1", null], changed.Modules.SelectMany(m => m.Sources).Select(s => s.Vrl));

            // Empty strings are what agents send for "none".
            changed = tools.SaveLogTemplateModule(name, Docker("api", ".level = \"error\""), oldName: "");
            Assert.Equal(["api", "worker"], changed.Modules.Select(m => m.Name));

            // A copy of a template nobody has is no empty template.
            Assert.Throws<McpException>(() => tools.CreateLogTemplate($"Copy {_unique} template", copyOf: "Mispelled template"));
            Assert.Throws<McpException>(() => tools.GetLogTemplate($"Copy {_unique} template"));

            // Over an older revision: refused, nothing changes.
            Assert.Throws<McpException>(() => tools.SaveLogTemplateModule(name, Docker("api", ".b = 2"), expectedRevision: two.Revision));
            Assert.Equal(changed.Revision, tools.GetLogTemplate(name).Revision);

            Assert.Equal(["core", "worker"], tools.SaveLogTemplateModule(name, Docker("core", null), oldName: "api").Modules.Select(m => m.Name));

            var given = tools.SetProductLogTemplate(product.Id, name);
            Assert.Equal((name, false), (given.Template, given.TemplateNotMade));
            Assert.Equal(["core", "worker"], given.Modules.Select(m => m.Module));
            Assert.Throws<McpException>(() => tools.DeleteLogTemplate(name));

            Assert.Equal(["worker"], tools.RemoveLogTemplateModule(name, "core").Modules.Select(m => m.Name));
            Assert.True(tools.SetProductLogTemplate(product.Id).TemplateNotMade);
            Assert.Equal(name, tools.DeleteLogTemplate(name).Name);
            Assert.Throws<McpException>(() => tools.GetLogTemplate(name));
        }

        [Fact]
        public async Task AnAgent_SeesTheStateTheErrorsAndTheLines()
        {
            var (product, _) = await WithLogsAsync("api");
            var tools = Tools();
            _store.Answer = (target, query) => target.ClassName != "short" ? Rows()
                : query.Contains("stats by") ? Rows(Row(("module", "api"), ("errors", "5"), ("last", "2026-12-27T16:40:57Z")))
                : Rows(
                    Row(("_time", "2026-12-27T16:40:56Z"), ("_msg", "older"), ("_stream", "{}"), ("_stream_id", "1"), ("product", "shop"), ("module", "api")),
                    Row(("_time", "2026-12-27T16:40:57Z"), ("_msg", new string('x', 5000)), ("module", "api"), ("level", "error"), ("shop.user_id", "7")));

            var status = await tools.GetProductLogStatus(product.Id);
            Assert.Equal("api", Assert.Single(status.Product.Modules).Module);
            Assert.Equal(5, Assert.Single(status.Activity.Modules).Errors);

            _store.Queries.Clear();
            var lines = await tools.ReadProductLogLines(product.Id, module: "a\"pi", host: "web-1", text: "no \"stock\"", errorsOnly: true, hours: 2, limit: 7);

            Assert.True(lines.Available);
            Assert.Equal(new DateTime(2026, 12, 27, 16, 40, 57, DateTimeKind.Utc), lines.Lines[0].Time);
            Assert.Equal(["level", "module", "shop.user_id"], lines.Lines[0].Fields.Keys.Order());
            Assert.EndsWith("... (5000 characters)", lines.Lines[0].Message);
            Assert.Equal(["module"], lines.Lines[1].Fields.Keys);
            Assert.All(_store.Queries, q => Assert.Equal(
                "_time:2h module:=\"a\\\"pi\" host:=\"web-1\" level:~\"(?i)^(error|critical|fatal)$\" \"no \\\"stock\\\"\" | sort by (_time desc) limit 7", q));
            Assert.Equal(7, _store.MaxRows);
        }

        [Fact]
        public async Task Lines_AreBounded_AndAStoreThatDoesNotAnswerSaysSo()
        {
            var (product, _) = await WithLogsAsync("api");
            var tools = Tools();

            await Assert.ThrowsAsync<McpException>(() => tools.ReadProductLogLines(product.Id, limit: 101));
            await Assert.ThrowsAsync<McpException>(() => tools.ReadProductLogLines(product.Id, hours: 0));
            await Assert.ThrowsAsync<McpException>(() => tools.ReadProductLogLines(Guid.NewGuid()));
            Assert.Empty(_store.Queries);

            _store.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.Unreachable, "http://internal-address is away");
            var away = await tools.ReadProductLogLines(product.Id);
            Assert.False(away.Available);
            Assert.Equal("The log store did not answer (Unreachable).", away.Problem);

            _store.Answer = (_, _) => LogStoreResult<LogStoreRows>.Fail(LogStoreCallStatus.InvalidResponse, "too large");
            Assert.Contains("ask for fewer lines", (await tools.ReadProductLogLines(product.Id)).Problem);
        }

        [Fact]
        public async Task ANonAdministrator_GetsNothing_AndAReaderWritesNothing()
        {
            var (product, _) = await WithLogsAsync("api");
            var template = _model.GetProduct(product.Id).Value.Model.ProductType;

            var nobody = Tools(read: false, write: false);
            Assert.Throws<McpException>(() => nobody.GetLogsOverview());
            Assert.Throws<McpException>(() => nobody.GetLogTemplate(template));
            await Assert.ThrowsAsync<McpException>(() => nobody.GetProductLogStatus(product.Id));
            Assert.Contains("administrators only", (await Assert.ThrowsAsync<McpException>(() => nobody.ReadProductLogLines(product.Id))).Message);
            Assert.Empty(_store.Queries);

            var reader = Tools(write: false);
            Assert.NotNull(reader.GetLogTemplate(template));
            Assert.Throws<McpException>(() => reader.CreateLogTemplate($"Reader {_unique} template"));
            Assert.Throws<McpException>(() => reader.SaveLogTemplateModule(template, Docker("api", ".a = 1")));
            Assert.Throws<McpException>(() => reader.RemoveLogTemplateModule(template, "api"));
            Assert.Throws<McpException>(() => reader.SetProductLogTemplate(product.Id));
            Assert.Throws<McpException>(() => reader.DeleteLogTemplate(template));
            Assert.Equal(template, _model.GetProduct(product.Id).Value.Model.ProductType);
        }


        private static LogTemplateModuleDto Docker(string name, string vrl) =>
            new() { Name = name, Docker = true, Place = $"mcp-{_unique}-{name}", Sources = [new LogTemplateSourceDto { Name = "app", Vrl = vrl }] };

        private LogTemplatesMcpTools Tools(bool read = true, bool write = true)
        {
            var authorization = new Mock<IApiTokenAuthorizationService>();
            authorization.Setup(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>())).Returns(read ? ApiTokenAuthorization.Allowed : ApiTokenAuthorization.Forbidden);
            authorization.Setup(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>())).Returns(write ? ApiTokenAuthorization.Allowed : ApiTokenAuthorization.Forbidden);

            var users = new Mock<IUserManager>().Object;
            var store = new UnconfiguredLogStore();
            var administration = new ProductLogsAdministrationService(_model, new ProductLogsStoreNames(), store, store, null, authorization.Object, users);
            var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("test")) } };

            return new LogTemplatesMcpTools(Page(), administration, authorization.Object, users, http);
        }
    }
}
