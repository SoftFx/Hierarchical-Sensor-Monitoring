using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using HSMDatabase.AccessManager;
using HSMDatabase.DatabaseWorkCore;
using HSMDatabase.Settings;
using HSMServer.Authentication;
using HSMServer.BackgroundServices;
using HSMServer.ConcurrentStorage;
using HSMServer.Core.Cache;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Journal;
using HSMServer.Core.TreeStateSnapshot;
using HSMServer.Dashboards;
using HSMServer.Filters;
using HSMServer.Folders;
using HSMServer.Middleware;
using HSMServer.Middleware.Telemetry;
using HSMServer.SensorApi;
using HSMServer.SensorApi.Sessions;
using HSMServer.Migrations;
using HSMServer.Model.ManagementApi.AccessKeys;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.AlertSchedules;
using HSMServer.Model.ManagementApi.AlertTemplates;
using HSMServer.Model.ManagementApi.Chats;
using HSMServer.Model.ManagementApi.Folders;
using HSMServer.Model.ManagementApi.SensorTree;
using HSMServer.Model.ManagementApi.TelegramBot;
using HSMServer.Model.TreeViewModel;
using HSMServer.Mcp;
using HSMServer.Notifications;
using HSMServer.Notifications.Chats;
using HSMServer.ServerConfiguration;
using HSMServer.Core.Schedule;


namespace HSMServer.ServiceExtensions
{

    public static class ApplicationServiceExtensions
    {
        private static readonly HashSet<Type> _asyncStorageTypes = [];


        // The feed sensors of table sensors (#1847): values the server derives itself for sensors of a user's product,
        // through the cache without an access key, given only to the server's own service, never to a controller. The
        // adapter is not disposable, so the container disposes the cache once (under ITreeValuesCache).
        public static IServiceCollection AddTableFeedSensors(this IServiceCollection services) =>
            services.AddSingleton<HSMServer.Core.Cache.IServerSensorValues>(provider => new HSMServer.Core.Cache.ServerSensorValues(provider.GetRequiredService<ITreeValuesCache>()))
                    .AddHostedService<BackgroundServices.TableFeedSensorsService>();

        // Product logs (#2037): the log model, the surface that administers it, and the hourly listing of the store's
        // names. The store is the configured one (#2036, AddLogStore registers its options and read client) when the
        // LogStore section turns logs on; otherwise the unconfigured one: the shared tenant 0:0, no storage classes,
        // nothing listed. The listing service holds the model, so the model loads (and claims its reserved names in the
        // cache) when the server starts.
        public static IServiceCollection AddProductLogs(this IServiceCollection services) =>
            services.AddSingleton<HSMServer.Core.ProductLogs.UnconfiguredLogStore>()
                    .AddSingleton(provider => new HSMServer.Core.LogStore.ConfiguredLogStore(
                        provider.GetRequiredService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetRequiredService<HSMServer.Core.LogStore.ILogStoreClient>()))
                    .AddSingleton(ProductLogsStore<HSMServer.Core.ProductLogs.ILogStoreSettings>)
                    .AddSingleton(ProductLogsStore<HSMServer.Core.ProductLogs.ILogStoreNameSource>)
                    .AddSingleton(provider => new HSMServer.Core.ProductLogs.ProductLogsService(
                        provider.GetRequiredService<IDatabaseCore>(), provider.GetRequiredService<ITreeValuesCache>(),
                        provider.GetRequiredService<IJournalService>(), provider.GetRequiredService<HSMServer.Core.ProductLogs.ILogStoreSettings>()))
                    // The names a reader reads through the read gate (#2039).
                    .AddSingleton<HSMServer.Core.ProductLogs.ILogReadableNames>(provider => provider.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>())
                    // The links to vmui on product and sensor pages (#2039); none unless the store is bundled.
                    .AddSingleton(provider => new HSMServer.LogStore.LogsUiLinks(
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>() ?? HSMServer.Core.LogStore.LogStoreOptions.Off,
                        provider.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>()))
                    // The host log configuration of the agents (#2038); AddLogStore registers the options and the secret folder.
                    .AddSingleton(HostLogConfiguration)
                    .AddSingleton<HSMServer.Model.ManagementApi.ProductLogs.ProductLogsStoreNames>()
                    // The store's check of a type's log-based sensors before they are saved (#2041); none without a store.
                    .AddSingleton(provider => new HSMServer.Core.LogSensors.LogSensorDryRun(
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetService<HSMServer.Core.LogStore.ILogStoreClient>()))
                    // The recent lines a rules preview reads from the store (#2043, D1); off without a store.
                    .AddSingleton(provider => new HSMServer.Core.ProductLogs.Preview.LogPreviewStoreReader(
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetService<HSMServer.Core.LogStore.ILogStoreClient>()))
                    // The Store tab's disk samples, lines per day and volumes (#2043, step 8.6); off without a store.
                    .AddSingleton(provider => new HSMServer.Core.LogStore.LogStoreUsage(
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetService<HSMServer.Core.LogStore.ILogStoreClient>()))
                    // Deletion by filter (#2043, step 8.7): its tokens and the deletions started since the server started.
                    .AddSingleton(provider => new HSMServer.Core.LogStore.LogStoreDeletions(
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetService<HSMServer.Core.LogStore.ILogStoreClient>(),
                        provider.GetService<HSMServer.Core.LogStore.ILogStoreDeleteClient>()))
                    .AddScoped<HSMServer.Model.ManagementApi.ProductLogs.ProductLogsAdministrationService>()
                    // The log catalog (#2042): every viewer of a product reads it. Without AddLogStore it sees no store.
                    .AddScoped(provider => new HSMServer.Model.ManagementApi.LogCatalog.LogCatalogReadService(
                        provider.GetRequiredService<ITreeValuesCache>(), provider.GetRequiredService<IApiTokenAuthorizationService>(),
                        provider.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>(),
                        provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>(), provider.GetService<HSMServer.Core.LogStore.ILogQueryAddresses>(),
                        provider.GetService<HSMServer.Core.LogStore.LogStreamInventory>()))
                    .AddHostedService<HSMServer.Model.ManagementApi.ProductLogs.ProductLogsStoreNamesService>();

        // The version key is kept in the secret folder while the store is on, so a restart does not change every version.
        private static HSMServer.Core.ProductLogs.Host.HostLogConfigurationService HostLogConfiguration(IServiceProvider provider)
        {
            var options = provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>() ?? HSMServer.Core.LogStore.LogStoreOptions.Off;
            var folder = new HSMServer.Core.LogStore.LogStoreSecretFolder(HSMServer.LogStore.LogStoreStartup.SecretsFolder);

            return new HSMServer.Core.ProductLogs.Host.HostLogConfigurationService(
                provider.GetRequiredService<HSMServer.Core.ProductLogs.ProductLogsService>(), provider.GetRequiredService<ITreeValuesCache>(), options,
                provider.GetService<HSMServer.Core.LogStore.ILogStoreSecrets>() ?? folder,
                versionKey: options.IsOn ? HSMServer.Core.ProductLogs.Host.HostLogConfigurationService.ReadOrCreateVersionKey(folder) : null);
        }

        // One instance serves both interfaces. Without AddLogStore (or with logs off) the store is the unconfigured one.
        private static T ProductLogsStore<T>(IServiceProvider provider) where T : class =>
            provider.GetService<HSMServer.Core.LogStore.LogStoreOptions>() is { IsOn: true }
                ? (T)(object)provider.GetRequiredService<HSMServer.Core.LogStore.ConfiguredLogStore>()
                : (T)(object)provider.GetRequiredService<HSMServer.Core.ProductLogs.UnconfiguredLogStore>();

        public static IServiceCollection AddApplicationServices(this IServiceCollection services, IServerConfig config)
        {
            services.AddSingleton(config);

            services.AddSingleton<IDatabaseCore, DatabaseCore>()
                    // The large file store's folder (#1883) is the one setting of the databases the configuration gives.
                    .AddSingleton<IDatabaseSettings>(_ => new DatabaseSettings { LargeFilesFolder = config.LargeFiles?.Folder ?? DatabaseSettings.DefaultLargeFilesFolder })
                    .AddSingleton<ChatMigrator>()
                    .AddSingleton<IAlertScheduleProvider, AlertScheduleProvider>()
                    .AddSingleton<ITreeStateSnapshot, TreeStateSnapshot>()
                    .AddSingleton<ITreeValuesCache, TreeValuesCache>()
                    .AddSingleton<IJournalService, JournalService>()
                    .AddSingleton<HSMServer.Core.Journal.JournalAppender>();

            // The put and read of table blocks (#1844), for the transport of step 3 (#1845). Constructed on first
            // resolve; its constructor opens nothing (the store opens on the first put or read, and the first put raises
            // the sequence floor), so a block store that cannot open costs table puts only.
            // The same instance owns the hourly merge (#1850), run by TableMergeService.
            services.AddSingleton(provider => new HSMServer.Core.TableSensors.TableBlockService(
                provider.GetRequiredService<IDatabaseCore>(), provider.GetRequiredService<ITreeValuesCache>(), config.TableSensors.ToOptions()));
            services.AddSingleton<HSMServer.Core.TableSensors.ITableBlockService>(provider => provider.GetRequiredService<HSMServer.Core.TableSensors.TableBlockService>());
            // The chart of a table sensor (#1847), read by the web UI; and the count of table reads running at once, shared
            // by the read route of the Sensor API and the web UI.
            services.AddSingleton<HSMServer.Core.TableSensors.ITableChartReader>(provider => provider.GetRequiredService<HSMServer.Core.TableSensors.TableBlockService>());
            services.AddSingleton(_ => new HSMServer.Core.TableSensors.TableReadGate(config.TableSensors.MaxConcurrentReads));

            services.AddTableFeedSensors();

            // Product logs (#2036): the store setting and its read client; nothing runs when no store is configured.
            HSMServer.LogStore.LogStoreStartup.AddLogStore(services, config);

            // The archive side of large files (#1885): archives, dump passwords, the download log and its routes.
            services.AddLargeFileArchives(config);
            // The uploads of large files (#1883), for the file connection of step 2 (#1884), and the store's pass
            // (LargeFileMaintenanceService). The constructor opens and creates nothing.
            var largeFileOptions = LargeFileOptionsFor(config);

            services.AddSingleton(provider => new HSMServer.Core.LargeFiles.LargeFileUploadService(
                provider.GetRequiredService<IDatabaseCore>(), provider.GetRequiredService<ITreeValuesCache>(), largeFileOptions));
            services.AddSingleton<HSMServer.Core.LargeFiles.ILargeFileUploads>(provider => provider.GetRequiredService<HSMServer.Core.LargeFiles.LargeFileUploadService>());

            // The store the file connection (#1884) uploads into; without it file connections answer 404.
            services.AddSingleton<SensorApi.Sessions.Files.IFileUploadStore>(provider => new SensorApi.Sessions.Files.LargeFileUploadStore(
                provider.GetRequiredService<HSMServer.Core.LargeFiles.ILargeFileUploads>(), largeFileOptions.MaxFileSizeBytes,
                TimeSpan.FromSeconds(largeFileOptions.LeaseTimeoutSeconds)));

            // The undo journal of change sets (#1570): durable LevelDB table
            // behind every REST/MCP configuration write, powering rollback.
            // Singleton like the cache and the presentation Journal it
            // mirrors; the recorder is the stateless hook helper the
            // administration services share.
            services.AddSingleton<HSMServer.Core.ChangeSets.IChangeSetJournal, HSMServer.Core.ChangeSets.ChangeSetJournal>()
                    .AddSingleton<HSMServer.Model.ManagementApi.ChangeSets.ChangeSetRecorder>();

            services.AddAsyncStorage<IUserManager, UserManager>()
                    .AddAsyncStorage<IFolderManager, FolderManager>()
                    .AddAsyncStorage<IChatsManager, ChatsManager>()
                    .AddAsyncStorage<IDashboardManager, DashboardManager>()
                    .AddAsyncStorage<IApiTokenManager, ApiTokenManager>();

            // Management-API authorization foundation (#1356 step 3): append-only
            // per-request security events and the owner-mirroring evaluator (#1384).
            services.AddSingleton<IApiTokenSecurityEventSink, ApiTokenSecurityEventSink>();
            services.AddSingleton<IApiTokenAuthorizationService, ApiTokenAuthorizationService>();

            // The shared sensor-tree read implementation (#1391): one instance of
            // search/visibility/mapping behind both the REST controllers and the
            // MCP tools. Scoped to match the per-request consumers (controllers
            // and tool classes) that inject it; stateless over singletons.
            services.AddScoped<SensorTreeReadService>();

            // The shared alert read implementation (#1393) — same shape: behind
            // both the REST alert controllers and the MCP alert tools.
            services.AddScoped<AlertReadService>();

            // The shared access-key read implementation (#1787) — same shape:
            // behind both the REST access-keys controller and the MCP list
            // tool. The id source for the write surface (#1789) and the
            // "has the installed agent connected" signal.
            services.AddScoped<AccessKeysReadService>();

            // The shared access-key write engine (#1789): create/update/delete
            // rendered through the core's own key entries (the web page's
            // path), with the informational TreeCrud audit trail. Scoped for
            // the same reason as the read twin.
            services.AddScoped<AccessKeysAdministrationService>();

            // The one-time installer-download links (#1788): Singleton —
            // in-memory, cross-request (the RestoreService session-store
            // pattern: ConcurrentDictionary + timer sweep).
            services.AddSingleton<HSMServer.Model.Agent.AgentInstallerDownloadLinks>();

            // The agent-installer engine (#1788): admission + bundle build +
            // link issuance, shared by the REST controller and the MCP tool.
            services.AddScoped<HSMServer.Model.ManagementApi.AgentInstaller.AgentInstallerAdministrationService>();

            // The shared chat read implementation — same shape as the two above:
            // behind both the REST chat controller and the MCP chat tools. The
            // id source the alert/template write endpoints validate
            // destination.chats against.
            services.AddScoped<ChatsReadService>();

            // The chat write engine (#1825): behind the web controller's chat
            // flows and the management surface's write service (#1829).
            services.AddScoped<ChatAdministrationService>();

            // The chat write surface (#1829): create, update and delete behind
            // the REST actions and the MCP tools, on the engine above. Its
            // delete preview reads the usage count through IChatSensorUsageCalculator
            // (the calculator itself is registered with the singletons below).
            services.AddScoped<ChatWriteService>();

            // The chat verification surface (#1826): the result-carrying test
            // message and the Telegram invitation issuer, behind both the REST
            // actions and the MCP tools. The delivery half adapts the concrete
            // channels of NotificationsCenter (their types are sealed) and is
            // registered under the seam it is consumed through — the service
            // asks for the interface, so a concrete-only registration leaves
            // every chat API action and MCP chat tool unresolvable.
            services.AddScoped<IChatDelivery, NotificationsCenterChatDelivery>();
            services.AddScoped<ChatVerificationService>();

            // The chat setup guide (#1831): the steps of one channel as an orchestrator reads
            // them, from the source the web help modals print from — behind the REST action and
            // the MCP tool of the chats surface.
            services.AddScoped<ChatSetupGuideService>();

            // The bot-credential surface (#1830): the first server-settings surface of the
            // area, behind the REST controller and the MCP tools. Its Telegram side is the
            // running bot behind NotificationsCenter (a sealed concrete type), reached
            // through the ITelegramBotRuntime seam — the service asks for the interface, so
            // the adapter must be registered under it (the IChatDelivery lesson above).
            services.AddScoped<TelegramBotAdministrationService>();
            services.AddScoped<ITelegramBotRuntime, NotificationsCenterTelegramBotRuntime>();

            services.AddProductLogs();

            // The shared folder read implementation — same shape: behind both
            // the REST folder controller and the MCP folder tools. The
            // folderId source of alert-template writes (the access-grouping
            // Folder entity, not the tree's nested products).
            services.AddScoped<FoldersReadService>();

            // The Downloads page (#1550): products + staged agent/probe state for the admin menu entry.
            services.AddScoped<HSMServer.Model.Agent.IDownloadsPageService, HSMServer.Model.Agent.DownloadsPageService>();

            // The schedule write engine — the schedules' twin of
            // PolicyAdministrationService: transport-agnostic write decisions
            // behind the REST controller and the MCP write tools. Scoped like
            // its readers: the one gate it owns (the name-uniqueness
            // check-then-save pair) is STATIC, so it serializes correctly
            // across scoped instances (schedule writes have no full-list
            // merge to serialize otherwise).
            services.AddScoped<AlertScheduleAdministrationService>();

            // The template write engine — extracted verbatim from
            // AlertTemplatesApiController (#1393 precedent) so the REST
            // controller and the MCP write tools share one decision. Scoped
            // like its reader twin AlertReadService: stateless over
            // singletons.
            services.AddScoped<AlertTemplateAdministrationService>();

            // The alert-administration write engine (#1500): item-level policy
            // CRUD merged into atomic full-list node updates. SINGLETON, unlike
            // its scoped readers: the service OWNS the per-node write gates
            // (#1501 round-1), which serialize concurrent API writes only if
            // every request shares ONE instance — a Scoped registration would
            // hand two concurrent writes to one sensor two separate (empty)
            // gate maps and the second full-list merge would silently drop the
            // first write's policy (#1501 round-3, F1). Singleton-safe: every
            // constructor dependency is itself a singleton and the gate
            // registry is the only state (lock-protected).
            services.AddSingleton<PolicyAdministrationService>();

            // What the self-monitoring of large files (#1886) asks the archive side, resolved at each sample: the builder
            // reports to the collector wrapper, so the wrapper must not build it.
            services.AddSingleton(provider => new LargeFileArchiveSide(provider));

            // The file values of a File sensor for its page (#1886); stateless over the cache.
            // Scoped: it reads the download step's description (LargeFileDownloadService is scoped).
            services.AddScoped<HSMServer.Model.FileSensors.ILargeFilePageSource, HSMServer.Model.FileSensors.LargeFilePageSource>();
            services.AddScoped<HSMServer.Model.FileSensors.FileSensorPageService>();

            // The alert variables of File sensors (#1886): the link to the sensor page and whether a secure large file waits
            // for its product's dump password (#1885). Resolved at the call: the password service needs the tree.
            services.AddSingleton<HSMServer.Core.Model.Policies.IFileAlertContext>(provider =>
                new HSMServer.Model.FileSensors.ServerFileAlertContext(config, (productId, fileId) =>
                    HSMServer.Model.FileSensors.ServerFileAlertContext.WaitsForPassword(
                        provider.GetRequiredService<IDatabaseCore>().LargeFiles,
                        provider.GetRequiredService<HSMServer.Core.LargeFiles.DumpPasswords.IDumpPasswordService>(), productId, fileId)));

            // The undo-journal read/rollback engine (#1570): list/get with
            // caller-sight filtering and the rollback replay. Scoped like its
            // readers; every stateful collaborator it touches (the journal,
            // the recorder, the policy write gates) is singleton.
            services.AddScoped<HSMServer.Model.ManagementApi.ChangeSets.IChangeSetAdministrationService, HSMServer.Model.ManagementApi.ChangeSets.ChangeSetAdministrationService>();
            services.AddScoped<HSMServer.Model.ManagementApi.Journal.JournalAdministrationService>();

            // The sensor-mute write engine (#1569): mute/unmute rendered
            // through the core's own UpdateMutedSensorStateAsync entry (the
            // web modal's path). Scoped like the schedule/template write
            // engines: stateless over singletons — a single-field update with
            // no read-merge-write window needs no per-node gate.
            services.AddScoped<SensorMuteAdministrationService>();

            // The product-creation write engine (#1786): create rendered through
            // the core's own AddProductAsync entry (the web UI's add-product
            // path — default access key and TreeCrud journal record included).
            // Scoped for the same reason as the mute engine: a boundary-less
            // write with no read-merge-write window.
            services.AddScoped<ProductAdministrationService>();

            // The sensor-deletion write engine (#1637): delete rendered through
            // the core's own RemoveSensorAsync entry (the web UI's remove-node
            // path). Scoped for the same reason as the mute engine — no
            // read-merge-write window, nothing to gate.
            services.AddScoped<SensorDeletionAdministrationService>();

            // The sensor-move write engine (#1721): moves rendered through the
            // core's own MoveSensorAsync entry (ADR-0018); stateless, scoped.
            services.AddScoped<SensorMoveAdministrationService>();

            // The MCP read-only adapter over the management API (#1391): server
            // and tool wiring in one testable place (HsmMcpServiceCollectionExtensions);
            // the endpoint mapping and its policy guards live with the
            // pipeline configuration in this file and Program.cs.
            services.AddHsmMcpServer();

            // Retention + abuse bounds (#1356, prerequisite of the step-4 management
            // endpoints): bounded cleanup of dead token rows/orphans/security events and
            // the per-source budget for failed-authentication events.
            services.AddSingleton(config.ApiTokens);
            services.AddSingleton<ApiTokenInvalidAttemptLimiter>();
            services.AddSingleton<ApiTokenRetentionCleaner>();

            services.AddSingleton<DataCollectorWrapper>()
                    // The token-usage sensors registry lives inside the wrapper
                    // (one collector); only the GATE interface is published to
                    // DI — the monitoring middleware depends on it (Enabled
                    // lives only there — the raw registry has no gate to
                    // expose, so tests mock the surface, not a booted
                    // collector), and the adapter takes the raw registry
                    // through its factory, so the add-surface interface is
                    // never resolved: registering it would publish the GATED
                    // object under the un-gated type and undo the compile-time
                    // routing the split exists for (#1402, #1403 review).
                    .AddSingleton<MonitoringGate>(sp => new MonitoringGate(
                        sp.GetRequiredService<IOptionsMonitor<MonitoringOptions>>(),
                        sp.GetRequiredService<DataCollectorWrapper>().ApiTokenUsageSensors))
                    .AddSingleton<IApiTokenUsageGate>(sp => sp.GetRequiredService<MonitoringGate>())
                    .AddSingleton<TreeViewModel>()
                    .AddSingleton<UserTreeAccess>()
                    .AddSingleton<ISensorApiTelemetry, SensorApiTelemetry>()
                    .AddSingleton<TelemetryCollector>()
                    // The table schema of a registration is checked against the configured limits (#1845).
                    // A module's log folder report (#2118) goes to the product logs.
                    .AddSingleton(provider => new SensorIngestionService(provider.GetRequiredService<ITreeValuesCache>(),
                        provider.GetRequiredService<ISensorApiTelemetry>(), config.TableSensors.ToOptions().Limits,
                        provider.GetService<HSMServer.Core.ProductLogs.ProductLogsService>()))
                    .AddSingleton<AgentDirectives>()
                    .AddSingleton<TableReadService>()
                    .AddSingleton<HSMServer.TablePages.TablePageService>()
                    .AddSingleton<CollectorSessionRegistry>()
                    .AddSingleton<CollectorSessionHandler>()
                    // The clock of the session's silence limit, replaceable in tests.
                    .AddSingleton(TimeProvider.System)
                    .AddSingleton<BackupDatabaseService>()
                    .AddSingleton<NotificationsCenter>()
                    .AddSingleton<ChatSensorUsageCalculator>();

            // The same calculator under the seam the chat delete preview reads it
            // through (#1829) — one instance, two registrations.
            services.AddSingleton<IChatSensorUsageCalculator>(sp => sp.GetRequiredService<ChatSensorUsageCalculator>());

            services.AddHttpClient<SlackNotificationChannel>();
            services.AddHttpClient<MattermostNotificationChannel>();

            services.AddSingleton<HSMServer.Core.Restore.IRestoreService, HSMServer.Core.Restore.RestoreService>();

            services.AddHostedService<TreeSnapshotService>()
                    .AddHostedService<ClearDatabaseService>()
                    //                .AddHostedService<MonitoringBackgroundService>()
                    .AddHostedService<DataCollectorService>()
                    .AddHostedService<NotificationsBackgroundService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.RestoreTempCleanupService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.ApiTokenRetentionService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.HistoryCompactionService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.HistorySealingService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.TableMergeService>()
                    .AddHostedService<BackgroundServices.DatabaseServices.LargeFileMaintenanceService>()
                    .AddHostedService(provider => provider.GetService<BackupDatabaseService>());

            services.AddSwaggerGen(o =>
            {
                o.UseInlineDefinitionsForEnums();
                o.OperationFilter<DataRequestHeaderSwaggerFilter>();
                o.OperationFilter<ManagementApiSecuritySwaggerFilter>();
                o.OperationFilter<DryRunHeaderSwaggerFilter>();
                o.SchemaFilter<SensorValueUnionSchemaFilter>();
                o.SchemaFilter<ManagementApiErrorDetailsSchemaFilter>();
                o.SwaggerDoc(ServerConfig.Version, new OpenApiInfo
                {
                    Version = ServerConfig.Version,
                    Title = ServerConfig.Name,
                    // The self-describing entry point for /api/v1 clients (#1353): an
                    // agent that reads only this document can authenticate and work
                    // through the management area.
                    Description =
                        "HSM server API. The /api/v1 management area serves non-interactive clients " +
                        "(AI agents, scripts): every operation requires the HsmApiToken bearer credential " +
                        "(see the HsmApiToken security scheme), and every error response — 400/401/403/404/409/500 — " +
                        "carries the uniform JSON body {\"error\": <machine-readable code>, \"message\": <human summary>, " +
                        "\"details\": <field-keyed messages on 400s, traceId on 500s, resource pointers (templateId) on create 409s, else null>}. " +
                        "All surfaces are served on the server's single HTTPS port.",
                });

                o.AddSecurityDefinition(ManagementApiSecuritySwaggerFilter.SchemeName, new OpenApiSecurityScheme
                {
                    Type = SecuritySchemeType.Http,
                    Scheme = "bearer",
                    BearerFormat = "hsm_pat_v1_<token id>.<secret>",
                    Description =
                        "Personal API token of the management API. The full credential is minted by the server " +
                        "and disclosed to its owner exactly once; provisioning is an operator action (a self-service " +
                        "issuance flow is a follow-up). Send it verbatim as the Authorization header value: " +
                        "'Authorization: Bearer hsm_pat_v1_...'. A token acts with the intersection of its own grants " +
                        "and its owner's current rights; missing, revoked or malformed credentials all answer the same " +
                        "generic 401.",
                });

                o.MapType<TimeSpan>(() => new OpenApiSchema
                {
                    Type = "string",
                    Example = new OpenApiString("00.00:00:00")
                });

                o.MapType<Version>(() => new OpenApiSchema
                {
                    Type = "string",
                    Example = new OpenApiString("0.0.0.0")
                });

                var xmlPath = Path.Combine(Environment.CurrentDirectory, "HSMSwaggerComments.xml");
                o.IncludeXmlComments(xmlPath, true);

                o.TagActionsBy(api =>
                {
                    if (api.GroupName != null)
                        return [api.GroupName];

                    if (api.ActionDescriptor is ControllerActionDescriptor controllerActionDescriptor)
                        return [controllerActionDescriptor.ControllerName];

                    throw new InvalidOperationException("Unable to determine tag for endpoint.");
                });

                o.DocInclusionPredicate((name, api) => true); //for controllers groupping
            });

            return services;
        }

        // The MVC registration in one place (#1675 review): the global action
        // filter that fails a malformed X-HSM-Dry-Run header closed with 400
        // belongs to the real pipeline, so the registration is a named method a
        // test can pin, not an anonymous lambda in Program.cs.
        public static IServiceCollection AddHsmMvc(this IServiceCollection services)
        {
            services.AddMvc(options => options.Filters.Add<DryRunHeaderFilter>())
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals;
                });

            return services;
        }

        public static ConfigureWebHostBuilder ConfigureWebHost(this ConfigureWebHostBuilder webHostBuilder, ServerConfig config)
        {
            webHostBuilder.ConfigureKestrel(options =>
            {
                var kestrelListenAction = KestrelListenOptions(config.ServerCertificate);

                // The single HTTPS listener (#1590): the Web UI and the Sensor API share one
                // routing table, so one port serves both. Kestrel binds it only after the
                // database has loaded (InitStorages runs before app.Run), which the container
                // healthcheck relies on.
                options.Listen(IPAddress.Any, config.Kestrel.Port, kestrelListenAction);

                options.Limits.MaxRequestBodySize = 52428800; // Set up to ~50MB
                options.Limits.MinRequestBodyDataRate = null; //???
                options.Limits.MinResponseDataRate = null; // ???
                options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(1);
            });
            return webHostBuilder;
        }

        public static IApplicationBuilder ConfigureMiddleware(this IApplicationBuilder applicationBuilder, bool isDevelopment, ForwardedHeadersOptions forwardedHeaders)
        {
            // Behind the bundled Caddy (#1427): restore the client address first, so token
            // audit, the invalid-attempt limiter and key telemetry see the client, not the proxy.
            // ConnectionPeerMiddleware first: it records the connection's own peer, which UseForwardedHeaders replaces,
            // and whether it is a trusted proxy of the same options (the large file hand-over reads it).
            if (forwardedHeaders is not null)
            {
                applicationBuilder.UseMiddleware<ConnectionPeerMiddleware>(forwardedHeaders);
                applicationBuilder.UseForwardedHeaders(forwardedHeaders);
            }

            if (isDevelopment)
                applicationBuilder.UseDeveloperExceptionPage();
            else
            {
                applicationBuilder.UseHsts();
                applicationBuilder.UseExceptionHandler("/Error");
            }

            // Between the global handler and the logging middleware (the inner one logs
            // first, then rethrows): /api paths answer their 500s with the uniform JSON
            // error contract instead of the Razor /Error page (#1353) — never HTML on
            // /api. Everything else rethrows untouched for the global handler.
            applicationBuilder.UseMiddleware<ApiExceptionJsonMiddleware>();

            applicationBuilder.UseMiddleware<LoggingExceptionMiddleware>();

            applicationBuilder.UseHttpsRedirection();

            applicationBuilder.UseStaticFiles();

            applicationBuilder.UseRouting();

            // Management-area isolation (#1356 step 3), before authentication: the area
            // guard allow-lists /api/v1 per endpoint (marker + policy) before any
            // controller runs, and the bearer guard keeps an hsm_pat_ credential
            // off every legacy route with a plain non-redirecting 401. Since the single
            // listener (#1590) there is no port dimension left to guard on: the auth rules
            // alone carry the isolation.
            applicationBuilder.UseMiddleware<ManagementApiGuardMiddleware>();
            applicationBuilder.UseMiddleware<LegacyBearerGuardMiddleware>();

            // The MCP endpoint's fail-closed rule (#1391, #1392): a matched endpoint
            // under /mcp must require the management policy and never be anonymous —
            // placed with the other guards, BEFORE authentication, so a violation
            // answers with the uniform 404 and never a 401 that confirms the endpoint.
            applicationBuilder.UseMiddleware<McpEndpointGuardMiddleware>();

            applicationBuilder.UseAuthentication();

            // Token-usage monitoring (#1402), between authentication and
            // authorization on purpose: a rejected request never reaches
            // middleware registered after the authorization one, and the 401s
            // ARE the auth-failure signal it counts.
            applicationBuilder.UseMiddleware<ApiTokenUsageMiddleware>();

            applicationBuilder.UseAuthorization();

            // Collector sessions (#1664): GET /api/sensors/session upgrades to a WebSocket.
            // Before TelemetryMiddleware, which has to tell an upgrade from an HTTP request.
            // Keep-alive and the subprotocol are set per session when the upgrade is accepted.
            applicationBuilder.UseWebSockets();

            applicationBuilder.UseMiddleware<TelemetryMiddleware>();
            applicationBuilder.UseMiddleware<UserProcessorMiddleware>();


            applicationBuilder.UseSwagger();
            applicationBuilder.UseSwaggerUI(c =>
            {
                c.RoutePrefix = "api/swagger";
                c.SwaggerEndpoint($"/swagger/{ServerConfig.Version}/swagger.json", "HSM server api");
            });

            return applicationBuilder;
        }

        public static async Task InitStorages(this IServiceProvider services)
        {
            // Before the tree loads: every File policy reads it, whatever creates the policy.
            HSMServer.Core.Model.Policies.FileAlertContext.Use(services.GetRequiredService<HSMServer.Core.Model.Policies.IFileAlertContext>());

            services.GetRequiredService<ChatMigrator>().Migrate(services.GetRequiredService<IDatabaseCore>());

            foreach (var type in _asyncStorageTypes)
                if (services.GetService(type) is IAsyncStorage storage)
                    await storage.Initialize();
        }

        private static Action<ListenOptions> KestrelListenOptions(ServerCertificateConfig config) =>
            options =>
            {
                options.Protocols = HttpProtocols.Http1AndHttp2;
                options.UseHttps(portOptions =>
                {
                    portOptions.SslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12;
                    portOptions.ServerCertificate = config.Certificate;
                });
            };

        private static IServiceCollection AddAsyncStorage<TService, TImplementation>(this IServiceCollection services)
            where TService : class
            where TImplementation : class, TService
        {
            _asyncStorageTypes.Add(typeof(TService));

            return services.AddSingleton<TService, TImplementation>();
        }
    
        // The options of the large file store, with a lease at least as long as the collector sessions' silence limit
        // (#1884), which is a frame's deadline. A frame that began under a live lease may outlast it and still arrive
        // within its deadline after the store gave the upload to another connection; a lease never shorter than that
        // deadline keeps the frames in flight to at most twice LargeFiles.MaxUploadsInProgress. A shorter setting is
        // raised, and the log says so.
        internal static HSMServer.Core.LargeFiles.LargeFileOptions LargeFileOptionsFor(IServerConfig config)
        {
            var options = (config.LargeFiles ?? new LargeFilesConfig()).ToOptions();
            var silenceSeconds = (int)Math.Ceiling((config.CollectorSessions ?? new CollectorSessionsConfig()).SilenceLimit.TotalSeconds);

            if (options.LeaseTimeoutSeconds >= silenceSeconds)
                return options;

            NLog.LogManager.GetLogger("LargeFiles").Warn($"LargeFiles.LeaseTimeoutSeconds = {options.LeaseTimeoutSeconds} is shorter than the collector sessions' silence limit " +
                                                        $"({silenceSeconds} s, three heartbeats): the lease is raised to {silenceSeconds} s, a frame's deadline, so the file frames in flight stay at most twice LargeFiles.MaxUploadsInProgress " +
                                                        "(a frame that began under a live lease may still outlast it).");

            return options with { LeaseTimeoutSeconds = silenceSeconds };
        }
    }
}