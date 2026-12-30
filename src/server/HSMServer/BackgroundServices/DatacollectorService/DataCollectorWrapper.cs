using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using HSMCommon.Constants;
using HSMDataCollector.Core;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Authentication;
using HSMServer.ApiObjectsConverters;
using HSMServer.Core.Cache;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Requests;
using HSMServer.Extensions;
using HSMServer.ServerConfiguration;
using Microsoft.Extensions.Options;
using HSMServer.Notifications;
using HSMServer.SensorApi.Sessions;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects.SensorRequests;


namespace HSMServer.BackgroundServices
{
    public sealed class DataCollectorWrapper : IDataSender, IDisposable
    {
        private const string SelfCollectorName = "Self monitoring";
        internal const string OpenSessionsSensorName = "Open sessions";
        public const string SelfMonitoringProductName = CommonConstants.SelfMonitoringProductName;

        private readonly IDataCollector _collector;

        private readonly ITreeValuesCache _cache;

        // For the token-usage eviction sweep (#1403 review).
        private readonly IApiTokenManager _apiTokens;

        // The owner-existence half of the sweep's composed liveness
        // predicate (#1403 review).
        private readonly IUserManager _users;

        private readonly ProductModel _productModel;

        private readonly NotificationsCenter _notificationsCenter;

        // Collector sessions open right now (#1664). Sampled with the other statistics.
        private readonly CollectorSessionRegistry _sessions;
        private readonly IInstantValueSensor<int> _openSessions;

        private readonly Guid _key;
        private readonly Logger _logger;

        private DateTime? _lastUpdateDbSize = null;

        internal readonly TimeSpan DbSizeUpdateInterval = TimeSpan.FromDays(1);

        internal DatabaseSensorsStatistics DbStatisticsSensors { get; }

        internal ClientStatisticsSensors WebRequestsSensors { get; }

        // Per-token usage monitoring of the management API (#1402): request
        // rate + duration per (owner login, token name) — the slot the usage
        // tree is keyed by (#2246) — REST and MCP.
        internal ApiTokenUsageSensors ApiTokenUsageSensors { get; }

        internal DatabaseSensorsSize DbSizeSensors { get; }

        // The sealing job of sensor history (#1804) and the sealed week store's counters.
        internal HistorySealingSensors HistorySealingSensors { get; }

        internal TableBlockSensors TableBlockSensors { get; }

        // The large file store (#1883) and the archive side (#1885): archive builds and the download log, with default alerts.
        internal LargeFileSensors LargeFileSensors { get; }

        // The failed and refused writes of every LevelDB database of the server (#1791).
        internal StoreWriteFaultSensors StoreWriteFaultSensors { get; }

        // The log store of product logs (#2038), sampled by LogStoreSensorsService while a store is configured.
        internal LogStoreSensors LogStoreSensors { get; }

        // The sensors from logs (#2041): their lag, failed queries and lost values, posted by LogSensorsService after each tick.
        internal LogSensorsSelfSensors LogSensorsSelfSensors { get; }

        private readonly IDatabaseCore _database;

        internal BackupSensors BackupSensors { get; }

        internal TreeValueChacheStatistics TreeValueCacheStatistics { get; } 

        internal TelegramBotStatistics TelegramBotStatistics { get; }

        internal SlackChannelStatistics SlackChannelStatistics { get; }

        internal MattermostChannelStatistics MattermostChannelStatistics { get; }


        public DataCollectorWrapper(ITreeValuesCache cache, IDatabaseCore db, IServerConfig config, IOptionsMonitor<MonitoringOptions> optionsMonitor, NotificationsCenter notificationCenter, IApiTokenManager apiTokens, IUserManager users, CollectorSessionRegistry sessions,
            LargeFileArchiveSide largeFileArchiveSide = null)
        {
            _logger = LogManager.GetLogger(GetType().Name);

            _cache = cache;
            _apiTokens = apiTokens;
            _users = users;
            _key = GetSelfMonitoringKeyAsync(cache);

            _productModel = _cache.GetProductByName(SelfMonitoringProductName);

            _notificationsCenter = notificationCenter;
            _sessions = sessions;

            var productVersion = Assembly.GetEntryAssembly()?.GetName().GetVersion();

            var options = new CollectorOptions
            {
                AccessKey = _key.ToString(),
                ClientName = SelfCollectorName,
                DataSender = this,
                PackageCollectPeriod = TimeSpan.FromSeconds(5)
            };


            _collector = new DataCollector(options).AddCustomLogger(new DataCollectorLoggerWrapper(_logger));

            if (OperatingSystem.IsWindows())
                _collector.Windows.AddAllDefaultSensors(productVersion);
            else
                _collector.Unix.AddAllDefaultSensors(productVersion);

            DbStatisticsSensors = new DatabaseSensorsStatistics(_collector, db, cache, config, optionsMonitor);
            DbSizeSensors = new DatabaseSensorsSize(_collector, db, config);
            _database = db;
            HistorySealingSensors = new HistorySealingSensors(_collector);
            TableBlockSensors = new TableBlockSensors(_collector, db.TableBlocks, db.TableBatches);
            LargeFileSensors = new LargeFileSensors(_collector, db.LargeFiles);
            StoreWriteFaultSensors = new StoreWriteFaultSensors(_collector);
            LogStoreSensors = new LogStoreSensors(_collector);
            LogSensorsSelfSensors = new LogSensorsSelfSensors(_collector);

            if (largeFileArchiveSide is not null)
                LargeFileSensors.UseArchiveSide(largeFileArchiveSide.FailedBuilds, largeFileArchiveSide.HasDumpPassword);
            WebRequestsSensors = new ClientStatisticsSensors(_collector, cache);
            _openSessions = _collector.CreateIntSensor($"Clients/{ClientStatisticsSensors.TotalGroup}/{OpenSessionsSensorName}", new InstantSensorOptions
            {
                Alerts = [],
                TTL = TimeSpan.MaxValue,
                EnableForGrafana = true,
                SensorUnit = HSMSensorDataObjects.SensorRequests.Unit.Count,
                Description = "Number of collector sessions (persistent WebSocket connections of collectors) open at the moment of the sample. " +
                              $"The server accepts at most {config.CollectorSessions?.MaxSessions ?? CollectorSessionsConfig.DefaultMaxSessions} (CollectorSessions.MaxSessions; 0 turns sessions off).",
            });
            ApiTokenUsageSensors = new ApiTokenUsageSensors(_collector);
            // The backup schedule is read once, like BackupDatabaseService's timer:
            // a period change takes effect for both on the next server start.
            BackupSensors = new BackupSensors(_collector, TimeSpan.FromHours(config.BackupDatabase.PeriodHours));
            TreeValueCacheStatistics = new TreeValueChacheStatistics(_collector);
            TelegramBotStatistics = new TelegramBotStatistics(_collector);
            SlackChannelStatistics = new SlackChannelStatistics(_collector);
            MattermostChannelStatistics = new MattermostChannelStatistics(_collector);

            _cache.RequestProcessed += OnRequestProcessed;
            _cache.ChangeAccessKeyEvent += OnAccessKeyChanged;


            _notificationsCenter.TelegramBot.MessageSended += OnMessageSended;
            _notificationsCenter.TelegramBot.ErrorHandled += OnErrorHandled;
            _notificationsCenter.TelegramBot.MessageSending += OnMesageSending;

            _notificationsCenter.SlackChannel.MessageSended += OnSlackMessageSended;
            _notificationsCenter.SlackChannel.ErrorHandled += OnSlackErrorHandled;
            _notificationsCenter.SlackChannel.MessageSending += OnSlackMessageSending;

            _notificationsCenter.MattermostChannel.MessageSended += OnMattermostMessageSended;
            _notificationsCenter.MattermostChannel.ErrorHandled += OnMattermostErrorHandled;
            _notificationsCenter.MattermostChannel.MessageSending += OnMattermostMessageSending;


        }

        private void OnRequestProcessed(string name, int queueSize, int milliseconds) => TreeValueCacheStatistics.AddRequestProcessed(name, queueSize, milliseconds);

        // A deleted key stops being counted at once (#2007): its nodes leave the registry here
        // instead of on the next statistics tick, so its sensors are not re-created in between
        // should they be removed from the tree. Only the nodes of that key are visited, and
        // they only move from one map to another: the deletion that raised the event is not
        // held up, whatever comes of it.
        private void OnAccessKeyChanged(AccessKeyModel key, ActionType action)
        {
            if (action == ActionType.Delete)
                WebRequestsSensors.RetireKey(key.ProductId, key.Id);
        }

        private void OnMessageSended(string chat, string message) => TelegramBotStatistics.RegisterMessageSended(chat, message);

        private void OnMesageSending() => TelegramBotStatistics.RegisterMessageSending();

        private void OnErrorHandled(string message) => TelegramBotStatistics.RegisterError(message);

        private void OnSlackMessageSended(string destination, string message) => SlackChannelStatistics.RegisterMessageSended(destination, message);

        private void OnSlackMessageSending() => SlackChannelStatistics.RegisterMessageSending();

        private void OnSlackErrorHandled(string message) => SlackChannelStatistics.RegisterError(message);

        private void OnMattermostMessageSended(string destination, string message) => MattermostChannelStatistics.RegisterMessageSended(destination, message);

        private void OnMattermostMessageSending() => MattermostChannelStatistics.RegisterMessageSending();

        private void OnMattermostErrorHandled(string message) => MattermostChannelStatistics.RegisterError(message);


        public void Dispose()
        {
            _cache.RequestProcessed -= OnRequestProcessed;
            _cache.ChangeAccessKeyEvent -= OnAccessKeyChanged;
            _notificationsCenter.TelegramBot.MessageSended -= OnMessageSended;
            _notificationsCenter.TelegramBot.ErrorHandled -= OnErrorHandled;
            _notificationsCenter.TelegramBot.MessageSending -= OnMesageSending;
            _notificationsCenter.SlackChannel.MessageSended -= OnSlackMessageSended;
            _notificationsCenter.SlackChannel.ErrorHandled -= OnSlackErrorHandled;
            _notificationsCenter.SlackChannel.MessageSending -= OnSlackMessageSending;
            _notificationsCenter.MattermostChannel.MessageSended -= OnMattermostMessageSended;
            _notificationsCenter.MattermostChannel.ErrorHandled -= OnMattermostErrorHandled;
            _notificationsCenter.MattermostChannel.MessageSending -= OnMattermostMessageSending;
            ApiTokenUsageSensors.SuspendRevival();

            _collector?.Dispose();
        }

        internal async Task Start()
        {
            // BEFORE the collector's own start: the reset disposes the cached
            // sensor instances, and the collector's InitAsync sweep then
            // re-initializes every still-REGISTERED one — so the nodes that
            // rebuild on the next request are handed LIVE instances. Resetting
            // after the start would poison the rebuilt nodes with the
            // disposed instances the storage's path dedup hands back.
            // (Nodes created while the collector was STOPPING hold inert
            // instances — clearing them is the heal; the occupied paths
            // survive either way.)
            ApiTokenUsageSensors.ResetLiveNodes();

            await _collector.Start();

            // Revival was suspended by Stop (and starts suspended): a request
            // may re-initialize a tombstoned slot's sensors only now that the
            // collector's own sweep over every registered instance is over.
            ApiTokenUsageSensors.ResumeRevival();
        }

        internal async Task Stop()
        {
            // BEFORE the collector's own stop: from here until the next Start
            // a request must not re-initialize a tombstoned slot's sensors —
            // the collector is about to stop every registered instance, and a
            // Start racing a StopAsync on one handle has an undefined winner.
            ApiTokenUsageSensors.SuspendRevival();

            await _collector.Stop();
            ApiTokenUsageSensors.ResetLiveNodes();
        }


        internal void UpdateStatictics()
        {
            var now = DateTime.UtcNow;
            if (_lastUpdateDbSize is null || now - _lastUpdateDbSize.Value >= DbSizeUpdateInterval)
            {
                DbSizeSensors.SendInfo();
                _lastUpdateDbSize = now;
            }

            DbStatisticsSensors.SendInfo();

            HistorySealingSensors.SendInfo(_database.LastHistorySealingPass);

            TableBlockSensors.SendInfo();

            LargeFileSensors.SendInfo();

            StoreWriteFaultSensors.SendInfo();

            TreeValueCacheStatistics.UpdateSensorsCount(_cache.SensorsCount);

            _openSessions.AddValue(_sessions.Count);

            // A client whose key is gone (or whose key or product was renamed since) is retired
            // here; a deleted key is retired at once by OnAccessKeyChanged.
            WebRequestsSensors.RetireDeadClients();

            // Token-usage retention: rate sensors never idle on their own,
            // so a slot no live token holds anymore is evicted here. The
            // predicate is COMPOSED (#1403 review): a live token with the
            // name alone says nothing about the owner, and owner deletion
            // invalidates the credential without touching the token row —
            // the sweep composes the same way authentication does.
            ApiTokenUsageSensors.EvictDeadTokens(TokenUsageLiveness.Compose(_apiTokens, _users));
        }


        // Found by name, created when the name is not there: the reason the cache
        // refuses to rename this product (TreeValuesCache.RenameRefusal).
        internal static Guid GetSelfMonitoringKeyAsync(ITreeValuesCache cache)
        {
            var selfMonitoring = cache.GetProductByName(SelfMonitoringProductName);
            selfMonitoring ??= cache.AddProductAsync(SelfMonitoringProductName, Guid.Empty).Result;

            var key = selfMonitoring.AccessKeys.FirstOrDefault(k => k.Value.DisplayName == CommonConstants.DefaultAccessKey).Key;

            return key;
        }

        public ValueTask<ConnectionResult> TestConnectionAsync()
        {
            return ValueTask.FromResult(ConnectionResult.Ok);
        }

        public async  ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
        {
            await SendDataInternalAsync(items);
            return new PackageSendingInfo();
        }

        public async ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
        {
            await SendDataInternalAsync(items);
            return new PackageSendingInfo();
        }

        private async ValueTask SendDataInternalAsync(IEnumerable<SensorValueBase> items)
        {
            try
            {
                // A retired client's sensors stay in the collector and keep posting; their
                // values must not create the sensors on the server again (ClientStatisticsSensors).
                await _cache.AddSensorValuesAsync(_key, _productModel.Id, WebRequestsSensors.WithoutRetired(items));
            }
            catch (Exception ex)
            {
                _logger.Error(ex);
            }
        }

        public async ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token)
        {
            // The registration a retired client's sensor queues on a collector restart would
            // put its sensor back into the tree: dropped like the sensor's values.
            commands = WebRequestsSensors.WithoutRetired(commands).ToList();

            // Previous paths (#1724) work for the server's own collector too: the old sensors
            // move first — the batch as a whole, like a collector's /commands batch — so the
            // lookups below find them.
            var registrations = commands.OfType<AddOrUpdateSensorRequest>()
                .Select(request => new PreviousPathsRegistration(request.Path, request.PreviousPaths, request.SensorType?.Convert()))
                .ToList();

            if (registrations.Exists(registration => registration.PreviousPaths is { Count: > 0 }))
                await _cache.ApplyPreviousPathsAsync(_key, _productModel.Id, registrations,
                    HSMServer.Core.TableOfChanges.InitiatorInfo.AsCollector(SelfCollectorName, false), token);

            foreach (var command in commands)
            {
                if (command is AddOrUpdateSensorRequest apiRequest)
                {
                    var relatedPath = apiRequest.Path;
                    var sensorType = apiRequest.SensorType;

                    if (!_cache.TryGetSensorByPath(_productModel.Id, relatedPath, out var sensor) && sensorType is null)
                    {
                        _logger.Error($"{nameof(apiRequest.SensorType)} property is required, because sensor {relatedPath} doesn't exist");
                        continue;
                    }

                    var coreRequest = new SensorAddOrUpdateRequest(_productModel.Id, relatedPath)
                    {
                        Update = apiRequest.Convert(sensor?.Id ?? Guid.Empty, SelfCollectorName),
                        Type = sensorType?.Convert() ?? HSMCommon.Model.SensorType.Boolean,
                        TypeIsExplicit = sensorType is not null,
                    };

                    await _cache.AddOrUpdateSensorAsync(coreRequest, token);
                }
            }

            return new PackageSendingInfo();
        }

        public async ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token)
        {
            await SendDataInternalAsync([file]);
            return new PackageSendingInfo();
        }
    }
}