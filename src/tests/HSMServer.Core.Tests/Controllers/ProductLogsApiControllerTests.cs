using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Journal;
using HSMServer.Core.Model;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.Tests.ProductLogs;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Folders;
using HSMServer.Mcp;
using HSMServer.Model.Authentication;
using HSMServer.Model.Folders;
using HSMServer.Model.ManagementApi;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ProductLogs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using HSMServer.ServiceExtensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    public sealed class ProductLogsApiFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(ProductLogsApiControllerTests);
    }


    /// <summary>
    /// The management surface of product logs (#2037) over the real log model, cache and configuration database: who may
    /// call it (administrators only, reads included; a read-only token reads), the wire shapes (string kinds, item-indexed
    /// errors, tenants), the status codes of each outcome, the MCP rendering and the hourly listing of the store's names.
    /// </summary>
    public sealed partial class ProductLogsApiControllerTests : MonitoringCoreTestsBase<ProductLogsApiFixture>, IDisposable
    {
        private static readonly Guid OwnerId = Guid.NewGuid();

        private readonly Guid _folderId = Guid.NewGuid();
        private readonly Mock<IJournalService> _journal = new();
        private readonly ConcurrentQueue<JournalRecordModel> _records = new();
        private readonly Mock<IApiTokenAuthorizationService> _authorization = new();
        private readonly Mock<IUserManager> _users = new();
        private readonly Mock<IFolderManager> _folders = new();
        private readonly ProductLogsStoreNames _storeNames = new();
        private readonly ProductLogsService _model;
        private readonly HostLogConfigurationService _hosts;
        private readonly ClaimsPrincipal _caller;


        public ProductLogsApiControllerTests(ProductLogsApiFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(_records.Enqueue);
            _model = new ProductLogsService(_databaseCoreManager.DatabaseCore, _valuesCache, _journal.Object, new UnconfiguredLogStore());
            _hosts = new HostLogConfigurationService(_model, _valuesCache, LogStoreOptions.Off, new MemorySecrets());

            _users.Setup(u => u[OwnerId]).Returns(new User("admin") { Id = OwnerId, IsAdmin = true });

            FolderModel folder = null;
            _folders.Setup(f => f.TryGetValue(_folderId, out folder)).Returns(true);

            _caller = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(HsmApiTokenClaims.OwnerUserId, OwnerId.ToString())], HsmApiTokenDefaults.AuthenticationScheme));

            Admit(read: true, write: true);
        }

        public void Dispose()
        {
            _hosts.Dispose();
            _model.Dispose();
        }


        // === Who may call it ===

        [Fact]
        public void Controller_ClassCarriesManagementAreaMetadata()
        {
            var type = typeof(ProductLogsApiController);

            Assert.NotNull(type.GetCustomAttribute<ManagementApiAttribute>());
            Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Equal(HsmApiTokenDefaults.ManagementPolicy, type.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            Assert.Equal("api/v1", type.GetCustomAttribute<RouteAttribute>()?.Template);
        }

        [Fact]
        public async Task EveryActionOfTheController_IsInTheAuthorizationTable()
        {
            var (product, type) = await WorldAsync();

            var actions = typeof(ProductLogsApiController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => m.Name)
                .OrderBy(n => n, StringComparer.Ordinal);

            Assert.Equal(actions, Operations(product.Id, type).Select(o => o.Action).OrderBy(n => n, StringComparer.Ordinal));
        }

        [Fact]
        public async Task ACallerWhoIsNotAnAdministrator_IsRefusedEveryAction_AndNothingChanges()
        {
            var (product, type) = await WorldAsync();
            var before = Snapshot(product.Id, type);
            Admit(read: false, write: false);

            foreach (var operation in Operations(product.Id, type))
            {
                var result = operation.Call(Controller());

                Assert.True(StatusOf(result) == 403, $"{operation.Action}: {StatusOf(result)}");
                Assert.Equal(ManagementApiErrors.ForbiddenCode, ErrorOf(result).Error);
            }

            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));
        }

        [Fact]
        public async Task AReadOnlyAdministratorToken_ReadsEverything_AndIsRefusedEveryWrite()
        {
            var (product, type) = await WorldAsync();
            var before = Snapshot(product.Id, type);
            Admit(read: true, write: false);

            foreach (var operation in Operations(product.Id, type))
            {
                var result = operation.Call(Controller());

                if (operation.IsWrite)
                {
                    Assert.True(StatusOf(result) == 403, $"{operation.Action}: {StatusOf(result)}");
                    Assert.Equal(PolicyWriteResult.WriteDeniedMessage, ErrorOf(result).Message);
                }
                else
                    Assert.True(StatusOf(result) == 200, $"{operation.Action}: {StatusOf(result)}");
            }

            // A read journals nothing but the rules preview, which journals itself as a read (#2043).
            Assert.Empty(_records.Where(r => r.PropertyName != ProductLogsService.RulesPreviewJournalProperty));
            Assert.Equal(before, Snapshot(product.Id, type));
        }

        [Fact]
        public async Task AWriteOfACallerWhoIsNotAnAdministrator_IsRefusedBeforeItsBodyIsLookedAt()
        {
            var (product, type) = await WorldAsync();
            Admit(read: false, write: false);

            Assert.Equal(403, StatusOf(Controller().SetLogProductTypeRules(type, new SetLogProductTypeRulesRequestDto
            {
                MaskingRules = [new LogMaskingRuleDto { Kind = "no-such-kind" }],
            })));
            Assert.Equal(403, StatusOf(Controller().AddLogName(product.Id, new AddLogNameRequestDto { Name = "x", Tenant = "not a tenant" })));
        }


        // === The cookie seam of the admin page (#2043) ===

        [Fact]
        public void EveryPublicMethodOfTheService_TakesTheAccessSeam()
        {
            var methods = typeof(ProductLogsAdministrationService).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            Assert.NotEmpty(methods);
            Assert.All(methods, m => Assert.Contains(m.GetParameters(), p => p.ParameterType == typeof(IProductLogsAccess) && p.HasDefaultValue));
            Assert.Equal(methods.Select(m => m.Name).Order(StringComparer.Ordinal),
                ServiceOperations(Guid.Empty, "t", null).Select(o => o.Action).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task ACookieAdministrator_ReadsAndWritesEverything_WithoutTheTokenEvaluator_AndTheJournalNamesThem()
        {
            var (product, type) = await WorldAsync();
            Admit(read: false, write: false);
            var user = new User("cookie-admin") { Id = Guid.NewGuid(), IsAdmin = true };

            foreach (var operation in ServiceOperations(product.Id, type, new CookieAdminAccess(user), user))
            {
                var status = StatusOf(operation.Call());

                Assert.True(status != 403, $"{operation.Action}: {status}");
            }

            _authorization.Verify(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>()), Times.Never);
            _authorization.Verify(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>()), Times.Never);

            Assert.NotEmpty(_records);
            Assert.All(_records, r => Assert.Equal(InitiatorInfo.AsUser("cookie-admin").ToString(), r.Initiator));
        }

        [Fact]
        public async Task ACookieUserWhoIsNotAnAdministrator_IsRefusedEverything_AndNothingChanges()
        {
            var (product, type) = await WorldAsync();
            var before = Snapshot(product.Id, type);
            var user = new User("cookie-viewer") { Id = Guid.NewGuid(), IsAdmin = false };

            foreach (var operation in ServiceOperations(product.Id, type, new CookieAdminAccess(user), user))
            {
                var result = operation.Call();

                Assert.True(StatusOf(result) == 403, $"{operation.Action}: {StatusOf(result)}");
                Assert.Equal(ManagementApiErrors.ForbiddenCode, ErrorOf(result).Error);
            }

            Assert.Empty(_records);
            Assert.Equal(before, Snapshot(product.Id, type));
        }

        [Fact]
        public async Task TheCookieSeam_ReadsTheUsersRoleWhenAsked_NotWhenBuilt()
        {
            var (product, _) = await WorldAsync();
            var user = new User("cookie-admin") { Id = Guid.NewGuid(), IsAdmin = true };
            var access = new CookieAdminAccess(user);

            Assert.Equal(200, StatusOf(Service().GetProduct(product.Id, user, access).ToActionResult()));

            user.IsAdmin = false;

            Assert.Equal(403, StatusOf(Service().GetProduct(product.Id, user, access).ToActionResult()));
            Assert.Equal(403, StatusOf(Service().SetProductSources(product.Id, new SetProductLogSourcesRequestDto(), user, access).ToActionResult()));
        }

        [Fact]
        public async Task WithoutTheSeam_ACookieAdministrator_IsRefused_AsTheBearerOnlyRoutesRefuseHim()
        {
            var (product, _) = await WorldAsync();
            Admit(read: false, write: false);
            var user = new User("cookie-admin") { Id = Guid.NewGuid(), IsAdmin = true };

            Assert.Equal(403, StatusOf(Service().GetProduct(product.Id, user).ToActionResult()));
            Assert.Equal(403, StatusOf(Service().SetProductSources(product.Id, new SetProductLogSourcesRequestDto(), user).ToActionResult()));
            _authorization.Verify(a => a.AuthorizeServerSettingsRead(user), Times.Once);
            _authorization.Verify(a => a.AuthorizeServerSettingsWrite(user), Times.Once);
        }


        // === The wire ===

        [Fact]
        public async Task ATypeWithRules_IsCreatedSetAndGiven_AndItsHostRulesCarryTheMaskingFirst()
        {
            var product = await AddProductAsync();
            var name = UniqueType();

            var created = Controller().CreateLogProductType(new CreateLogProductTypeRequestDto { Name = name, Description = "a gateway" });
            Assert.Equal(201, StatusOf(created));
            Assert.Equal(name, Assert.IsType<LogProductTypeDto>(BodyOf(created)).Name);

            var set = Controller().SetLogProductTypeRules(name, new SetLogProductTypeRulesRequestDto
            {
                MaskingRules = [new LogMaskingRuleDto { Kind = "jsonKeys", Keys = ["password"] }],
                ParsingRules =
                [
                    new LogParsingRuleDto
                    {
                        Module = "gateway*",
                        Steps =
                        [
                            new LogRuleStepDto { Kind = "parse", Parser = "json" },
                            new LogRuleStepDto { Kind = "convert", Field = "level", To = "lower" },
                        ],
                    },
                ],
                ClassRoutes = [new LogClassRouteDto { Module = "gateway*", Kind = "audit", Class = "long" }],
                DefaultClass = "standard",
            });

            Assert.Equal(200, StatusOf(set));
            var type = Assert.IsType<LogProductTypeDto>(BodyOf(set));
            Assert.Equal("jsonKeys", Assert.Single(type.MaskingRules).Kind);
            Assert.Equal(["parse", "convert"], Assert.Single(type.ParsingRules).Steps.Select(s => s.Kind));
            Assert.Equal("json", type.ParsingRules[0].Steps[0].Parser);
            Assert.Equal("*", type.ParsingRules[0].Kind);
            Assert.Equal("long", Assert.Single(type.ClassRoutes).Class);

            var typed = Controller().SetProductLogType(product.Id, new SetProductLogTypeRequestDto { ProductType = name });
            Assert.Equal(200, StatusOf(typed));
            Assert.Equal(name, Assert.IsType<ProductLogsDto>(BodyOf(typed)).ProductType);
            Assert.Equal([product.Id], Assert.IsType<LogProductTypeDto>(BodyOf(Controller().GetLogProductType(name))).ProductIds);

            var rules = Assert.IsType<ProductLogHostRulesDto>(BodyOf(Controller().GetProductLogHostRules(product.Id)));
            Assert.False(string.IsNullOrEmpty(rules.Revision));
            Assert.Equal("hsm_logs_mask", rules.Transforms.First().Key);
            Assert.Contains("hsm_logs_mask_failed", rules.Transforms.Select(t => t.Key));
            Assert.Contains("hsm_logs_parse", rules.Transforms.Select(t => t.Key));
            Assert.Contains("password", rules.Transforms["hsm_logs_mask"].ToJsonString());

            Assert.NotEmpty(_records);
            Assert.All(_records, r => Assert.Equal(InitiatorInfo.AsUser("admin").ToString(), r.Initiator));
        }

        [Fact]
        public async Task TheHostConfiguration_IsShownPerPlatform_WithItsFilesAndSources_AndWithoutTheWriteLogins()
        {
            var product = await AddProductAsync();
            Assert.Equal(200, StatusOf(Controller().AddLogName(product.Id, new AddLogNameRequestDto { Name = $"legacy-{Guid.NewGuid():N}"[..20] })));

            var secrets = HostConfigurationComposerTests.Secrets();
            using var hosts = new HostLogConfigurationService(_model, _valuesCache, HostConfigurationComposerTests.Store(), secrets);

            var result = Controller(hosts: hosts).GetProductLogHosts(product.Id);

            Assert.Equal(200, StatusOf(result));
            var dto = Assert.IsType<ProductLogHostsDto>(BodyOf(result));
            Assert.Equal(["linux", "windows"], dto.Platforms.Select(p => p.Platform));

            foreach (var (platform, shown) in new[] { HostPlatform.Linux, HostPlatform.Windows }.Zip(dto.Platforms))
            {
                Assert.True(shown.State == "composed", shown.Reason);
                Assert.Equal(hosts.Get(product.Id, platform).Version, shown.Version);
                Assert.Contains(shown.Files, f => f.Name == "pipeline.json");
                Assert.Contains(shown.Sources, s => s.SourceId == LogSource.ConventionRootId && s.Kind == "folder" && s.File == "source-root.json");
            }

            // Each platform has its own configuration: the containers convention is no Windows source.
            Assert.NotEqual(dto.Platforms[0].Version, dto.Platforms[1].Version);
            Assert.Empty(dto.Hosts);

            var json = System.Text.Json.JsonSerializer.Serialize(dto);
            Assert.All(secrets.Values.Values, password => Assert.DoesNotContain(password, json));

            Assert.Equal(404, StatusOf(Controller(hosts: hosts).GetProductLogHosts(Guid.NewGuid())));
            Assert.All(Assert.IsType<ProductLogHostsDto>(BodyOf(Controller().GetProductLogHosts(product.Id))).Platforms, p => Assert.Equal("storeOff", p.State));
        }

        [Fact]
        public async Task KindsTheModelDoesNotKnow_Are422_UnderTheKeyOfTheirItem_AndTheRulesStay()
        {
            var (_, type) = await WorldAsync();
            var revision = _model.GetProductType(type).Value.Revision;

            var result = Controller().SetLogProductTypeRules(type, new SetLogProductTypeRulesRequestDto
            {
                MaskingRules = [new LogMaskingRuleDto { Kind = "regex", Pattern = "x", Replacement = "y" }, new LogMaskingRuleDto { Kind = "hash" }],
                ParsingRules = [new LogParsingRuleDto { Steps = [new LogRuleStepDto { Kind = "parse", Parser = "xml" }, new LogRuleStepDto { Kind = "explode" }] }],
            });

            Assert.Equal(422, StatusOf(result));
            var error = ErrorOf(result);
            Assert.Equal(ManagementApiErrors.UnprocessableEntityCode, error.Error);
            Assert.Equal(
                ["maskingRules[1].kind", "parsingRules[0].steps[0].parser", "parsingRules[0].steps[1].kind"],
                error.Details.Keys.OrderBy(k => k, StringComparer.Ordinal));
            Assert.Equal(revision, _model.GetProductType(type).Value.Revision);
        }

        [Fact]
        public async Task ARuleWritingAFieldTheHostConfigurationSets_Is422()
        {
            var (_, type) = await WorldAsync();

            var result = Controller().SetLogProductTypeRules(type, new SetLogProductTypeRulesRequestDto
            {
                ParsingRules = [new LogParsingRuleDto { Steps = [new LogRuleStepDto { Kind = "set", Field = "product", Value = "other" }] }],
            });

            Assert.Equal(422, StatusOf(result));
        }

        [Fact]
        public async Task LogNames_AnswerTheirOutcomes()
        {
            var a = await AddProductAsync();
            var b = await AddProductAsync();

            Assert.Equal(422, StatusOf(Controller().AddLogName(a.Id, new AddLogNameRequestDto { Name = "legacy", Tenant = "zero:one" })));
            Assert.Equal(409, StatusOf(Controller().AddLogName(a.Id, new AddLogNameRequestDto { Name = b.DisplayName })));
            Assert.Equal(404, StatusOf(Controller().AddLogName(Guid.NewGuid(), new AddLogNameRequestDto { Name = "legacy" })));

            var legacy = $"legacy_{Guid.NewGuid():N}";
            var added = Controller().AddLogName(a.Id, new AddLogNameRequestDto { Name = legacy, Tenant = "3:7" });

            Assert.Equal(200, StatusOf(added));
            var names = Assert.IsType<ProductLogsDto>(BodyOf(added)).Names;
            Assert.Equal(new LogNameDto { Name = a.DisplayName, Origin = "ownName" }, names[0]);
            Assert.Equal(("3:7", "administrator"), (names[1].Tenant, names[1].Origin));

            var listed = Assert.IsAssignableFrom<IReadOnlyList<LogNameListItemDto>>(BodyOf(Controller().GetLogNames()));
            Assert.Contains(listed, n => n.Name == legacy && n.ProductId == a.Id && !n.Orphaned);

            Assert.Equal(422, StatusOf(Controller().RemoveLogName(a.Id, null)));
            Assert.Equal(200, StatusOf(Controller().RemoveLogName(a.Id, legacy)));
            Assert.DoesNotContain(_model.GetProduct(a.Id).Value.Model.Names, n => n.Name == legacy);
        }

        [Fact]
        public async Task SourcesOfAnUnknownKind_Are422_UnderTheKeyOfTheirItem()
        {
            var product = await AddProductAsync();

            var result = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [new LogSourceDto { Kind = "folder", Path = "C:/logs", Module = "app" }, new LogSourceDto { LogKind = "syslog" }],
            });

            Assert.Equal(422, StatusOf(result));
            Assert.Equal(["sources[1].kind"], ErrorOf(result).Details.Keys);
        }

        [Fact]
        public async Task AProductsSourcesListingTheConventionalSources_AreSaved_WithTheConventionOrigin()
        {
            // The wire's origin is answered, not read: an entry with a convention id is the convention's (#2043).
            var product = await AddProductAsync();

            var result = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources =
                [
                    new LogSourceDto { Id = LogSource.ConventionRootId, Kind = "folder", Enabled = false },
                    new LogSourceDto { Id = LogSource.ConventionContainersId, Kind = "containers", IncludeNames = ["gateway"] },
                    new LogSourceDto { Kind = "folder", Origin = "convention", Module = "app", LogKind = "main", Path = "/var/log/app", Include = ["*.log"] },
                ],
            });

            Assert.True(StatusOf(result) == 200, StatusOf(result) == 200 ? null : string.Join("; ", ErrorOf(result).Details?.Select(d => d.Key) ?? []));
            var dto = Assert.IsType<ProductLogsDto>(BodyOf(result));
            Assert.Equal(["convention", "convention", "administrator"], dto.Sources.Select(s => s.Origin));
            Assert.False(dto.Sources[0].Enabled);
            Assert.Contains(dto.EffectiveSources, e => e.Source.Id == LogSource.ConventionRootId && e.Source.Enabled == false && !e.Implicit);
            Assert.Contains(dto.EffectiveSources, e => e.Source.Id == LogSource.ConventionContainersId && e.Source.IncludeNames.SequenceEqual(["gateway"]));

            // The MCP twin goes through the same mapping.
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            Assert.Equal("convention", tools.SetProductLogSources([new LogSourceDto { Id = LogSource.ConventionRootId, Kind = "folder" }], product.Id).Sources.Single().Origin);
        }

        [Fact]
        public async Task ATypesSourcesListingAConventionalSource_AreRefused_UnderTheId()
        {
            var (_, type) = await WorldAsync();

            var result = Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto
            {
                Sources = [new LogSourceDto { Id = LogSource.ConventionRootId, Kind = "folder" }],
            });

            Assert.Equal(422, StatusOf(result));
            Assert.Equal(["sources[0].id"], ErrorOf(result).Details.Keys);
        }

        // === The revision a whole-list write was made against (#2043) ===

        [Fact]
        public async Task TheProductsSources_AreRefusedOverANewerRevision_AsTheTypesRulesAre()
        {
            var (product, type) = await WorldAsync();
            var revision = Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id))).Revision;
            var folder = new LogSourceDto { Kind = "folder", Path = "C:/logs/a", Include = ["*.log"], Module = "a", LogKind = "main" };

            var set = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [folder], ExpectedRevision = revision });
            Assert.Equal(200, StatusOf(set));
            Assert.Equal(revision + 1, Assert.IsType<ProductLogsDto>(BodyOf(set)).Revision);

            var stale = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [], ExpectedRevision = revision });
            Assert.Equal(409, StatusOf(stale));
            Assert.Equal(StaleRulesError(type), (ErrorOf(stale).Error, ErrorOf(stale).Message.Contains("changed meanwhile")));
            Assert.Single(_model.GetProduct(product.Id).Value.Model.Sources);
            Assert.Equal(revision + 1, _model.GetProduct(product.Id).Value.Model.Revision);

            // Absent: no check, as before.
            Assert.Equal(200, StatusOf(Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [] })));
            Assert.Empty(_model.GetProduct(product.Id).Value.Model.Sources);
        }

        // The disabled ids name sources of the product's type: a change of the type's sources since the page read the product
        // would make them switch off a source the administrator never saw, so they carry the type's revision too.
        [Fact]
        public async Task TheProductsDisabledTypeSources_AreRefusedAfterTheTypeChanged()
        {
            var (product, type) = await WorldAsync();
            LogSourceDto TypeSource(string id) => new() { Id = id, Kind = "folder", Path = $"C:/logs/{id}", Include = ["*.log"], Module = id, LogKind = "main" };

            Assert.Equal(200, StatusOf(Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [TypeSource("srv-a")] })));
            Assert.Equal(200, StatusOf(Controller().SetProductLogType(product.Id, new SetProductLogTypeRequestDto { ProductType = type })));

            var loaded = Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id)));
            Assert.Equal(_model.GetProductType(type).Value.Revision, loaded.ProductTypeRevision);

            // Another administrator changes the type's sources meanwhile.
            Assert.Equal(200, StatusOf(Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [TypeSource("srv-b")] })));

            var stale = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [],
                DisabledTypeSourceIds = ["srv-a"],
                ExpectedRevision = loaded.Revision,
                ExpectedTypeRevision = loaded.ProductTypeRevision,
            });
            Assert.Equal(409, StatusOf(stale));
            Assert.Equal(StaleRulesError(type), (ErrorOf(stale).Error, ErrorOf(stale).Message.Contains("changed meanwhile")));
            Assert.Empty(_model.GetProduct(product.Id).Value.Model.DisabledTypeSourceIds);
            Assert.Equal(loaded.Revision, _model.GetProduct(product.Id).Value.Model.Revision);

            // Read again: both revisions match.
            var reloaded = Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id)));
            Assert.Equal(200, StatusOf(Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [],
                DisabledTypeSourceIds = ["srv-b"],
                ExpectedRevision = reloaded.Revision,
                ExpectedTypeRevision = reloaded.ProductTypeRevision,
            })));
            Assert.Equal(["srv-b"], _model.GetProduct(product.Id).Value.Model.DisabledTypeSourceIds);

            // Absent: no check, as before.
            Assert.Equal(200, StatusOf(Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [], ExpectedTypeRevision = null })));
        }

        [Fact]
        public async Task AnExpectedTypeRevision_ForAProductWithoutAType_Is409()
        {
            var (product, _) = await WorldAsync();
            var loaded = Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id)));
            Assert.Null(loaded.ProductTypeRevision);

            var refused = Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto { Sources = [], ExpectedTypeRevision = 1 });
            Assert.Equal(409, StatusOf(refused));
            Assert.Equal(loaded.Revision, _model.GetProduct(product.Id).Value.Model.Revision);

            Assert.Equal(200, StatusOf(Controller().SetProductLogSources(product.Id, new SetProductLogSourcesRequestDto
            {
                Sources = [],
                ExpectedRevision = loaded.Revision,
                ExpectedTypeRevision = loaded.ProductTypeRevision,
            })));
        }

        [Fact]
        public async Task TheProductSourcesMcpTool_TakesTheExpectedTypeRevision()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            tools.SetProductLogType(product.Id, type);

            var typeRevision = tools.GetProductLogs(product.Id).ProductTypeRevision;
            tools.UpdateLogProductType(type, "changed meanwhile");

            Assert.Throws<McpException>(() => tools.SetProductLogSources([], product.Id, expectedTypeRevision: typeRevision));
            Assert.NotNull(tools.SetProductLogSources([], product.Id, expectedTypeRevision: tools.GetProductLogs(product.Id).ProductTypeRevision));
        }

        [Fact]
        public async Task TheTypesSources_AreRefusedOverANewerRevision()
        {
            var (_, type) = await WorldAsync();
            var revision = _model.GetProductType(type).Value.Revision;
            var folder = new LogSourceDto { Kind = "folder", Path = "C:/logs/a", Include = ["*.log"], Module = "a", LogKind = "main" };

            var set = Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [folder], ExpectedRevision = revision });
            Assert.Equal(200, StatusOf(set));
            Assert.Equal(revision + 1, Assert.IsType<LogProductTypeDto>(BodyOf(set)).Revision);

            var stale = Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [], ExpectedRevision = revision });
            Assert.Equal(409, StatusOf(stale));
            Assert.Equal(StaleRulesError(type), (ErrorOf(stale).Error, ErrorOf(stale).Message.Contains("changed meanwhile")));
            Assert.Single(_model.GetProductType(type).Value.Sources);

            Assert.Equal(200, StatusOf(Controller().SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [] })));
            Assert.Empty(_model.GetProductType(type).Value.Sources);
        }

        [Fact]
        public async Task TheMaskingRulesOfAllTypes_AreRefusedOverANewerRevision()
        {
            var (_, type) = await WorldAsync();
            var revision = Assert.IsType<LogMaskingRulesDto>(BodyOf(Controller().GetLogMaskingRules())).Revision;
            var rule = new LogMaskingRuleDto { Kind = "jsonKeys", Keys = [$"k{Guid.NewGuid():N}"] };

            var set = Controller().SetLogMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [rule], ExpectedRevision = revision });
            Assert.Equal(200, StatusOf(set));
            Assert.Equal(revision + 1, Assert.IsType<LogMaskingRulesDto>(BodyOf(set)).Revision);

            var stale = Controller().SetLogMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [], ExpectedRevision = revision });
            Assert.Equal(409, StatusOf(stale));
            Assert.Equal(StaleRulesError(type), (ErrorOf(stale).Error, ErrorOf(stale).Message.Contains("changed meanwhile")));
            Assert.Single(_model.GetGlobalMasking().Rules);

            Assert.Equal(200, StatusOf(Controller().SetLogMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [] })));
            Assert.Empty(_model.GetGlobalMasking().Rules);
        }

        [Fact]
        public async Task TheWholeListMcpTools_TakeTheExpectedRevision()
        {
            var (product, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var folder = new LogSourceDto { Kind = "folder", Path = "C:/logs/a", Include = ["*.log"], Module = "a", LogKind = "main" };

            var productRevision = tools.GetProductLogs(product.Id).Revision;
            Assert.Equal(productRevision + 1, tools.SetProductLogSources([folder], product.Id, expectedRevision: productRevision).Revision);
            Assert.Throws<McpException>(() => tools.SetProductLogSources([], product.Id, expectedRevision: productRevision));

            var typeRevision = tools.GetLogProductType(type).Revision;
            Assert.Equal(typeRevision + 1, tools.SetLogProductTypeSources(type, [folder], expectedRevision: typeRevision).Revision);
            Assert.Throws<McpException>(() => tools.SetLogProductTypeSources(type, [], expectedRevision: typeRevision));

            var maskingRevision = tools.GetLogMaskingRules().Revision;
            var rule = new LogMaskingRuleDto { Kind = "jsonKeys", Keys = [$"k{Guid.NewGuid():N}"] };
            Assert.Equal(maskingRevision + 1, tools.SetLogMaskingRules([rule], expectedRevision: maskingRevision).Revision);
            Assert.Throws<McpException>(() => tools.SetLogMaskingRules([], expectedRevision: maskingRevision));

            Assert.Empty(tools.SetLogMaskingRules([]).Rules);
        }

        // #2118: a row a module's collector reported is removed by hand, over REST and MCP alike.
        private async Task<ProductModel> ProductWithReportedRowsAsync()
        {
            var (product, type) = await WorldAsync();
            Assert.True(_model.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "info", Mask = "*.log" }] }], [], null,
                InitiatorInfo.AsUser("setup")).Success);
            Assert.True(_model.SetProductType(product.Id, type, InitiatorInfo.AsUser("setup")).Success);

            var collector = InitiatorInfo.AsCollector("api-key", false);
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", collector));
            Assert.Null(_model.ReportModuleFolder(product.Id, null, "Api", "/srv/api", collector));
            _records.Clear();

            return product;
        }

        [Fact]
        public async Task AReportedRow_IsRemovedOverRest_WithTheRevisionCheck_AndAMissingRowIsA404NamingIt()
        {
            var product = await ProductWithReportedRowsAsync();
            var revision = _model.GetProduct(product.Id).Value.Model.Revision;

            var stale = Controller().RemoveReportedProductLogModule(product.Id, "Api", "host-a", revision - 1);
            Assert.Equal(409, StatusOf(stale));
            Assert.Contains("changed meanwhile", ErrorOf(stale).Message);

            var removed = Controller().RemoveReportedProductLogModule(product.Id, "Api", "HOST-A", revision);
            Assert.Equal(200, StatusOf(removed));
            Assert.Equal(revision + 1, Assert.IsType<ProductLogsDto>(BodyOf(removed)).Revision);
            Assert.Equal([("Api", (string)null)], _model.GetProduct(product.Id).Value.Model.ModuleFolders.Select(r => (r.Module, r.Host)));
            Assert.Contains(_records, r => r.PropertyName == "Reported module folder" && r.OldValue == "Api on host-a: /var/log/api" && r.NewValue == "");

            // The row is gone: a 404 that says which row, unlike the single body of an unknown product.
            var missing = Controller().RemoveReportedProductLogModule(product.Id, "Api", "host-a");
            Assert.Equal(404, StatusOf(missing));
            Assert.Equal(ManagementApiErrors.NotFoundCode, ErrorOf(missing).Error);
            Assert.Equal($"Product '{product.DisplayName}' has no folder reported by module 'Api' from host 'host-a'.", ErrorOf(missing).Message);

            var unknown = Controller().RemoveReportedProductLogModule(Guid.NewGuid(), "Api", "host-a");
            Assert.Equal(404, StatusOf(unknown));
            Assert.Equal(ManagementApiErrors.NotFoundMessage, ErrorOf(unknown).Message);

            Assert.Equal(422, StatusOf(Controller().RemoveReportedProductLogModule(product.Id, null)));

            // No host: the module's row for every host.
            Assert.Equal(200, StatusOf(Controller().RemoveReportedProductLogModule(product.Id, "Api")));
            Assert.Empty(_model.GetProduct(product.Id).Value.Model.ModuleFolders);
        }

        [Fact]
        public async Task AReportedRow_IsRemovedOnlyByAnAdministrator_AndAReadOnlyTokenCannot()
        {
            var product = await ProductWithReportedRowsAsync();
            var before = _model.GetProduct(product.Id).Value.Model;

            Admit(read: false, write: false);
            Assert.Equal(403, StatusOf(Controller().RemoveReportedProductLogModule(product.Id, "Api", "host-a")));

            Admit(read: true, write: false);
            var readOnly = Controller().RemoveReportedProductLogModule(product.Id, "Api", "host-a");
            Assert.Equal(403, StatusOf(readOnly));
            Assert.Equal(PolicyWriteResult.WriteDeniedMessage, ErrorOf(readOnly).Message);

            // The page's cookie seam: a web user who is not an administrator is refused too.
            var viewer = new User("cookie-viewer") { Id = Guid.NewGuid(), IsAdmin = false };
            Assert.Equal(403, StatusOf(Service().RemoveReportedModuleFolder(product.Id, new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-a" },
                viewer, new CookieAdminAccess(viewer)).ToActionResult()));

            Assert.Same(before, _model.GetProduct(product.Id).Value.Model);
            Assert.Empty(_records);
        }

        [Fact]
        public async Task TheRemoveReportedRowMcpTool_RendersTheSameService_AndSaysTheRowComesBack()
        {
            var product = await ProductWithReportedRowsAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));

            var description = typeof(ProductLogsMcpTools).GetMethod(nameof(ProductLogsMcpTools.RemoveReportedProductLogModule))!
                .GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;
            Assert.Contains("If the module reports its folder again, the row comes back.", description);

            var revision = tools.GetProductLogModules(product.Id).Revision;
            Assert.Throws<McpException>(() => tools.RemoveReportedProductLogModule(product.Id, "Api", "host-a", revision - 1));
            Assert.Equal(revision + 1, tools.RemoveReportedProductLogModule(product.Id, "Api", "host-a", revision).Revision);

            var missing = Assert.Throws<McpException>(() => tools.RemoveReportedProductLogModule(product.Id, "Api", "host-a"));
            Assert.Equal($"Product '{product.DisplayName}' has no folder reported by module 'Api' from host 'host-a'.", missing.Message);
            Assert.Equal(ManagementApiErrors.NotFoundMessage,
                Assert.Throws<McpException>(() => tools.RemoveReportedProductLogModule(Guid.NewGuid(), "Api")).Message);

            Assert.Equal(revision + 2, tools.RemoveReportedProductLogModule(product.Id, "Api").Revision);
            Assert.DoesNotContain(tools.GetProductLogModules(product.Id).Modules, m => m.Origin == "collector");

            Admit(read: true, write: false);
            Assert.Equal(PolicyWriteResult.WriteDeniedMessage,
                Assert.Throws<McpException>(() => tools.RemoveReportedProductLogModule(product.Id, "Api")).Message);
        }

        // #2118 part 5a: the read of the module table answers each reported row's declared kinds, over REST and MCP alike;
        // nothing writes them (a table sent back keeps the reported rows as they are).
        [Fact]
        public async Task TheModuleTableRead_AnswersTheDeclaredKindsOfAReportedRow_OverRestAndMcp()
        {
            var product = await ProductWithReportedRowsAsync();
            LogDeclaredKind[] declared =
            [
                new() { Name = "event", Mask = "*.log", StartPattern = @"^\d", Vrl = ".x = 1" },
                new() { Name = "counters", Mask = "*.csv" },
                new() { Name = "info", Mask = "declared *.log" },
            ];
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", InitiatorInfo.AsCollector("api-key", false), declared));

            var rest = Assert.IsType<ProductModuleLogsDto>(BodyOf(Controller().GetProductLogModules(product.Id)));
            var mcp = new ProductLogsMcpTools(Service(), HttpOf(_caller)).GetProductLogModules(product.Id);

            foreach (var read in new[] { rest, mcp })
            {
                var hostRow = read.Modules.Single(m => m.Host == "host-a");
                Assert.Equal([("event", "*.log", @"^\d", ".x = 1", false), ("counters", "*.csv", null, null, false), ("info", "declared *.log", null, null, true)],
                    hostRow.DeclaredKinds.Select(k => (k.Name, k.Mask, k.StartPattern, k.Vrl, k.OverriddenByType)));
                Assert.Empty(read.Modules.Single(m => m.Origin == "collector" && m.Host is null).DeclaredKinds);

                // Part 5c: the declared kinds the type does not override are read, each with its source and its own state.
                Assert.Equal([("info", "type", "module:Api@host-a/info"), ("event", "application", "module:Api@host-a/event"), ("counters", "application", "module:Api@host-a/counters")],
                    hostRow.Kinds.Select(k => (k.Kind, k.Origin, k.SourceId)));
                Assert.All(hostRow.Kinds, k => Assert.False(string.IsNullOrEmpty(k.State)));
            }

            // The table read and sent back (with the reported rows marked collector) leaves the declared kinds as they are.
            var revision = _model.GetProduct(product.Id).Value.Model.Revision;
            var table = Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id))).ModuleFolders;
            Assert.Equal(200, StatusOf(Controller().SetProductLogModules(product.Id, new SetProductLogModulesRequestDto { Modules = table, ExpectedRevision = revision })));
            Assert.Equal(declared, _model.GetProduct(product.Id).Value.Model.ModuleFolders.Single(r => r.Host == "host-a").DeclaredKinds);
        }

        // #2118 part 5e: the type's switched-off kinds are read and written with its tree, over REST and MCP alike; a write
        // that leaves them out keeps them; the module table marks a declared kind switched off and does not read it.
        [Fact]
        public async Task SwitchedOffKinds_AreReadAndWrittenWithTheTree_OverRestAndMcp()
        {
            var product = await ProductWithReportedRowsAsync();
            var type = _model.GetProduct(product.Id).Value.Model.ProductType;
            Assert.Null(_model.ReportModuleFolder(product.Id, "host-a", "Api", "/var/log/api", InitiatorInfo.AsCollector("api-key", false),
                [new LogDeclaredKind { Name = "counters", Mask = "*.csv" }, new LogDeclaredKind { Name = "info", Mask = "declared *.log" }]));
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var tree = new[] { new LogTypeModuleDto { Name = "Api", Kinds = [new LogTypeKindDto { Name = "info", Mask = "*.log" }] } };

            var revision = Assert.IsType<LogProductTypeDto>(BodyOf(Controller().GetLogProductType(type))).Revision;
            var set = Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = tree,
                Parsings = [],
                SwitchedOffKinds = [new LogSwitchedOffKindDto { Module = "Api", Kind = "counters" }, new LogSwitchedOffKindDto { Module = "Api", Kind = "info" }],
                ExpectedRevision = revision,
            });
            Assert.Equal(200, StatusOf(set));

            var expected = new[] { ("Api", "counters"), ("Api", "info") };
            Assert.Equal(expected, Assert.IsType<LogProductTypeDto>(BodyOf(set)).SwitchedOffKinds.Select(k => (k.Module, k.Kind)));
            Assert.Equal(expected, Assert.IsType<LogProductTypeDto>(BodyOf(Controller().GetLogProductType(type))).SwitchedOffKinds.Select(k => (k.Module, k.Kind)));
            Assert.Equal(expected, tools.GetLogProductType(type).SwitchedOffKinds.Select(k => (k.Module, k.Kind)));

            // Over MCP: left out, kept; an empty list switches every one on; a bad name is the field-keyed error.
            revision = tools.SetLogProductTypeModules(type, tree, [], revision + 1).Revision;
            Assert.Equal(expected, tools.GetLogProductType(type).SwitchedOffKinds.Select(k => (k.Module, k.Kind)));
            Assert.Throws<McpException>(() => tools.SetLogProductTypeModules(type, tree, [], revision, [new LogSwitchedOffKindDto { Module = "Api", Kind = "bad kind" }]));
            Assert.Equal(422, StatusOf(Controller().SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto
            {
                Modules = tree,
                SwitchedOffKinds = [new LogSwitchedOffKindDto { Module = "Api", Kind = "bad kind" }],
            })));

            // The table read: "counters" is switched off and not read; "info" is overridden (the type's kind wins), never both.
            foreach (var read in new[] { Assert.IsType<ProductModuleLogsDto>(BodyOf(Controller().GetProductLogModules(product.Id))), tools.GetProductLogModules(product.Id) })
            {
                var hostRow = read.Modules.Single(m => m.Host == "host-a");
                Assert.Equal([("counters", false, true), ("info", true, false)], hostRow.DeclaredKinds.Select(k => (k.Name, k.OverriddenByType, k.SwitchedOffByType)));
                Assert.Equal([("info", "type")], hostRow.Kinds.Select(k => (k.Kind, k.Origin)));
            }

            Assert.Empty(tools.SetLogProductTypeModules(type, tree, [], revision, []).SwitchedOffKinds);
            Assert.Equal([("info", "type"), ("counters", "application")],
                tools.GetProductLogModules(product.Id).Modules.Single(m => m.Host == "host-a").Kinds.Select(k => (k.Kind, k.Origin)));
        }

        // The 409 of the type's rules written over a newer revision, the envelope the other whole-list writes answer too.
        private (string Error, bool Meanwhile) StaleRulesError(string type)
        {
            var revision = _model.GetProductType(type).Value.Revision;
            var stale = Controller().SetLogProductTypeRules(type, new SetLogProductTypeRulesRequestDto { ExpectedRevision = revision + 1 });

            Assert.Equal(409, StatusOf(stale));
            return (ErrorOf(stale).Error, ErrorOf(stale).Message.Contains("changed meanwhile"));
        }

        [Fact]
        public async Task AFolderTenant_IsSetGivenAndCleared_AndAnUnknownFolderIs404()
        {
            Assert.Equal(404, StatusOf(Controller().GetFolderLogTenant(Guid.NewGuid())));
            Assert.Equal(404, StatusOf(Controller().SetFolderLogTenant(Guid.NewGuid(), new SetFolderLogTenantRequestDto { Tenant = "3:7" })));
            Assert.Equal(422, StatusOf(Controller().SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3" })));

            var set = Controller().SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3:7" });
            Assert.Equal(new FolderLogTenantDto { FolderId = _folderId, Tenant = "3:7", IsDefault = false }, BodyOf(set));
            Assert.Equal(new FolderLogTenantDto { FolderId = _folderId, Tenant = "3:7", IsDefault = false }, BodyOf(Controller().GetFolderLogTenant(_folderId)));

            var cleared = Controller().SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto());
            Assert.Equal(new FolderLogTenantDto { FolderId = _folderId, Tenant = LogTenant.Default.ToString(), IsDefault = true }, BodyOf(cleared));

            await Task.CompletedTask;
        }

        [Fact]
        public async Task AProductType_IsDeletedWith204_ThenIsNotFound()
        {
            var (_, type) = await WorldAsync();

            Assert.Equal(204, StatusOf(Controller().DeleteLogProductType(type)));
            Assert.Equal(404, StatusOf(Controller().DeleteLogProductType(type)));
            Assert.Equal(404, StatusOf(Controller().GetLogProductType(type)));
        }

        [Fact]
        public void TheStoreNames_WhileNoStoreIsConfigured_AreEmptyAndNotListed()
        {
            var names = Assert.IsType<StoreLogNamesDto>(BodyOf(Controller().GetStoreLogNames()));

            Assert.False(names.IsConfigured);
            Assert.Null(names.ListedAt);
            Assert.Empty(names.Names);
        }


        // === The store as the server is set up for it (#2043) ===

        [Fact]
        public void TheStore_WhileNoneIsConfigured_IsOff()
        {
            var store = Assert.IsType<LogStoreDto>(BodyOf(Controller().GetLogStore().GetAwaiter().GetResult()));

            Assert.Equal(("off", "off", (string)null), (store.Mode, store.ReadPath, store.DefaultClass));
            Assert.Empty(store.Classes);
        }

        [Fact]
        public void TheBundledStore_IsShownByClass_ReadThroughTheGate_WithoutAnAddressLoginOrSecret()
        {
            var options = BundledStoreOptions();

            var store = Assert.IsType<LogStoreDto>(BodyOf(Controller(storeOptions: options, addresses: new LogGateQueryAddresses(options)).GetLogStore().GetAwaiter().GetResult()));

            Assert.Equal(("bundled", "gate", "short"), (store.Mode, store.ReadPath, store.DefaultClass));
            Assert.Equal(["short", "long"], store.Classes.Select(c => c.Name));

            var shortClass = store.Classes[0];
            Assert.Equal((60d, "50GiB", "product", true), (shortClass.RetentionDays, shortClass.MaxDisk, shortClass.NameField, shortClass.DeletionAvailable));
            Assert.Equal(LogStoreOptions.BundledStreamFields, shortClass.StreamFields);
            Assert.Equal(["0:0", "7:3"], shortClass.Tenants.Select(t => t.Tenant));
            Assert.All(shortClass.Tenants, t => Assert.Equal(LogStoreOptions.BundledStreamFields, t.StreamFields));
            Assert.Equal((365d, "20GiB"), (store.Classes[1].RetentionDays, store.Classes[1].MaxDisk));

            AssertNoAddressLoginOrSecret(store, options);
        }

        [Fact]
        public void AnExistingStore_ShowsEachTenantsStreamFields_AndAnUnknownRetentionAndDiskCap_WithoutAnAddressLoginOrSecret()
        {
            var options = ExistingOptions();

            var store = Assert.IsType<LogStoreDto>(BodyOf(Controller(storeOptions: options, addresses: new StoreQueryAddresses(options)).GetLogStore().GetAwaiter().GetResult()));

            Assert.Equal(("existing", "store", "short"), (store.Mode, store.ReadPath, store.DefaultClass));

            var shortClass = Assert.Single(store.Classes);
            Assert.Equal(("service", (double?)null, (string)null), (shortClass.NameField, shortClass.RetentionDays, shortClass.MaxDisk));
            Assert.Equal(["service", "host"], shortClass.StreamFields);
            Assert.Equal([("0:0", "service,host"), ("7:2", "app")], shortClass.Tenants.Select(t => (t.Tenant, string.Join(",", t.StreamFields))));
            Assert.False(shortClass.DeletionAvailable);

            AssertNoAddressLoginOrSecret(store, options);
        }

        [Fact]
        public void TheStoreMcpTool_RendersTheSameService()
        {
            var options = BundledStoreOptions();
            var tools = new ProductLogsMcpTools(Service(storeOptions: options, addresses: new LogGateQueryAddresses(options)), HttpOf(_caller));

            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(BodyOf(Controller(storeOptions: options, addresses: new LogGateQueryAddresses(options)).GetLogStore().GetAwaiter().GetResult())),
                System.Text.Json.JsonSerializer.Serialize(tools.GetLogStore().GetAwaiter().GetResult()));

            Admit(read: false, write: false);
            Assert.Throws<McpException>(() => tools.GetLogStore().GetAwaiter().GetResult());
        }

        private static void AssertNoAddressLoginOrSecret(LogStoreDto store, LogStoreOptions options)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(store);

            Assert.DoesNotContain("://", json);
            Assert.DoesNotContain("@", json);

            foreach (var target in options.Targets)
            {
                Assert.DoesNotContain(target.WriteUri.Host, json);
                Assert.DoesNotContain(target.ReadUri.Host, json);

                foreach (var login in new[] { target.Write, target.Read, target.Delete }.Where(l => l is not null))
                {
                    Assert.DoesNotContain(login.User, json);
                    Assert.DoesNotContain(login.PasswordSecret, json);
                }
            }
        }


        // === Rows that cannot be read ===

        // A read built from a row that failed to read or parse says so by the row's key, instead of answering an empty
        // list or the default tenant; a write to it is the 409 naming the row.
        [Fact]
        public async Task UnreadableRows_ShowInTheReads_AndTheirWritesAre409()
        {
            var product = await AddProductAsync();
            Assert.Equal(200, StatusOf(Controller().AddLogName(product.Id, new AddLogNameRequestDto { Name = $"legacy_{Guid.NewGuid():N}" })));
            var tenantKey = ProductLogsService.FolderTenantRowKey(_folderId);
            _databaseCoreManager.DatabaseCore.PutFolderLogTenant(new HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.FolderLogTenantEntity
            {
                FolderId = _folderId,
                Tenant = "not a tenant",
            });

            var database = new Infrastructure.FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false)
            {
                ShouldFailProductLogsOp = op => op == nameof(Infrastructure.FailingDatabaseCore.GetLogSettings),
            };
            database.UnreadableProductLogsKeys.Add(ProductLogsService.ProductRowKey(product.Id));

            using var model = new ProductLogsService(database, _valuesCache, _journal.Object, new UnconfiguredLogStore());
            database.ShouldFailProductLogsOp = null;

            try
            {
                var controller = Controller(model);

                var masking = Assert.IsType<LogMaskingRulesDto>(BodyOf(controller.GetLogMaskingRules()));
                Assert.Equal([ProductLogsService.LogSettingsRowKey], masking.UnreadableRows);

                var tenant = Assert.IsType<FolderLogTenantDto>(BodyOf(controller.GetFolderLogTenant(_folderId)));
                Assert.Equal([tenantKey], tenant.UnreadableRows);
                Assert.Null(tenant.Tenant);
                Assert.False(tenant.IsDefault);

                var logs = Assert.IsType<ProductLogsDto>(BodyOf(controller.GetProductLogs(product.Id)));
                Assert.Equal([ProductLogsService.ProductRowKey(product.Id)], logs.UnreadableRows);

                var write = controller.SetLogMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [] });
                Assert.Equal(409, StatusOf(write));
                Assert.Contains(ProductLogsService.LogSettingsRowKey, ErrorOf(write).Message);

                write = controller.SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto());
                Assert.Equal(409, StatusOf(write));
                Assert.Contains(tenantKey, ErrorOf(write).Message);

                // Readable rows say nothing about it.
                Assert.Null(Assert.IsType<LogMaskingRulesDto>(BodyOf(Controller().GetLogMaskingRules())).UnreadableRows);
                Assert.Null(Assert.IsType<ProductLogsDto>(BodyOf(Controller().GetProductLogs(product.Id))).UnreadableRows);
            }
            finally
            {
                _databaseCoreManager.DatabaseCore.RemoveFolderLogTenant(_folderId);
            }
        }


        // === Log-based sensors of a type (#2041) ===

        [Fact]
        public async Task TypeSensors_AreSetAndGivenWithStringKinds_JournaledUnderTheType_AndTheTypeRevisionStays()
        {
            var (_, type) = await WorldAsync();
            var typeRevision = _model.GetProductType(type).Value.Revision;

            Assert.Equal(0, Assert.IsType<LogTypeSensorsDto>(BodyOf(Controller().GetLogProductTypeSensors(type))).Revision);

            var set = await Controller().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto
            {
                Sensors =
                [
                    CountSensor("Errors"),
                    new LogSensorDefinitionDto
                    {
                        Name = "Order latency",
                        Filter = "msg:\"order filled\"",
                        Stat = "AVG",
                        Field = "latency_ms",
                        Group = "product",
                        PeriodMinutes = 5,
                        WindowMinutes = 15,
                        Unit = "milliseconds",
                        Alert = new LogSensorAlertDto { Operation = ">=", Target = 250 },
                    },
                ],
                ExpectedRevision = 0,
            }, default);

            Assert.Equal(200, StatusOf(set));
            var dto = Assert.IsType<LogTypeSensorsDto>(BodyOf(set));
            Assert.Equal(1, dto.Revision);
            Assert.Equal(["sensor-1", "sensor-2"], dto.Sensors.Select(s => s.Id));
            Assert.Equal(("count", "stream", 5, (string)null), (dto.Sensors[0].Stat, dto.Sensors[0].Group, dto.Sensors[0].WindowMinutes, dto.Sensors[0].Field));
            Assert.Equal(("avg", "product", 15, "Milliseconds"), (dto.Sensors[1].Stat, dto.Sensors[1].Group, dto.Sensors[1].WindowMinutes, dto.Sensors[1].Unit));
            Assert.Equal((">=", 250d), (dto.Sensors[1].Alert.Operation, dto.Sensors[1].Alert.Target));

            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(dto),
                System.Text.Json.JsonSerializer.Serialize(Assert.IsType<LogTypeSensorsDto>(BodyOf(Controller().GetLogProductTypeSensors(type)))));
            Assert.Equal(typeRevision, _model.GetProductType(type).Value.Revision);

            var record = Assert.Single(_records);
            Assert.Equal($"product type {type}", record.Path);
            Assert.Contains("Log-based sensors", record.PropertyName);
            Assert.Contains("Order latency", record.NewValue);

            // The same set again changes nothing; a stale revision is refused.
            Assert.Equal(1, Assert.IsType<LogTypeSensorsDto>(BodyOf(await Controller().SetLogProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = dto.Sensors }, default))).Revision);
            Assert.Single(_records);

            var stale = await Controller().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [], ExpectedRevision = 0 }, default);
            Assert.Equal(409, StatusOf(stale));
            Assert.Equal(2, _model.GetTypeSensors(type).Value.Definitions.Count);

            // Empty removes them.
            Assert.Empty(Assert.IsType<LogTypeSensorsDto>(BodyOf(await Controller().SetLogProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = [], ExpectedRevision = 1 }, default))).Sensors);
        }

        [Fact]
        public async Task TypeSensorsThatDoNotCheck_Are422_UnderTheKeyOfTheirItem_AndNothingIsSaved()
        {
            var (_, type) = await WorldAsync();

            async Task<ManagementApiErrorDto> RefusedAsync(params LogSensorDefinitionDto[] sensors)
            {
                var result = await Controller().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = sensors }, default);
                Assert.Equal(422, StatusOf(result));
                return ErrorOf(result);
            }

            Assert.Contains("sensors[1].stat", (await RefusedAsync(CountSensor("A"), CountSensor("B") with { Stat = "median" })).Details.Keys);
            Assert.Contains("sensors[0].group", (await RefusedAsync(CountSensor("A") with { Group = "host" })).Details.Keys);
            Assert.Contains("sensors[0].unit", (await RefusedAsync(CountSensor("A") with { Unit = "furlongs" })).Details.Keys);
            Assert.Contains("sensors[0].alert.operation", (await RefusedAsync(CountSensor("A") with { Alert = new LogSensorAlertDto { Operation = "~" } })).Details.Keys);
            Assert.Contains("sensors[0].filter", (await RefusedAsync(CountSensor("A", "error | stats count()"))).Details.Keys);
            Assert.Contains("sensors[0].filter", (await RefusedAsync(CountSensor("A", "_time:5m error"))).Details.Keys);
            Assert.Contains("sensors[1].name", (await RefusedAsync(CountSensor("Errors"), CountSensor("errors"))).Details.Keys);
            Assert.Contains("sensors[0].name", (await RefusedAsync(CountSensor("Lines"))).Details.Keys);
            Assert.Contains("sensors[0].name", (await RefusedAsync(CountSensor("bytes"))).Details.Keys);
            Assert.Contains("sensors[0].field", (await RefusedAsync(CountSensor("A") with { Stat = "sum" })).Details.Keys);

            Assert.Equal(404, StatusOf(await Controller().SetLogProductTypeSensors(UniqueType(), new SetLogProductTypeSensorsRequestDto { Sensors = [] }, default)));
            Assert.Equal(404, StatusOf(Controller().GetLogProductTypeSensors(UniqueType())));

            Assert.Equal(0, _model.GetTypeSensors(type).Value.Revision);
            Assert.Empty(_records);
        }

        [Fact]
        public async Task ASensorKeepingItsNameWithAnotherKindOfValue_Is422UnderItsStat_BeforeTheStoreIsAsked()
        {
            var (_, type) = await WorldAsync();
            Assert.Equal(200, StatusOf(await Controller().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors")] }, default)));

            var queries = new List<string>();
            var average = CountSensor("Errors") with { Stat = "avg", Field = "latency" };
            var refused = await Controller(dryRun: DryRun(LogStoreCallStatus.Ok, queries))
                .SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [average] }, default);

            Assert.Equal(422, StatusOf(refused));
            Assert.Contains("Rename it", string.Join(" ", (string[])ErrorOf(refused).Details["sensors[0].stat"]));
            Assert.Empty(queries);

            Assert.Equal(200, StatusOf(await Controller().SetLogProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = [average with { Name = "Latency" }] }, default)));
        }

        [Fact]
        public async Task ASlowStore_HoldsTheSaveForTheCheckDeadlineAtMost_AndTheAnswerNamesTheSensorsSavedUnchecked()
        {
            var (_, type) = await WorldAsync();

            // The store answers "fast" at once; every other query in 2 s, whatever the token says.
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .Returns<LogStoreTarget, string, LogStoreScope, int, TimeSpan, CancellationToken>(async (_, query, _, _, _, _) =>
                  {
                      if (!query.Contains("(fast)"))
                          await Task.Delay(TimeSpan.FromSeconds(2));

                      return LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false));
                  });

            var dryRun = new HSMServer.Core.LogSensors.LogSensorDryRun(BundledOptions(), client.Object, deadline: TimeSpan.FromMilliseconds(500));
            var sensors = new[] { CountSensor("Fast", "fast") }.Concat(Enumerable.Range(0, 19).Select(i => CountSensor($"Slow {i:00}"))).ToList();

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var saved = await Controller(dryRun: dryRun).SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = sensors }, default);
            watch.Stop();

            // 20 queries of 2 s one after another would take 40 s; four at a time, 10 s.
            Assert.Equal(200, StatusOf(saved));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
            Assert.Equal(sensors.Skip(1).Select(s => s.Name), Assert.IsType<LogTypeSensorsDto>(BodyOf(saved)).Unchecked);
            Assert.Equal(1, _model.GetTypeSensors(type).Value.Revision);

            // Every sensor checked: no list.
            Assert.Null(Assert.IsType<LogTypeSensorsDto>(BodyOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Ok)).SetLogProductTypeSensors(type,
                new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Fast", "fast")] }, default))).Unchecked);
        }

        [Fact]
        public async Task AQueryTheStoreRefuses_Is422UnderItsFilter_AndAStoreThatCannotBeAsked_DoesNotBlockTheSave()
        {
            var (_, type) = await WorldAsync();
            var queries = new List<string>();
            var request = new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors", "level:error"), CountSensor("Slow", "latency:>500")] };

            var refused = await Controller(dryRun: DryRun(LogStoreCallStatus.Refused, queries)).SetLogProductTypeSensors(type, request, default);

            Assert.Equal(422, StatusOf(refused));
            Assert.Equal(["sensors[0].filter", "sensors[1].filter"], ErrorOf(refused).Details.Keys.Order());
            Assert.Contains("cannot parse", string.Join(" ", (string[])ErrorOf(refused).Details["sensors[0].filter"]));
            Assert.Equal(0, _model.GetTypeSensors(type).Value.Revision);
            Assert.Equal(2, queries.Count);
            Assert.All(queries, q => Assert.StartsWith("_time:[", q));
            Assert.Contains("(level:error)", queries[0]);

            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Unreachable)).SetLogProductTypeSensors(type, request, default)));
            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Busy)).SetLogProductTypeSensors(type,
                request with { Sensors = [CountSensor("Errors")] }, default)));
            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Ok)).SetLogProductTypeSensors(type, request, default)));
            Assert.Equal(3, _model.GetTypeSensors(type).Value.Revision);
        }

        [Fact]
        public async Task TheSensorsOfAProduct_AreItsTypesDefinitions_AndTheJobsThatReadItsNames()
        {
            var (product, type) = await WorldAsync();
            Assert.Equal(200, StatusOf(Controller().SetProductLogType(product.Id, new SetProductLogTypeRequestDto { ProductType = type })));
            Assert.Equal(200, StatusOf(await Controller().SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors")] }, default)));

            // Without a store nothing reads the logs.
            var off = Assert.IsType<ProductLogSensorsDto>(BodyOf(Controller().GetProductLogSensors(product.Id)));
            Assert.False(off.Running);
            Assert.Equal((type, 1L), (off.TypeSensors.ProductType, off.TypeSensors.Revision));
            Assert.Empty(off.Streams);
            Assert.Empty(off.Jobs);

            var scheduler = new HSMServer.Core.LogSensors.LogSensorScheduler(BundledOptions(), Mock.Of<ILogStoreClient>(), null, _model.GetLogSensorInputs,
                Mock.Of<HSMServer.Core.Cache.IServerSensorValues>(), null);
            var on = Assert.IsType<ProductLogSensorsDto>(BodyOf(Controller(scheduler: scheduler).GetProductLogSensors(product.Id)));

            Assert.True(on.Running);
            Assert.Equal(
                ["short/streams", "short/credentials", "short/definition/sensor-1", "long/streams", "long/credentials", "long/definition/sensor-1"],
                on.Jobs.Select(j => string.Join("/", new[] { j.Class, j.Kind, j.DefinitionId }.Where(p => p is not null))));
            Assert.All(on.Jobs, j => Assert.Equal([product.DisplayName], j.Names));
            Assert.All(on.Jobs, j => Assert.Null(j.PostedUpTo));

            Assert.Equal(404, StatusOf(Controller(scheduler: scheduler).GetProductLogSensors(Guid.NewGuid())));
        }

        [Fact]
        public async Task TheTypeSensorsMcpTools_RenderTheSameService()
        {
            var (_, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));

            var set = await tools.SetLogProductTypeSensors(type, [CountSensor("Errors")], expectedRevision: 0);
            Assert.Equal("Errors", Assert.Single(set.Sensors).Name);
            Assert.Equal(1, tools.GetLogProductTypeSensors(type).Revision);

            await Assert.ThrowsAsync<McpException>(() => tools.SetLogProductTypeSensors(type, [CountSensor("Errors")], expectedRevision: 0));
            await Assert.ThrowsAsync<McpException>(() => tools.SetLogProductTypeSensors(type, [CountSensor("Lines")]));
        }


        // === Saved queries of a type (#2043) ===

        [Fact]
        public async Task TypeQueries_AreSetAndGiven_JournaledUnderTheType_AndTheTypeRevisionStays()
        {
            var (_, type) = await WorldAsync();
            var typeRevision = _model.GetProductType(type).Value.Revision;

            Assert.Equal(0, Assert.IsType<LogTypeQueriesDto>(BodyOf(Controller().GetLogProductTypeQueries(type))).Revision);

            var set = await Controller().SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto
            {
                Queries =
                [
                    SavedQuery("Errors"),
                    new LogSavedQueryDto { Id = "fills", Name = "Order fills", Description = "Fills by venue", Language = "LogsQL", Query = "msg:\"order filled\" | stats by (venue) count()" },
                ],
                ExpectedRevision = 0,
            }, default);

            Assert.Equal(200, StatusOf(set));
            var dto = Assert.IsType<LogTypeQueriesDto>(BodyOf(set));
            Assert.Equal((type, 1L), (dto.ProductType, dto.Revision));
            Assert.Equal(["query-1", "fills"], dto.Queries.Select(q => q.Id));
            Assert.All(dto.Queries, q => Assert.Equal("logsql", q.Language));
            Assert.Equal("Fills by venue", dto.Queries[1].Description);
            Assert.Null(dto.Unchecked);

            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(dto),
                System.Text.Json.JsonSerializer.Serialize(Assert.IsType<LogTypeQueriesDto>(BodyOf(Controller().GetLogProductTypeQueries(type)))));
            Assert.Equal(typeRevision, _model.GetProductType(type).Value.Revision);

            var record = Assert.Single(_records);
            Assert.Equal($"product type {type}", record.Path);
            Assert.Equal("Saved queries", record.PropertyName);
            Assert.Contains("Order fills", record.NewValue);
            Assert.Equal(InitiatorInfo.AsUser("admin").ToString(), record.Initiator);

            var stale = await Controller().SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = [], ExpectedRevision = 0 }, default);
            Assert.Equal(409, StatusOf(stale));
            Assert.Contains("changed meanwhile", ErrorOf(stale).Message);
            Assert.Equal(2, _model.GetTypeQueries(type).Value.Queries.Count);

            Assert.Empty(Assert.IsType<LogTypeQueriesDto>(BodyOf(await Controller().SetLogProductTypeQueries(type,
                new SetLogProductTypeQueriesRequestDto { Queries = [], ExpectedRevision = 1 }, default))).Queries);
        }

        [Fact]
        public async Task TypeQueriesThatDoNotCheck_Are422_UnderTheKeyOfTheirItem_BeforeTheStoreIsAsked()
        {
            var (_, type) = await WorldAsync();
            var queries = new List<string>();

            async Task<ManagementApiErrorDto> RefusedAsync(params LogSavedQueryDto[] items)
            {
                var result = await Controller(dryRun: DryRun(LogStoreCallStatus.Ok, queries))
                    .SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = items }, default);
                Assert.Equal(422, StatusOf(result));
                return ErrorOf(result);
            }

            Assert.Contains("queries[1].name", (await RefusedAsync(SavedQuery("Errors"), SavedQuery("errors"))).Details.Keys);
            Assert.Contains("queries[0].name", (await RefusedAsync(SavedQuery("a/b"))).Details.Keys);
            Assert.Contains("queries[0].query", (await RefusedAsync(SavedQuery("A", "x:SECRET[store.short_password]"))).Details.Keys);
            Assert.Contains("queries[0].query", (await RefusedAsync(SavedQuery("A", new string('x', 4097)))).Details.Keys);
            Assert.Contains("queries[0].language", (await RefusedAsync(SavedQuery("A") with { Language = "promql" })).Details.Keys);
            Assert.Contains("queries", (await RefusedAsync([.. Enumerable.Range(0, 51).Select(i => SavedQuery($"Q{i}"))])).Details.Keys);
            Assert.Empty(queries);

            Assert.Equal(404, StatusOf(await Controller().SetLogProductTypeQueries(UniqueType(), new SetLogProductTypeQueriesRequestDto { Queries = [] }, default)));
            Assert.Equal(404, StatusOf(Controller().GetLogProductTypeQueries(UniqueType())));

            Assert.Equal(0, _model.GetTypeQueries(type).Value.Revision);
            Assert.Empty(_records);
        }

        [Fact]
        public async Task AQueryTheStoreRefuses_Is422UnderItsQuery_AndAStoreThatCannotBeAsked_DoesNotBlockTheSave()
        {
            var (_, type) = await WorldAsync();
            var queries = new List<string>();
            var request = new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors"), SavedQuery("Slow", "latency:>500 # slow ones")] };

            var refused = await Controller(dryRun: DryRun(LogStoreCallStatus.Refused, queries)).SetLogProductTypeQueries(type, request, default);

            Assert.Equal(422, StatusOf(refused));
            Assert.Equal(["queries[0].query", "queries[1].query"], ErrorOf(refused).Details.Keys.Order());
            Assert.Contains("cannot parse", string.Join(" ", (string[])ErrorOf(refused).Details["queries[0].query"]));
            Assert.Equal(0, _model.GetTypeQueries(type).Value.Revision);

            // Each query as written, then one row at most on a line of its own (past a trailing comment).
            Assert.Equal(["latency:>500 # slow ones\n| limit 1", "level:error | stats count()\n| limit 1"], queries.Order(StringComparer.Ordinal));

            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Unreachable)).SetLogProductTypeQueries(type, request, default)));
            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Busy)).SetLogProductTypeQueries(type,
                request with { Queries = [SavedQuery("Errors")] }, default)));
            Assert.Equal(200, StatusOf(await Controller(dryRun: DryRun(LogStoreCallStatus.Ok)).SetLogProductTypeQueries(type, request, default)));
            Assert.Equal(3, _model.GetTypeQueries(type).Value.Revision);
        }

        [Fact]
        public async Task ASlowStore_HoldsTheSaveOfQueriesForTheCheckDeadlineAtMost_AndTheAnswerNamesTheQueriesSavedUnchecked()
        {
            var (_, type) = await WorldAsync();
            var scopes = new ConcurrentQueue<LogStoreScope>();

            // The store answers "fast" at once; every other query in 2 s, whatever the token says.
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .Returns<LogStoreTarget, string, LogStoreScope, int, TimeSpan, CancellationToken>(async (_, query, scope, rows, _, _) =>
                  {
                      Assert.Equal(1, rows);
                      scopes.Enqueue(scope);

                      if (!query.StartsWith("fast"))
                          await Task.Delay(TimeSpan.FromSeconds(2));

                      return LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false));
                  });

            var dryRun = new HSMServer.Core.LogSensors.LogSensorDryRun(BundledOptions(), client.Object, deadline: TimeSpan.FromMilliseconds(500));
            var items = new[] { SavedQuery("Fast", "fast") }.Concat(Enumerable.Range(0, 49).Select(i => SavedQuery($"Slow {i:00}"))).ToList();

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var saved = await Controller(dryRun: dryRun).SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = items }, default);
            watch.Stop();

            Assert.Equal(200, StatusOf(saved));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
            Assert.Equal(items.Skip(1).Select(q => q.Name), Assert.IsType<LogTypeQueriesDto>(BodyOf(saved)).Unchecked);
            Assert.Equal(1, _model.GetTypeQueries(type).Value.Revision);

            // At most four at a time, each scoped to a name no product has, over one minute.
            Assert.InRange(scopes.Count, 1, HSMServer.Core.LogSensors.LogSensorDryRun.Parallel + 1);
            Assert.All(scopes, s => Assert.Contains(HSMServer.Core.LogSensors.LogSensorDryRun.NoProductName, s.ExtraStreamFilters ?? s.ExtraFilters));
            Assert.All(scopes, s => Assert.Equal(TimeSpan.FromMinutes(1), (s.End - s.Start).GetValueOrDefault()));
        }

        [Fact]
        public async Task UnreadableTypeQueries_AreA503ToRead_AndA409ToWrite_NamingTheRow()
        {
            var (_, type) = await WorldAsync();
            Assert.Equal(200, StatusOf(await Controller().SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors")] }, default)));
            var key = ProductLogsService.TypeQueriesRowKey(type);

            var database = new Infrastructure.FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false);
            database.UnreadableProductLogsKeys.Add(key);
            using var model = new ProductLogsService(database, _valuesCache, _journal.Object, new UnconfiguredLogStore());
            _records.Clear();

            var read = Controller(model).GetLogProductTypeQueries(type);
            Assert.Equal(503, StatusOf(read));
            Assert.Contains(key, ErrorOf(read).Message);

            var write = await Controller(model).SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto { Queries = [] }, default);
            Assert.Equal(409, StatusOf(write));
            Assert.Contains(key, ErrorOf(write).Message);

            Assert.Empty(_records);
            Assert.Single(_databaseCoreManager.DatabaseCore.GetAllLogTypeQueries().Rows, r => r.TypeName == type);
        }

        [Fact]
        public async Task TheTypeQueriesMcpTools_RenderTheSameService()
        {
            var (_, type) = await WorldAsync();
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));

            var set = await tools.SetLogProductTypeQueries(type, [SavedQuery("Errors")], expectedRevision: 0);
            Assert.Equal(("Errors", "logsql"), (Assert.Single(set.Queries).Name, set.Queries[0].Language));
            Assert.Equal(1, tools.GetLogProductTypeQueries(type).Revision);

            await Assert.ThrowsAsync<McpException>(() => tools.SetLogProductTypeQueries(type, [SavedQuery("Errors")], expectedRevision: 0));
            await Assert.ThrowsAsync<McpException>(() => tools.SetLogProductTypeQueries(type, [SavedQuery("a/b")]));
            Assert.Throws<McpException>(() => tools.GetLogProductTypeQueries(UniqueType()));
        }


        // === The registrations ===

        // The surface resolves from the server's own registrations, with no log store configured: the model, the
        // administration service, the controller and the MCP tools the way each transport builds them, and the hourly
        // listing as a hosted service. The model (it opens the databases) and the outside services are this test's.
        [Fact]
        public void AddApplicationServices_ResolvesTheSurfaceWithAnUnconfiguredStore()
        {
            var config = new Mock<HSMServer.ServerConfiguration.IServerConfig>();
            config.Setup(c => c.ApiTokens).Returns(new HSMServer.ServerConfiguration.ApiTokensConfig());

            var services = new ServiceCollection().AddApplicationServices(config.Object);

            Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(ProductLogsStoreNamesService));
            Assert.DoesNotContain(services, d => d.ImplementationType == typeof(HSMServer.LogStore.LogSensorsService));
            Assert.DoesNotContain(services, d => d.ServiceType == typeof(HSMServer.Core.LogSensors.LogSensorScheduler));

            services.Replace(ServiceDescriptor.Singleton(_model));
            services.Replace(ServiceDescriptor.Singleton<HSMServer.Core.Cache.ITreeValuesCache>(_valuesCache));
            services.Replace(ServiceDescriptor.Singleton(_folders.Object));
            services.Replace(ServiceDescriptor.Singleton(_users.Object));
            services.Replace(ServiceDescriptor.Singleton(_authorization.Object));

            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            Assert.False(scope.ServiceProvider.GetRequiredService<ILogStoreNameSource>().IsConfigured);
            Assert.IsType<UnconfiguredLogStore>(scope.ServiceProvider.GetRequiredService<ILogStoreSettings>());
            Assert.NotNull(scope.ServiceProvider.GetRequiredService<ProductLogsAdministrationService>());
            Assert.Null(scope.ServiceProvider.GetRequiredService<HostLogConfigurationService>().DirectiveFor(new AccessKeyModel(OwnerId, Guid.NewGuid()), HostPlatform.Linux));
            Assert.NotNull(ActivatorUtilities.CreateInstance<ProductLogsApiController>(scope.ServiceProvider));
            Assert.NotNull(ActivatorUtilities.CreateInstance<ProductLogsMcpTools>(scope.ServiceProvider));
            Assert.NotNull(ActivatorUtilities.CreateInstance<ProductLogsStoreNamesService>(scope.ServiceProvider));
        }


        // === The MCP rendering ===

        [Fact]
        public void TheMcpTools_RenderTheSameService_AndARefusalIsAToolError()
        {
            var tools = new ProductLogsMcpTools(Service(), HttpOf(_caller));
            var name = UniqueType();

            Assert.Equal(name, tools.CreateLogProductType(name).Name);
            Assert.Contains(tools.ListLogProductTypes().Types, t => t.Name == name);
            Assert.Equal(name, tools.DeleteLogProductType(name).Name);

            Admit(read: false, write: false);

            Assert.Throws<McpException>(() => tools.ListLogNames());
            Assert.Throws<McpException>(() => tools.CreateLogProductType(UniqueType()));
        }


        // === The hourly listing of the store's names ===

        [Fact]
        public async Task TheStoreListing_DoesNothingWhileNoStoreIsConfigured()
        {
            await new ProductLogsStoreNamesService(_model, new UnconfiguredLogStore(), _storeNames).ListOnceAsync(default);

            Assert.Null(_storeNames.Last.ListedAt);
            Assert.Empty(_storeNames.Last.Names);
        }

        [Fact]
        public async Task TheStoreListing_AttachesANameEqualToAProductName_AndKeepsWhatItFound()
        {
            var product = await AddProductAsync();
            var unknown = $"unknown_{Guid.NewGuid():N}";
            var store = new FakeStore(LogTenant.Default, (product.DisplayName, 10), (unknown, 3));

            await new ProductLogsStoreNamesService(_model, store, _storeNames).ListOnceAsync(default);

            Assert.NotNull(_storeNames.Last.ListedAt);
            Assert.Contains(_storeNames.Last.Names, n => n.Name == product.DisplayName && n.ProductId == product.Id);
            Assert.Contains(_storeNames.Last.Names, n => n.Name == unknown && n.ProductId is null);
            Assert.Contains(_model.GetProduct(product.Id).Value.Model.Names, n => n.Name == product.DisplayName && n.Origin == LogNameOrigin.Store);
        }

        // The real store connection (#2036): the listing reads the names of the tenant's classes from the store through
        // the adapter and its read client, and attaches the one equal to a product name.
        [Fact]
        public async Task TheStoreListing_GetsTheStoresNamesThroughTheAdapter()
        {
            var product = await AddProductAsync();
            var unknown = $"unknown_{Guid.NewGuid():N}";
            var options = BundledOptions();
            var handler = new StoreHandler(request => request.RequestUri.AbsolutePath.StartsWith("/logs/short/")
                ? $$"""{"values":[{"value":"{{product.DisplayName}}","hits":10}]}"""
                : $$"""{"values":[{"value":"{{unknown}}","hits":3}]}""");
            var client = new HSMServer.Core.LogStore.VictoriaLogsClient(new System.Net.Http.HttpClient(handler), new NoSecrets());
            var store = new HSMServer.Core.LogStore.ConfiguredLogStore(options, client);

            await new ProductLogsStoreNamesService(_model, store, _storeNames).ListOnceAsync(default);

            Assert.NotNull(_storeNames.Last.ListedAt);
            Assert.Contains(_storeNames.Last.Names, n => n.Name == product.DisplayName && n.ProductId == product.Id && n.Lines == 10);
            Assert.Contains(_storeNames.Last.Names, n => n.Name == unknown && n.ProductId is null && n.Lines == 3);
            Assert.Contains(_model.GetProduct(product.Id).Value.Model.Names, n => n.Name == product.DisplayName && n.Origin == LogNameOrigin.Store);
            Assert.Equal(["/logs/long/select/logsql/stream_field_values", "/logs/short/select/logsql/stream_field_values"],
                         handler.Paths.OrderBy(p => p, StringComparer.Ordinal));
        }

        [Fact]
        public void AddApplicationServices_WithAStore_ResolvesTheAdapter()
        {
            var logStore = HSMServer.ServerConfiguration.LogStoreConfig.Bind(
                new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string> { ["LogStore:Mode"] = "Bundled" })
                    .Build().GetSection("LogStore"));
            Assert.Empty(logStore.Resolve("hsm.example.com", name => name == "HSM_LOGS_MODE" ? "bundled" : null));

            var config = new Mock<HSMServer.ServerConfiguration.IServerConfig>();
            config.Setup(c => c.ApiTokens).Returns(new HSMServer.ServerConfiguration.ApiTokensConfig());
            config.Setup(c => c.LogStore).Returns(logStore);

            var services = new ServiceCollection().AddApplicationServices(config.Object);
            services.Replace(ServiceDescriptor.Singleton(_model));
            services.Replace(ServiceDescriptor.Singleton<HSMServer.Core.Cache.ITreeValuesCache>(_valuesCache));
            services.Replace(ServiceDescriptor.Singleton(Mock.Of<HSMServer.Core.DataLayer.IDatabaseCore>()));

            // The sensors from logs (#2041) run only with a store.
            Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(HSMServer.LogStore.LogSensorsService));

            using var provider = services.BuildServiceProvider();

            var scheduler = provider.GetRequiredService<HSMServer.Core.LogSensors.LogSensorScheduler>();
            Assert.Equal(HSMServer.Core.LogSensors.LogSensorOptions.Default, scheduler.Options);

            var settings = Assert.IsType<HSMServer.Core.LogStore.ConfiguredLogStore>(provider.GetRequiredService<ILogStoreSettings>());
            Assert.Same(settings, provider.GetRequiredService<ILogStoreNameSource>());
            Assert.True(provider.GetRequiredService<ILogStoreNameSource>().IsConfigured);
            Assert.Equal(["short", "long"], settings.StorageClasses);

            // The administration surface is given the store's options and the read gate's read path (#2043).
            services.Replace(ServiceDescriptor.Singleton(_folders.Object));
            services.Replace(ServiceDescriptor.Singleton(_users.Object));
            services.Replace(ServiceDescriptor.Singleton(_authorization.Object));
            using var surface = services.BuildServiceProvider();
            using var scope = surface.CreateScope();

            var store = Assert.IsType<LogStoreDto>(scope.ServiceProvider.GetRequiredService<ProductLogsAdministrationService>().GetStore(_caller).Value);
            Assert.Equal(("bundled", "gate", "short"), (store.Mode, store.ReadPath, store.DefaultClass));
            Assert.Equal(("50GiB", 60d), (store.Classes[0].MaxDisk, store.Classes[0].RetentionDays));
        }

        // A tenant the store cannot list is logged by the model and the others are listed; a listing that fails as a
        // whole is logged here, and the last one stays.
        [Fact]
        public async Task AFailingListing_IsLogged_AndTheLastListingStays()
        {
            var product = await AddProductAsync();
            var service = new ProductLogsStoreNamesService(_model, new FakeStore(LogTenant.Default, (product.DisplayName, 1)), _storeNames);
            await service.ListOnceAsync(default);
            var last = _storeNames.Last;

            await new ProductLogsStoreNamesService(_model, new FakeStore(LogTenant.Default) { Broken = true }, _storeNames).ListOnceAsync(default);

            Assert.Same(last, _storeNames.Last);
        }


        // === The world ===

        private sealed record Operation(string Action, bool IsWrite, Func<ProductLogsApiController, IActionResult> Call);

        // Every action, with arguments a call that is let in succeeds on (the product and the type exist).
        private IEnumerable<Operation> Operations(Guid product, string type) =>
        [
            new(nameof(ProductLogsApiController.GetProductLogs), false, c => c.GetProductLogs(product)),
            new(nameof(ProductLogsApiController.GetProductLogHostRules), false, c => c.GetProductLogHostRules(product)),
            new(nameof(ProductLogsApiController.GetProductLogHosts), false, c => c.GetProductLogHosts(product)),
            new(nameof(ProductLogsApiController.GetProductLogModules), false, c => c.GetProductLogModules(product)),
            new(nameof(ProductLogsApiController.SetProductLogModules), true, c => c.SetProductLogModules(product, new SetProductLogModulesRequestDto { Modules = [] })),
            new(nameof(ProductLogsApiController.RemoveReportedProductLogModule), true, c => c.RemoveReportedProductLogModule(product, "Api", "host-a")),
            new(nameof(ProductLogsApiController.SetLogProductTypeModules), true, c => c.SetLogProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = [], Parsings = [] })),
            new(nameof(ProductLogsApiController.GetProductLogSensors), false, c => c.GetProductLogSensors(product)),
            new(nameof(ProductLogsApiController.GetLogNames), false, c => c.GetLogNames()),
            new(nameof(ProductLogsApiController.GetStoreLogNames), false, c => c.GetStoreLogNames()),
            new(nameof(ProductLogsApiController.GetLogStore), false, c => c.GetLogStore(hits: true).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.GetLogVolumes), false, c => c.GetLogVolumes("7d").GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.GetLogHosts), false, c => c.GetLogHosts(product, "linux", "current", 0, 10)),
            new(nameof(ProductLogsApiController.GetLogMaskingRules), false, c => c.GetLogMaskingRules()),
            new(nameof(ProductLogsApiController.GetLogProductTypes), false, c => c.GetLogProductTypes()),
            new(nameof(ProductLogsApiController.GetLogProductType), false, c => c.GetLogProductType(type)),
            new(nameof(ProductLogsApiController.GetFolderLogTenant), false, c => c.GetFolderLogTenant(_folderId)),
            new(nameof(ProductLogsApiController.GetLogProductTypeSensors), false, c => c.GetLogProductTypeSensors(type)),
            new(nameof(ProductLogsApiController.GetLogProductTypeQueries), false, c => c.GetLogProductTypeQueries(type)),
            new(nameof(ProductLogsApiController.GetLogDeletions), false, c => c.GetLogDeletions(default).GetAwaiter().GetResult()),

            new(nameof(ProductLogsApiController.SetProductLogType), true, c => c.SetProductLogType(product, new SetProductLogTypeRequestDto { ProductType = type })),
            new(nameof(ProductLogsApiController.AddLogName), true, c => c.AddLogName(product, new AddLogNameRequestDto { Name = $"legacy_{Guid.NewGuid():N}" })),
            new(nameof(ProductLogsApiController.RemoveLogName), true, c => c.RemoveLogName(product, "legacy")),
            new(nameof(ProductLogsApiController.SetProductLogSources), true, c => c.SetProductLogSources(product, new SetProductLogSourcesRequestDto())),
            new(nameof(ProductLogsApiController.ReleaseOrphanedLogNames), true, c => c.ReleaseOrphanedLogNames(Guid.NewGuid())),
            new(nameof(ProductLogsApiController.SetLogMaskingRules), true, c => c.SetLogMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [] })),
            new(nameof(ProductLogsApiController.CreateLogProductType), true, c => c.CreateLogProductType(new CreateLogProductTypeRequestDto { Name = UniqueType() })),
            new(nameof(ProductLogsApiController.UpdateLogProductType), true, c => c.UpdateLogProductType(type, new UpdateLogProductTypeRequestDto { Description = "changed" })),
            new(nameof(ProductLogsApiController.DeleteLogProductType), true, c => c.DeleteLogProductType(type)),
            new(nameof(ProductLogsApiController.SetLogProductTypeSources), true, c => c.SetLogProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [] })),
            new(nameof(ProductLogsApiController.SetLogProductTypeRules), true, c => c.SetLogProductTypeRules(type, new SetLogProductTypeRulesRequestDto())),
            new(nameof(ProductLogsApiController.PreviewLogProductTypeRules), false, c => c.PreviewLogProductTypeRules(type, PastedPreview(), default).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.SetFolderLogTenant), true, c => c.SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3:7" })),
            new(nameof(ProductLogsApiController.PreviewLogDeletion), true, c => c.PreviewLogDeletion(new LogDeletionRequestDto { ProductId = product }, default).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.RunLogDeletion), true, c => c.RunLogDeletion(new RunLogDeletionRequestDto { ProductId = product }, default).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.StopLogDeletion), true, c => c.StopLogDeletion("1", "short", default).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.SetLogProductTypeSensors), true, c => c.SetLogProductTypeSensors(type, new SetLogProductTypeSensorsRequestDto
            {
                Sensors = [CountSensor("Errors")],
            }, default).GetAwaiter().GetResult()),
            new(nameof(ProductLogsApiController.SetLogProductTypeQueries), true, c => c.SetLogProductTypeQueries(type, new SetLogProductTypeQueriesRequestDto
            {
                Queries = [SavedQuery("Errors")],
            }, default).GetAwaiter().GetResult()),
        ];

        private sealed record ServiceOperation(string Action, bool IsWrite, Func<IActionResult> Call);

        // Every method of the service, called the way the admin page calls it: the web user as the caller, the seam given.
        private IEnumerable<ServiceOperation> ServiceOperations(Guid product, string type, IProductLogsAccess access, ClaimsPrincipal caller = null)
        {
            var service = Service();

            return
            [
                new(nameof(ProductLogsAdministrationService.GetProduct), false, () => service.GetProduct(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProducts), false, () => service.GetProducts(caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetHostRules), false, () => service.GetHostRules(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetHosts), false, () => service.GetHosts(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductModules), false, () => service.GetProductModules(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductModules), true, () => service.SetProductModules(product, new SetProductLogModulesRequestDto { Modules = [] }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.RemoveReportedModuleFolder), true, () => service.RemoveReportedModuleFolder(product,
                    new RemoveReportedModuleFolderRequestDto { Module = "Api", Host = "host-a" }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductTypeModules), true, () => service.SetProductTypeModules(type, new SetLogProductTypeModulesRequestDto { Modules = [], Parsings = [] }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductSensors), false, () => service.GetProductSensors(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetLogNames), false, () => service.GetLogNames(false, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetStoreNames), false, () => service.GetStoreNames(caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetStore), false, () => service.GetStore(caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetStoreAsync), false, () => service.GetStoreAsync(true, caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetVolumesAsync), false, () => service.GetVolumesAsync("1h", caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetLogHosts), false, () => service.GetLogHosts(null, null, null, null, null, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetMaskingRules), false, () => service.GetMaskingRules(caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductTypes), false, () => service.GetProductTypes(caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductType), false, () => service.GetProductType(type, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetFolderTenant), false, () => service.GetFolderTenant(_folderId, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductTypeSensors), false, () => service.GetProductTypeSensors(type, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductTypeQueries), false, () => service.GetProductTypeQueries(type, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetProductQueryLinks), false, () => service.GetProductQueryLinks(product, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.GetLogDeletionsAsync), false, () => service.GetLogDeletionsAsync(caller, default, access).GetAwaiter().GetResult().ToActionResult()),

                new(nameof(ProductLogsAdministrationService.SetProductType), true, () => service.SetProductType(product, new SetProductLogTypeRequestDto { ProductType = type }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.AddLogName), true, () => service.AddLogName(product, new AddLogNameRequestDto { Name = $"legacy_{Guid.NewGuid():N}" }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.RemoveLogName), true, () => service.RemoveLogName(product, "legacy", null, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductSources), true, () => service.SetProductSources(product, new SetProductLogSourcesRequestDto(), caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.ReleaseOrphanedNames), true, () => service.ReleaseOrphanedNames(Guid.NewGuid(), caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetMaskingRules), true, () => service.SetMaskingRules(new SetLogMaskingRulesRequestDto { Rules = [] }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.CreateProductType), true, () => service.CreateProductType(new CreateLogProductTypeRequestDto { Name = UniqueType() }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.UpdateProductType), true, () => service.UpdateProductType(type, new UpdateLogProductTypeRequestDto { Description = "changed" }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductTypeSources), true, () => service.SetProductTypeSources(type, new SetLogProductTypeSourcesRequestDto { Sources = [] }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductTypeRules), true, () => service.SetProductTypeRules(type, new SetLogProductTypeRulesRequestDto(), caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.PreviewProductTypeRulesAsync), false, () => service.PreviewProductTypeRulesAsync(type,
                    PastedPreview(), caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductTypeSensorsAsync), true, () => service.SetProductTypeSensorsAsync(type,
                    new SetLogProductTypeSensorsRequestDto { Sensors = [CountSensor("Errors")] }, caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetProductTypeQueriesAsync), true, () => service.SetProductTypeQueriesAsync(type,
                    new SetLogProductTypeQueriesRequestDto { Queries = [SavedQuery("Errors")] }, caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.SetFolderTenant), true, () => service.SetFolderTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3:7" }, caller, access).ToActionResult()),
                new(nameof(ProductLogsAdministrationService.PreviewLogDeletionAsync), true, () => service.PreviewLogDeletionAsync(
                    new LogDeletionRequestDto { ProductId = product }, caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.RunLogDeletionAsync), true, () => service.RunLogDeletionAsync(
                    new RunLogDeletionRequestDto { ProductId = product }, caller, default, access).GetAwaiter().GetResult().ToActionResult()),
                new(nameof(ProductLogsAdministrationService.StopLogDeletionAsync), true, () => service.StopLogDeletionAsync("short", "1", caller, default, access)
                    .GetAwaiter().GetResult().ToActionResult()),
                // Last: the type is in use by the product above.
                new(nameof(ProductLogsAdministrationService.DeleteProductType), true, () => service.DeleteProductType(type, caller, access).ToActionResult()),
            ];
        }

        private async Task<(ProductModel Product, string Type)> WorldAsync()
        {
            var product = await AddProductAsync();
            var type = UniqueType();

            Assert.True(_model.CreateType(type, null, InitiatorInfo.AsUser("setup")).Success);
            _records.Clear();

            return (product, type);
        }

        // What any refused write could have changed.
        private string Snapshot(Guid product, string type) => string.Join("|",
            _model.GetProduct(product).Value.Model.Revision,
            _model.GetProductType(type) is { Success: true } found ? found.Value.Revision.ToString() : "none",
            _model.GetTypeSensors(type) is { Success: true } sensors ? sensors.Value.Revision.ToString() : "none",
            _model.GetTypeQueries(type) is { Success: true } queries ? queries.Value.Revision.ToString() : "none",
            _model.GetProductTypes().Count,
            _model.GetGlobalMasking().Revision,
            _model.GetFolderTenant(_folderId)?.ToString() ?? "default",
            _model.GetLogNames(false).Count);

        private void Admit(bool read, bool write)
        {
            _authorization.Setup(a => a.AuthorizeServerSettingsRead(It.IsAny<ClaimsPrincipal>()))
                .Returns(read ? ApiTokenAuthorization.Allowed : ApiTokenAuthorization.Forbidden);
            _authorization.Setup(a => a.AuthorizeServerSettingsWrite(It.IsAny<ClaimsPrincipal>()))
                .Returns(write ? ApiTokenAuthorization.Allowed : ApiTokenAuthorization.Forbidden);
        }

        private ProductLogsAdministrationService Service(ProductLogsService model = null, HostLogConfigurationService hosts = null,
            HSMServer.Core.LogSensors.LogSensorDryRun dryRun = null, HSMServer.Core.LogSensors.LogSensorScheduler scheduler = null,
            LogStoreOptions storeOptions = null, ILogQueryAddresses addresses = null, HSMServer.Core.ProductLogs.Preview.LogPreviewStoreReader previewReader = null,
            TimeSpan? previewDeadline = null, LogStoreUsage usage = null, LogStoreDeletions deletions = null)
        {
            var store = new UnconfiguredLogStore();

            return new ProductLogsAdministrationService(model ?? _model, _storeNames, store, store, _folders.Object, _authorization.Object, _users.Object,
                hosts ?? _hosts, dryRun, scheduler, storeOptions, addresses, previewReader, previewDeadline, usage, deletions);
        }

        private ProductLogsApiController Controller(ProductLogsService model = null, HostLogConfigurationService hosts = null,
            HSMServer.Core.LogSensors.LogSensorDryRun dryRun = null, HSMServer.Core.LogSensors.LogSensorScheduler scheduler = null,
            LogStoreOptions storeOptions = null, ILogQueryAddresses addresses = null, HSMServer.Core.ProductLogs.Preview.LogPreviewStoreReader previewReader = null,
            TimeSpan? previewDeadline = null, LogStoreUsage usage = null, LogStoreDeletions deletions = null) =>
            new(Service(model, hosts, dryRun, scheduler, storeOptions, addresses, previewReader, previewDeadline, usage, deletions))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _caller } },
            };

        private static LogSavedQueryDto SavedQuery(string name, string query = "level:error | stats count()") => new() { Name = name, Query = query };

        private static LogSensorDefinitionDto CountSensor(string name, string filter = "level:error") => new()
        {
            Name = name,
            Filter = filter,
            Stat = "count",
            PeriodMinutes = 5,
        };

        // A dry run over a store whose query endpoint answers every query with the given status.
        private static HSMServer.Core.LogSensors.LogSensorDryRun DryRun(LogStoreCallStatus status, List<string> queries = null)
        {
            var client = new Mock<ILogStoreClient>();
            client.Setup(c => c.QueryAsync(It.IsAny<LogStoreTarget>(), It.IsAny<string>(), It.IsAny<LogStoreScope>(), It.IsAny<int>(),
                                           It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .Callback<LogStoreTarget, string, LogStoreScope, int, TimeSpan, CancellationToken>((_, query, _, _, _, _) => queries?.Add(query))
                  .ReturnsAsync(status == LogStoreCallStatus.Ok
                      ? LogStoreResult<LogStoreRows>.Ok(new LogStoreRows([], false))
                      : LogStoreResult<LogStoreRows>.Fail(status, "cannot parse `query` arg: unexpected token"));

            return new HSMServer.Core.LogSensors.LogSensorDryRun(BundledOptions(), client.Object);
        }

        private static IHttpContextAccessor HttpOf(ClaimsPrincipal caller) =>
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = caller } };

        private Task<ProductModel> AddProductAsync() => _valuesCache.AddProductAsync($"product_{Guid.NewGuid():N}", Guid.Empty);

        private static string UniqueType() => $"type-{Guid.NewGuid():N}"[..20];

        private static int StatusOf(IActionResult result) =>
            result switch
            {
                ObjectResult objectResult => objectResult.StatusCode ?? 200,
                StatusCodeResult codeResult => codeResult.StatusCode,
                _ => throw new InvalidOperationException($"unexpected result type {result.GetType().Name}"),
            };

        private static object BodyOf(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).Value;

        private static ManagementApiErrorDto ErrorOf(IActionResult result) => Assert.IsType<ManagementApiErrorDto>(BodyOf(result));


        private static HSMServer.Core.LogStore.LogStoreOptions BundledOptions()
        {
            HSMServer.Core.LogStore.LogStoreTarget At(string name) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                AccountId = 0,
                ProjectId = 0,
                StreamFields = HSMServer.Core.LogStore.LogStoreOptions.BundledStreamFields,
                NameField = HSMServer.Core.LogStore.LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };

            return new() { Mode = HSMServer.Core.LogStore.LogStoreMode.Bundled, Targets = [At("short"), At("long")] };
        }

        // Two classes in two tenants, with the write logins, retention and disk caps the settings give them.
        private static HSMServer.Core.LogStore.LogStoreOptions BundledStoreOptions()
        {
            HSMServer.Core.LogStore.LogStoreTarget At(string name, uint account, uint project, int days, string maxDisk) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                Write = HSMServer.ServerConfiguration.LogStoreConfig.BundledWriteLogin(name, account, project),
                AccountId = account,
                ProjectId = project,
                StreamFields = HSMServer.Core.LogStore.LogStoreOptions.BundledStreamFields,
                NameField = HSMServer.Core.LogStore.LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
                Retention = TimeSpan.FromDays(days),
                MaxDisk = maxDisk,
            };

            return new()
            {
                Mode = HSMServer.Core.LogStore.LogStoreMode.Bundled,
                Targets = [At("short", 0, 0, 60, "50GiB"), At("short", 7, 3, 60, "50GiB"), At("long", 0, 0, 365, "20GiB"), At("long", 7, 3, 365, "20GiB")],
            };
        }

        private static LogStoreOptions ExistingOptions()
        {
            LogStoreTarget At(uint account, uint project, string[] streamFields, LogStoreLogin write) => new()
            {
                ClassName = "short",
                WriteUri = new Uri("https://write.logs.example.com/vl"),
                Write = write,
                AccountId = account,
                ProjectId = project,
                StreamFields = streamFields,
                NameField = "service",
                ReadUri = new Uri("https://read.logs.example.com"),
                Read = new LogStoreLogin("hsm-reader", "short-read"),
                QueryUri = new Uri("https://query.logs.example.com"),
                UiUri = new Uri("https://ui.logs.example.com"),
                IsBundled = false,
            };

            return new()
            {
                Mode = LogStoreMode.Existing,
                Targets =
                [
                    At(0, 0, ["service", "host"], new LogStoreLogin("hsm-writer", "short-write")),
                    At(7, 2, ["app"], new LogStoreLogin("writer-7", "short-write-7-2")),
                ],
            };
        }

        private sealed class NoSecrets : HSMServer.Core.LogStore.ILogStoreSecrets
        {
            public bool TryRead(string name, out string value)
            {
                value = null;
                return false;
            }
        }

        // The store's HTTP answers: a JSON body per request path.
        private sealed class StoreHandler(Func<System.Net.Http.HttpRequestMessage, string> answer) : System.Net.Http.HttpMessageHandler
        {
            public ConcurrentQueue<string> Paths { get; } = new();

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken token)
            {
                Paths.Enqueue(request.RequestUri.AbsolutePath);

                return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(answer(request)),
                });
            }
        }

        private sealed class FakeStore(LogTenant tenant, params (string Name, long Lines)[] values) : ILogStoreNameSource
        {
            public bool Broken { get; init; }

            public bool IsConfigured => true;

            public IReadOnlyList<LogTenant> Tenants => Broken ? throw new InvalidOperationException("the store settings are broken") : [tenant];

            public Task<IReadOnlyList<StoreNameValue>> GetNameValuesAsync(LogTenant asked, TimeSpan window, CancellationToken token) =>
                Task.FromResult<IReadOnlyList<StoreNameValue>>(asked == tenant ? [.. values.Select(v => new StoreNameValue(v.Name, v.Lines))] : []);
        }
    }
}
