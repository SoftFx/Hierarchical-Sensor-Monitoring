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
    public sealed class ProductLogsApiControllerTests : MonitoringCoreTestsBase<ProductLogsApiFixture>, IDisposable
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

            Assert.Empty(_records);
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
                        Application = "gateway*",
                        Steps =
                        [
                            new LogRuleStepDto { Kind = "parse", Parser = "json" },
                            new LogRuleStepDto { Kind = "convert", Field = "level", To = "lower" },
                        ],
                    },
                ],
                ClassRoutes = [new LogClassRouteDto { Application = "gateway*", Log = "audit", Class = "long" }],
                DefaultClass = "standard",
            });

            Assert.Equal(200, StatusOf(set));
            var type = Assert.IsType<LogProductTypeDto>(BodyOf(set));
            Assert.Equal("jsonKeys", Assert.Single(type.MaskingRules).Kind);
            Assert.Equal(["parse", "convert"], Assert.Single(type.ParsingRules).Steps.Select(s => s.Kind));
            Assert.Equal("json", type.ParsingRules[0].Steps[0].Parser);
            Assert.Equal("*", type.ParsingRules[0].Log);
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
                Sources = [new LogSourceDto { Kind = "folder", Path = "C:/logs", Application = "app" }, new LogSourceDto { Kind = "syslog" }],
            });

            Assert.Equal(422, StatusOf(result));
            Assert.Equal(["sources[1].kind"], ErrorOf(result).Details.Keys);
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

            using var provider = services.BuildServiceProvider();

            var settings = Assert.IsType<HSMServer.Core.LogStore.ConfiguredLogStore>(provider.GetRequiredService<ILogStoreSettings>());
            Assert.Same(settings, provider.GetRequiredService<ILogStoreNameSource>());
            Assert.True(provider.GetRequiredService<ILogStoreNameSource>().IsConfigured);
            Assert.Equal(["short", "long"], settings.StorageClasses);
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
            new(nameof(ProductLogsApiController.GetLogNames), false, c => c.GetLogNames()),
            new(nameof(ProductLogsApiController.GetStoreLogNames), false, c => c.GetStoreLogNames()),
            new(nameof(ProductLogsApiController.GetLogMaskingRules), false, c => c.GetLogMaskingRules()),
            new(nameof(ProductLogsApiController.GetLogProductTypes), false, c => c.GetLogProductTypes()),
            new(nameof(ProductLogsApiController.GetLogProductType), false, c => c.GetLogProductType(type)),
            new(nameof(ProductLogsApiController.GetFolderLogTenant), false, c => c.GetFolderLogTenant(_folderId)),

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
            new(nameof(ProductLogsApiController.SetFolderLogTenant), true, c => c.SetFolderLogTenant(_folderId, new SetFolderLogTenantRequestDto { Tenant = "3:7" })),
        ];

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

        private ProductLogsAdministrationService Service(ProductLogsService model = null, HostLogConfigurationService hosts = null)
        {
            var store = new UnconfiguredLogStore();

            return new ProductLogsAdministrationService(model ?? _model, _storeNames, store, store, _folders.Object, _authorization.Object, _users.Object,
                hosts ?? _hosts);
        }

        private ProductLogsApiController Controller(ProductLogsService model = null, HostLogConfigurationService hosts = null) =>
            new(Service(model, hosts)) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = _caller } } };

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
