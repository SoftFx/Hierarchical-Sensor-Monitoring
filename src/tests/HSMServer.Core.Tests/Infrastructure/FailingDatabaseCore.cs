using System;
using System.Collections.Generic;
using System.Linq;
using HSMCommon.Model;
using HSMCommon.TaskResult;
using HSMDatabase.AccessManager;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMDatabase.AccessManager.DatabaseSettings;
using HSMServer.Core.DataLayer;

namespace HSMServer.Core.Tests.Infrastructure
{
    internal sealed class FailingDatabaseCore : IDatabaseCore
    {
        private readonly IDatabaseCore _inner;
        private readonly Func<SensorEntity, bool> _shouldFail;

        internal FailingDatabaseCore(IDatabaseCore inner, Func<SensorEntity, bool> shouldFail)
        {
            _inner = inner;
            _shouldFail = shouldFail;
        }

        public bool TryGetJournalValue(JournalKey key, out JournalRecordEntity entity) =>
            _inner.TryGetJournalValue(key, out entity);

        public List<(byte[] Key, JournalRecordEntity Entity)> GetAllJournalValues(DateTime from, DateTime to) =>
            _inner.GetAllJournalValues(from, to);

        public IDashboardCollection Dashboards => _inner.Dashboards;

        public IChangeSetCollection ChangeSets => _inner.ChangeSets;

        public IDownloadLogStore DownloadLog => _inner.DownloadLog;

        public ISnapshotDatabase Snapshots => _inner.Snapshots;

        public bool IsCompactRunning => _inner.IsCompactRunning;

        public bool IsExportRunning => _inner.IsExportRunning;

        public long SensorHistoryDbSize => _inner.SensorHistoryDbSize;

        public long JournalDbSize => _inner.JournalDbSize;

        public long ConfigDbSize => _inner.ConfigDbSize;

        public long EnvironmentDbSize => _inner.EnvironmentDbSize;

        public long ServerLayoutDbSize => _inner.ServerLayoutDbSize;

        public long BackupsSize => _inner.BackupsSize;

        public long TotalDbSize => _inner.TotalDbSize;

        public HSMDatabase.AccessManager.TableBlocks.ITableBlockStore TableBlocks => _inner.TableBlocks;

        public HSMDatabase.AccessManager.TableBatches.ITableBatchStore TableBatches => _inner.TableBatches;

        public long TableBlocksDbSize => _inner.TableBlocksDbSize;

        public HSMDatabase.AccessManager.LargeFiles.ILargeFileStore LargeFiles => _inner.LargeFiles;

        public byte[] GetSensorValue(Guid sensorId, long ticks) => SensorValueReadFails ? [] : _inner.GetSensorValue(sensorId, ticks);

        // A read of a sensor's history that fails (#1883).
        internal bool SensorValuesReadFails { get; set; }

        // A read of a sensor's entity that fails (#1883).
        internal bool SensorEntityReadFails { get; set; }

        public bool? SensorEntityExists(Guid sensorId) => SensorEntityReadFails ? null : _inner.SensorEntityExists(sensorId);

        public int SensorValuesPageCount => _inner.SensorValuesPageCount;

        public List<ISensorValuesDatabase> SensorValuesDatabases => _inner.SensorValuesDatabases;

        public IDatabaseSettings DatabaseSettings => _inner.DatabaseSettings;

        public TaskResult<string> BackupEnvironment(string backupPath) => _inner.BackupEnvironment(backupPath);

        public void AddFolder(FolderEntity entity) => _inner.AddFolder(entity);
        public void UpdateFolder(FolderEntity entity) => _inner.UpdateFolder(entity);
        public void RemoveFolder(string id) => _inner.RemoveFolder(id);
        public FolderEntity GetFolder(string id) => _inner.GetFolder(id);
        public List<FolderEntity> GetAllFolders() => _inner.GetAllFolders();

        public void AddProduct(ProductEntity entity) => _inner.AddProduct(entity);
        public void UpdateProduct(ProductEntity entity) => _inner.UpdateProduct(entity);
        public void RemoveProduct(string id) => _inner.RemoveProduct(id);
        public ProductEntity GetProduct(string id) => _inner.GetProduct(id);
        public List<ProductEntity> GetAllProducts() => _inner.GetAllProducts();

        public void RemoveAccessKey(Guid id) => _inner.RemoveAccessKey(id);
        public void AddAccessKey(AccessKeyEntity entity) => _inner.AddAccessKey(entity);
        public void UpdateAccessKey(AccessKeyEntity entity) => _inner.UpdateAccessKey(entity);
        public AccessKeyEntity GetAccessKey(Guid id) => _inner.GetAccessKey(id);
        public List<AccessKeyEntity> GetAccessKeys() => _inner.GetAccessKeys();

        // Optional injection point for API token write failures (operation name keyed),
        // used to verify persist-first publication: a failed write must leave neither
        // durable nor live state.
        internal Func<string, bool> ShouldFailApiTokenOp { get; set; }

        // Optional injection point keyed by the ROW being written through PutApiToken —
        // for a pass that rewrites many rows and must leave a failed one untouched (the
        // boot migration of pre-name token rows).
        internal Func<ApiTokenEntity, bool> ShouldFailApiTokenPut { get; set; }

        // Optional blocking hook (operation name keyed), invoked on the calling thread
        // before the inner call — used to stall the security-event writer so a test can
        // fill the sink's bounded queue deterministically.
        internal Action<string> BlockApiTokenOp { get; set; }

        public bool TryInsertApiToken(ApiTokenEntity entity)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(TryInsertApiToken)) == true)
                throw new InvalidOperationException("Simulated DB failure for API token insert");

            return _inner.TryInsertApiToken(entity);
        }

        public bool TryRotateApiToken(ApiTokenEntity revokedOld, ApiTokenEntity replacement)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(TryRotateApiToken)) == true)
                throw new InvalidOperationException("Simulated DB failure for API token rotation");

            return _inner.TryRotateApiToken(revokedOld, replacement);
        }

        public void PutApiToken(ApiTokenEntity entity)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(PutApiToken)) == true || ShouldFailApiTokenPut?.Invoke(entity) == true)
                throw new InvalidOperationException("Simulated DB failure for API token update");

            _inner.PutApiToken(entity);
        }

        public ApiTokenEntity GetApiToken(string tokenId) => _inner.GetApiToken(tokenId);

        // Mirrors the real contract: a failed removal reports false instead of throwing.
        public bool RemoveApiToken(string tokenId)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(RemoveApiToken)) == true)
                return false;

            return _inner.RemoveApiToken(tokenId);
        }

        // Optional full override of the token scan result, for tests that need damaged
        // storage shapes (e.g. a row whose key disagrees with its payload TokenId).
        internal Func<List<(string KeyTokenId, ApiTokenEntity Entity)>> OverrideApiTokenScan { get; set; }

        public List<(string KeyTokenId, ApiTokenEntity Entity)> GetAllApiTokens()
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(GetAllApiTokens)) == true)
                throw new InvalidOperationException("Simulated DB failure for the API token scan");

            return OverrideApiTokenScan?.Invoke() ?? _inner.GetAllApiTokens();
        }

        public long GetGlobalRevocationGeneration()
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(GetGlobalRevocationGeneration)) == true)
                throw new InvalidOperationException("Simulated DB failure for generation read");

            return _inner.GetGlobalRevocationGeneration();
        }

        public long AdvanceGlobalRevocationGeneration()
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(AdvanceGlobalRevocationGeneration)) == true)
                throw new InvalidOperationException("Simulated DB failure for global generation advance");

            return _inner.AdvanceGlobalRevocationGeneration();
        }

        public long GetOwnerRevocationGeneration(Guid ownerUserId)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(GetOwnerRevocationGeneration)) == true)
                throw new InvalidOperationException("Simulated DB failure for owner generation read");

            return _inner.GetOwnerRevocationGeneration(ownerUserId);
        }

        public long AdvanceOwnerRevocationGeneration(Guid ownerUserId)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(AdvanceOwnerRevocationGeneration)) == true)
                throw new InvalidOperationException("Simulated DB failure for owner generation advance");

            return _inner.AdvanceOwnerRevocationGeneration(ownerUserId);
        }

        public void PutApiTokenSecurityEvent(ApiTokenSecurityEventEntity entity)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(PutApiTokenSecurityEvent)) == true)
                throw new InvalidOperationException("Simulated DB failure for a security event write");

            BlockApiTokenOp?.Invoke(nameof(PutApiTokenSecurityEvent));

            _inner.PutApiTokenSecurityEvent(entity);
        }

        public List<ApiTokenSecurityEventEntity> ReadApiTokenSecurityEvents() =>
            _inner.ReadApiTokenSecurityEvents();

        public int RemoveApiTokenSecurityEventsBefore(long ticksCutoffUtc, int limit)
        {
            if (ShouldFailApiTokenOp?.Invoke(nameof(RemoveApiTokenSecurityEventsBefore)) == true)
                throw new InvalidOperationException("Simulated DB failure for a security event retention removal");

            return _inner.RemoveApiTokenSecurityEventsBefore(ticksCutoffUtc, limit);
        }

        // Optional injection point for dump password write failures (operation name keyed): a failed write must leave the
        // service's memory, the journal and its event untouched.
        internal Func<string, bool> ShouldFailDumpPasswordOp { get; set; }

        // Products whose dump password row the read reports as unreadable, on top of what the real database reports.
        internal List<Guid> UnreadableDumpPasswordRows { get; } = [];

        public DumpPasswordRows GetAllDumpPasswords()
        {
            var rows = _inner.GetAllDumpPasswords();

            return rows with { UnreadableProductIds = [.. rows.UnreadableProductIds, .. UnreadableDumpPasswordRows] };
        }

        public void PutDumpPasswords(ProductDumpPasswordsEntity entity)
        {
            if (ShouldFailDumpPasswordOp?.Invoke(nameof(PutDumpPasswords)) == true)
                throw new InvalidOperationException("Simulated DB failure for a dump password write");

            _inner.PutDumpPasswords(entity);
        }

        public void RemoveDumpPasswords(Guid productId)
        {
            if (ShouldFailDumpPasswordOp?.Invoke(nameof(RemoveDumpPasswords)) == true)
                throw new InvalidOperationException("Simulated DB failure for a dump password removal");

            _inner.RemoveDumpPasswords(productId);
        }

        // Optional injection point for the writes of the product-logs model (#2037): the name of the write.
        public Func<string, bool> ShouldFailProductLogsOp { get; set; }

        private void FailProductLogs(string op)
        {
            if (ShouldFailProductLogsOp?.Invoke(op) == true)
                throw new InvalidOperationException($"Simulated DB failure for {op}");
        }

        // Keys of product-logs rows that read as unreadable (a row the database cannot deserialize): the row stays stored
        // and the scan reports its key, as the real scan does for a corrupt row.
        public HashSet<string> UnreadableProductLogsKeys { get; } = new(StringComparer.Ordinal);

        private ProductLogsRows<T> WithUnreadable<T>(ProductLogsRows<T> rows, Func<T, string> keyOf)
        {
            var unreadable = rows.Rows.Where(r => UnreadableProductLogsKeys.Contains(keyOf(r))).ToList();

            return new ProductLogsRows<T>([.. rows.Rows.Except(unreadable)], [.. rows.UnreadableKeys, .. unreadable.Select(keyOf)]);
        }

        public ProductLogsRows<ProductLogsEntity> GetAllProductLogs() =>
            WithUnreadable(_inner.GetAllProductLogs(), r => "ProductLogs_" + r.ProductId);

        public void PutProductLogs(ProductLogsEntity entity)
        {
            FailProductLogs(nameof(PutProductLogs));
            _inner.PutProductLogs(entity);
        }

        public void RemoveProductLogs(Guid productId)
        {
            FailProductLogs(nameof(RemoveProductLogs));
            _inner.RemoveProductLogs(productId);
        }

        public ProductLogsRows<LogProductTypeEntity> GetAllLogProductTypes() =>
            WithUnreadable(_inner.GetAllLogProductTypes(), r => "LogProductType_" + r.Name);

        public void PutLogProductType(LogProductTypeEntity entity)
        {
            FailProductLogs(nameof(PutLogProductType));
            _inner.PutLogProductType(entity);
        }

        public void RemoveLogProductType(string name)
        {
            FailProductLogs(nameof(RemoveLogProductType));
            _inner.RemoveLogProductType(name);
        }

        public LogSettingsEntity GetLogSettings()
        {
            FailProductLogs(nameof(GetLogSettings));
            return _inner.GetLogSettings();
        }

        public void PutLogSettings(LogSettingsEntity entity)
        {
            FailProductLogs(nameof(PutLogSettings));
            _inner.PutLogSettings(entity);
        }

        public ProductLogsRows<FolderLogTenantEntity> GetAllFolderLogTenants() =>
            WithUnreadable(_inner.GetAllFolderLogTenants(), r => "FolderLogTenant_" + r.FolderId);

        public void PutFolderLogTenant(FolderLogTenantEntity entity)
        {
            FailProductLogs(nameof(PutFolderLogTenant));
            _inner.PutFolderLogTenant(entity);
        }

        public void RemoveFolderLogTenant(Guid folderId)
        {
            FailProductLogs(nameof(RemoveFolderLogTenant));
            _inner.RemoveFolderLogTenant(folderId);
        }

        public LogSensorStateEntity GetLogSensorState()
        {
            FailProductLogs(nameof(GetLogSensorState));
            return _inner.GetLogSensorState();
        }

        public void PutLogSensorState(LogSensorStateEntity entity)
        {
            FailProductLogs(nameof(PutLogSensorState));
            _inner.PutLogSensorState(entity);
        }

        // Optional injection point for sensor entity update failures, used to
        // verify the #1409 detach completion contract: a failed sensor persist
        // must surface as a non-Ok detach result so the controller keeps the
        // schedule alive for a retry.
        internal Func<SensorEntity, bool> ShouldFailSensorUpdate { get; set; }

        // Optional custom message for the injected UpdateSensor failure
        // (defaults to the fixed simulated-failure text): the detach
        // aggregate's character-budget pin needs controllably long errors.
        internal Func<SensorEntity, string> SensorUpdateFailureMessage { get; set; }

        // Optional injection point for the failure of AddSensor alone (#1756): the
        // constructor's predicate fails the creation and the update of a row alike.
        internal Func<SensorEntity, bool> ShouldFailSensorAdd { get; set; }

        // The way the real store fails (#1756): the LevelDB layer catches a failed write of
        // a sensor row, logs it and does not throw. Set to lose the write of a row like
        // that: the void methods return as if it were written, the checked ones report it.
        // The hooks above make the store throw instead, which the real one does not do for
        // a failed write.
        internal Func<SensorEntity, bool> ShouldLoseSensorAdd { get; set; }
        internal Func<SensorEntity, bool> ShouldLoseSensorUpdate { get; set; }

        public const string LostWrite = "Simulated write the storage engine failed on";

        public void AddSensor(SensorEntity entity)
        {
            if (ShouldFailSensorAdd?.Invoke(entity) == true || _shouldFail(entity))
                throw new InvalidOperationException($"Simulated DB failure for sensor {entity.Id}");

            if (ShouldLoseSensorAdd?.Invoke(entity) == true)
                return;

            _inner.AddSensor(entity);
        }

        public void UpdateSensor(SensorEntity entity)
        {
            if (ShouldFailSensorUpdate?.Invoke(entity) == true || _shouldFail(entity))
                throw new InvalidOperationException(SensorUpdateFailureMessage?.Invoke(entity) ?? $"Simulated DB failure for sensor {entity.Id}");

            if (ShouldLoseSensorUpdate?.Invoke(entity) == true)
                return;

            _inner.UpdateSensor(entity);
        }

        public Exception AddSensorChecked(SensorEntity entity)
        {
            if (ShouldFailSensorAdd?.Invoke(entity) == true || _shouldFail(entity))
                throw new InvalidOperationException($"Simulated DB failure for sensor {entity.Id}");

            return ShouldLoseSensorAdd?.Invoke(entity) == true
                ? new System.IO.IOException(LostWrite)
                : _inner.AddSensorChecked(entity);
        }

        public Exception UpdateSensorChecked(SensorEntity entity)
        {
            if (ShouldFailSensorUpdate?.Invoke(entity) == true || _shouldFail(entity))
                throw new InvalidOperationException(SensorUpdateFailureMessage?.Invoke(entity) ?? $"Simulated DB failure for sensor {entity.Id}");

            return ShouldLoseSensorUpdate?.Invoke(entity) == true
                ? new System.IO.IOException(LostWrite)
                : _inner.UpdateSensorChecked(entity);
        }

        // Sensor-move merge (#1720 review): set to make removing a sensor's
        // entity throw, as a failed database write does.
        internal Func<Guid, bool> FailRemoveSensor { get; set; }

        public void RemoveSensorWithMetadata(Guid sensorId)
        {
            if (FailRemoveSensor?.Invoke(sensorId) == true)
                throw new System.IO.IOException("injected remove failure");

            _inner.RemoveSensorWithMetadata(sensorId);
        }
        // Set to observe every history write before it reaches the database. The
        // cache folds into a value it already wrote, in place, so an observer that
        // keeps the instance sees later folds: copy what it needs at the call.
        internal Action<Guid, BaseValue> OnAddSensorValue { get; set; }

        public void AddSensorValue(Guid sensorId, BaseValue value)
        {
            OnAddSensorValue?.Invoke(sensorId, value);
            _inner.AddSensorValue(sensorId, value);
        }
        // A delete of history rows that leaves the rows in place (#1883): the code that removes files after a clear must look at
        // the rows, not at the call.
        internal bool ClearSensorValuesLeavesRows { get; set; }

        public void ClearSensorValues(Guid sensorId, DateTime from, DateTime to)
        {
            if (!ClearSensorValuesLeavesRows)
                _inner.ClearSensorValues(sensorId, from, to);
        }

        // A point read of a row that cannot be read (the empty answer of a failed read) (#1883).
        internal bool SensorValueReadFails { get; set; }

        // Sensor-move merge (#1720): set to make the history copy throw, as a
        // failed write inside it does.
        internal Func<Guid, bool> FailMergeFrom { get; set; }

        // Set to make the history copy throw AFTER every row was copied: the
        // state a crash or a late write failure leaves behind — the rows are
        // under the target's id, the source sensor is still in place.
        internal Func<Guid, bool> FailMergeAfterCopyFrom { get; set; }

        public (long Copied, long Collisions) MergeSensorValues(Guid fromSensorId, Guid intoSensorId)
        {
            if (FailMergeFrom?.Invoke(fromSensorId) == true)
                throw new System.IO.IOException("injected merge write failure");

            var result = _inner.MergeSensorValues(fromSensorId, intoSensorId);

            if (FailMergeAfterCopyFrom?.Invoke(fromSensorId) == true)
                throw new System.IO.IOException("injected merge failure after the copy");

            return result;
        }
        // Throws instead of reading when set and true for the sensor: a history read that cannot be answered.
        internal Func<Guid, Exception> FailGetLatestValue { get; set; }

        // The checked read alone reports a failure when set and true for the sensor: a week's read that failed, which the
        // real core reports rather than answers as "no row" (#2151).
        internal Func<Guid, bool> LatestValueReadFails { get; set; }

        // The checked read alone answers the sensor's newest row cut in half when set and true for the sensor: a readable row of
        // bad bytes, which the formatter throws on (#2151).
        internal Func<Guid, bool> LatestValueIsCut { get; set; }

        // The checked read alone answers bytes that are no value at all when set and true for the sensor: the formatter answers
        // null for them (#2151).
        internal Func<Guid, bool> LatestValueIsGarbage { get; set; }

        // What the checked read was asked since the last look: the sensor and the range, in ticks (#2151).
        internal List<(Guid SensorId, long From, long To)> NewestValueReads { get; } = [];

        public byte[] GetLatestValue(Guid sensorId, long to) =>
            FailGetLatestValue?.Invoke(sensorId) is { } failure ? throw failure : _inner.GetLatestValue(sensorId, to);

        // The same seam reaches the checked read: a chunk the border read cannot read is one the question's read cannot either.
        public Exception GetNewestValueChecked(Guid sensorId, long from, long to, out byte[] value)
        {
            NewestValueReads.Add((sensorId, from, to));

            var failure = FailGetLatestValue?.Invoke(sensorId);

            if (failure is not null || LatestValueReadFails?.Invoke(sensorId) == true)
            {
                value = null;

                return failure ?? new InvalidOperationException("a week's read that fails (test)");
            }

            failure = _inner.GetNewestValueChecked(sensorId, from, to, out value);

            if (failure is not null || value is null)
                return failure;

            if (LatestValueIsCut?.Invoke(sensorId) == true)
                value = value[..(value.Length / 2)];
            else if (LatestValueIsGarbage?.Invoke(sensorId) == true)
                value = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];

            return null;
        }
        public byte[] GetFirstValue(Guid sensorId) => _inner.GetFirstValue(sensorId);
        public Dictionary<Guid, (byte[], byte[])> GetLastAndFirstValues(IEnumerable<Guid> sensorIds) => _inner.GetLastAndFirstValues(sensorIds);
        public Dictionary<Guid, byte[]> GetLatestValuesFromTo(Dictionary<Guid, (long, long)> sensors) => _inner.GetLatestValuesFromTo(sensors);
        public IAsyncEnumerable<List<byte[]>> GetSensorValuesPage(Guid sensorId, DateTime from, DateTime to, int count) => _inner.GetSensorValuesPage(sensorId, from, to, count);
        public IAsyncEnumerable<byte[]> GetSensorValues(Guid sensorId, DateTime from, DateTime to) =>
            SensorValuesReadFails ? throw new InvalidOperationException("a history read that fails (test)") : _inner.GetSensorValues(sensorId, from, to);
        public IAsyncEnumerable<byte[]> GetSensorValuesWithFirstByte(Guid sensorId, byte firstByte, System.Threading.CancellationToken token = default) =>
            SensorValuesReadFails ? throw new InvalidOperationException("a history read that fails (test)") : _inner.GetSensorValuesWithFirstByte(sensorId, firstByte, token);
        public List<SensorEntity> GetAllSensors() => _inner.GetAllSensors();
        public List<(Guid Id, byte? Type)> GetSensorTypes() => _inner.GetSensorTypes();
        public bool HasSensorValuesDatabaseAt(long ticks) => _inner.HasSensorValuesDatabaseAt(ticks);

        public bool EntityExists(Guid id) => _inner.EntityExists(id);
        public void ExportValuesDatabase(string databaseName, Dictionary<Guid, string> sensors) => _inner.ExportValuesDatabase(databaseName, sensors);
        public (long dateCnt, long keySize, long valueSize) CalculateSensorHistorySize(Guid sensorId) => _inner.CalculateSensorHistorySize(sensorId);
        public IEnumerable<(byte[], byte[])> MigrateDatabaseV2() => _inner.MigrateDatabaseV2();

        public List<PolicyEntity> GetAllPolicies() => _inner.GetAllPolicies();

        public PolicyEntity GetPolicy(Guid id) => _inner.GetPolicy(id);
        public bool TryGetPolicy(Guid id, out PolicyEntity entity) => _inner.TryGetPolicy(id, out entity);
        public void AddPolicy(PolicyEntity policy) => _inner.AddPolicy(policy);
        public void UpdatePolicy(PolicyEntity policy) => _inner.UpdatePolicy(policy);
        public void RemovePolicy(Guid id) => _inner.RemovePolicy(id);

        public void AddUser(UserEntity user) => _inner.AddUser(user);
        public void UpdateUser(UserEntity user) => _inner.UpdateUser(user);
        public void RemoveUser(UserEntity user) => _inner.RemoveUser(user);
        public List<UserEntity> GetUsers() => _inner.GetUsers();
        public List<UserEntity> GetUsersPage(int page, int pageSize) => _inner.GetUsersPage(page, pageSize);

        public TelegramChatEntity GetTelegramChat(byte[] chatId) => _inner.GetTelegramChat(chatId);
        public List<TelegramChatEntity> GetTelegramChats() => _inner.GetTelegramChats();

        public SlackDestinationEntity GetSlackDestination(byte[] id) => _inner.GetSlackDestination(id);
        public List<SlackDestinationEntity> GetSlackDestinations() => _inner.GetSlackDestinations();

        public void AddChat(ChatEntity chat) => _inner.AddChat(chat);
        public void UpdateChat(ChatEntity chat) => _inner.UpdateChat(chat);
        public void RemoveChat(byte[] chatId) => _inner.RemoveChat(chatId);
        public ChatEntity GetChat(byte[] chatId) => _inner.GetChat(chatId);
        public List<ChatEntity> GetChats() => _inner.GetChats();

        public List<AlertTemplateEntity> GetAllAlertTemplates() => _inner.GetAllAlertTemplates();
        public void AddAlertTemplate(AlertTemplateEntity policy) => _inner.AddAlertTemplate(policy);

        // Optional injection point for alert template update failures, used to
        // verify the persist-first detach ordering (#1409): a failed write must
        // leave the in-memory template untouched so the retry re-runs the detach.
        internal Func<AlertTemplateEntity, bool> ShouldFailAlertTemplateUpdate { get; set; }

        public void UpdateAlertTemplate(AlertTemplateEntity entity)
        {
            if (ShouldFailAlertTemplateUpdate?.Invoke(entity) == true)
                throw new InvalidOperationException("Simulated DB failure for alert template update");

            _inner.UpdateAlertTemplate(entity);
        }

        public void RemoveAlertTemplate(Guid id) => _inner.RemoveAlertTemplate(id);

        public List<AlertScheduleEntity> GetAllAlertSchedules() => _inner.GetAllAlertSchedules();
        public AlertScheduleEntity GetAlertSchedule(Guid id) => _inner.GetAlertSchedule(id);
        public void AddAlertSchedule(AlertScheduleEntity schedule) => _inner.AddAlertSchedule(schedule);
        public void RemoveAlertSchedule(Guid id) => _inner.RemoveAlertSchedule(id);

        // Optional injection point for journal write failures (#1828): a journal append runs
        // after its write landed and must never fail it.
        internal Func<JournalKey, bool> ShouldFailJournalWrite { get; set; }

        public void AddJournalValue(JournalKey journalKey, JournalRecordEntity value)
        {
            if (ShouldFailJournalWrite?.Invoke(journalKey) == true)
                throw new System.IO.IOException("Journal write failed (test).");

            _inner.AddJournalValue(journalKey, value);
        }

        public void RemoveJournalValues(Guid id, Guid parentId) => _inner.RemoveJournalValues(id, parentId);
        public IAsyncEnumerable<List<(byte[] Key, JournalRecordEntity Entity)>> GetJournalValuesPage(Guid sensorId, DateTime from, DateTime to, RecordType types, int count) => _inner.GetJournalValuesPage(sensorId, from, to, types, count);

        public void Compact() => _inner.Compact();

        public HistoryShardCompactionOutcome CompactNextDueHistoryShard(DateTime utcNow, TimeSpan quietPeriod) =>
            _inner.CompactNextDueHistoryShard(utcNow, quietPeriod);

        public HistorySealingPassReport RunHistorySealingPass(DateTime utcNow, HistorySealingSettings settings) =>
            _inner.RunHistorySealingPass(utcNow, settings);

        public HistorySealingPassReport UnsealHistoryWeek(string weekName, DateTime utcNow) => _inner.UnsealHistoryWeek(weekName, utcNow);

        public HistorySealingPassReport LastHistorySealingPass => _inner.LastHistorySealingPass;

        public IEnumerable<(byte[], byte[])> GetAll() => _inner.GetAll();

        public void Dispose() => _inner.Dispose();
    }
}
