using HSMCommon.TaskResult;
using HSMDatabase.AccessManager;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using NLog;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HSMDatabase.LevelDB.DatabaseImplementations
{
    public sealed class EnvironmentDatabaseWorker : IEnvironmentDatabase
    {
        private static readonly JsonSerializerOptions _options = new()
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
            IgnoreReadOnlyProperties = true,
        };

        private readonly byte[] _productListKey = "ProductsNames"u8.ToArray();
        private readonly byte[] _accessKeyListKey = "AccessKeys"u8.ToArray();
        private readonly byte[] _sensorIdsKey = "SensorIds"u8.ToArray();
        private readonly byte[] _policyIdsKey = "NewPolicyIds"u8.ToArray();
        private readonly byte[] _folderIdsKey = "FolderIds"u8.ToArray();
        private readonly byte[] _telegramChatIdsKey = "TelegramChats"u8.ToArray();
        private readonly byte[] _slackDestinationIdsKey = "SlackDestinations"u8.ToArray();
        private readonly byte[] _chatIdsKey = "Chats"u8.ToArray();
        private readonly byte[] _alertTemplatesIdsKey = "AlertTemplates"u8.ToArray();
        private readonly byte[] _alertScheduleIdsKey = "AlertSchedule"u8.ToArray();

        private readonly LevelDBDatabaseAdapter _database;
        private readonly Logger _logger;


        public EnvironmentDatabaseWorker(string name)
        {
            _database = new LevelDBDatabaseAdapter(name);
            _logger = LogManager.GetCurrentClassLogger();
        }

        // Used by the restore flow to wrap a pre-built adapter (typically read-only, opened
        // against an unpacked backup) instead of constructing one from a relative-path name.
        public EnvironmentDatabaseWorker(LevelDBDatabaseAdapter adapter)
        {
            _database = adapter;
            _logger = LogManager.GetCurrentClassLogger();
        }


        public TaskResult<string> Backup(string backupPath) => _database.Backup(backupPath);


        #region Folders

        public void PutFolder(FolderEntity entity)
        {
            try
            {
                _database.Put(Encoding.UTF8.GetBytes(entity.Id), JsonSerializer.SerializeToUtf8Bytes(entity));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to put folder info for {entity.Id}");
            }
        }

        public void RemoveFolder(string id)
        {
            try
            {
                _database.Delete(Encoding.UTF8.GetBytes(id));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove info for folder {id}");
            }
        }

        public void AddFolderToList(string id)
        {
            try
            {
                var currentList = GetFoldersList();

                if (!currentList.Contains(id))
                    currentList.Add(id);

                _database.Put(_folderIdsKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add folder {id} to list");
            }
        }

        public void RemoveFolderFromList(string id)
        {
            try
            {
                var currentList = GetFoldersList();

                currentList.Remove(id);

                _database.Put(_folderIdsKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove folder {id} from list");
            }
        }

        public FolderEntity GetFolder(string id)
        {
            try
            {
                return _database.TryRead(Encoding.UTF8.GetBytes(id), out byte[] value)
                    ? JsonSerializer.Deserialize<FolderEntity>(value)
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for folder {id}");
            }

            return null;
        }

        public List<string> GetFoldersList()
        {
            try
            {
                return _database.TryRead(_folderIdsKey, out byte[] value) ?
                    JsonSerializer.Deserialize<List<string>>(value)
                    : new();
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to get folders ids list");
            }

            return new();
        }

        #endregion

        #region Products

        public void AddProductToList(string productId)
        {
            try
            {
                var currentList = _database.TryRead(_productListKey, out var value)
                    ? JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(value))
                    : new List<string>();

                if (!currentList.Contains(productId))
                    currentList.Add(productId);

                _database.Put(_productListKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to add product to list");
            }
        }

        public List<string> GetProductsList()
        {
            var result = new List<string>();
            try
            {
                var products = _database.TryRead(_productListKey, out byte[] value) ?
                    JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(value))
                    : new List<string>();

                result.AddRange(products);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to get products list");
            }

            return result;
        }

        public ProductEntity GetProduct(string id)
        {
            var bytesKey = Encoding.UTF8.GetBytes(id);
            try
            {
                return _database.TryRead(bytesKey, out byte[] value)
                    ? JsonSerializer.Deserialize<ProductEntity>(Encoding.UTF8.GetString(value)) : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for product {id}");
            }

            return null;
        }

        public void PutProduct(ProductEntity product)
        {
            var bytesKey = Encoding.UTF8.GetBytes(product.Id);

            try
            {
                _database.Put(bytesKey, JsonSerializer.SerializeToUtf8Bytes(product));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to put product info for {product.Id}");
            }
        }

        public void RemoveProduct(string id)
        {
            byte[] bytesKey = Encoding.UTF8.GetBytes(id);
            try
            {
                _database.Delete(bytesKey);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove info for product {id}");
            }
        }

        public void RemoveProductFromList(string productId)
        {
            try
            {
                var currentList = _database.TryRead(_productListKey, out byte[] value)
                    ? JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(value))
                    : new List<string>();

                currentList.Remove(productId);

                _database.Put(_productListKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove product {productId} from list");
            }
        }

        #endregion

        #region AccessKey

        public void AddAccessKeyToList(string id)
        {
            try
            {
                var currentList = GetAccessKeyList();
                if (!currentList.Contains(id))
                    currentList.Add(id);

                _database.Put(_accessKeyListKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add AccessKey {id} to list");
            }
        }

        public List<string> GetAccessKeyList()
        {
            var result = new List<string>();
            try
            {
                var keys = _database.TryRead(_accessKeyListKey, out byte[] value) ?
                    JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(value))
                    : new List<string>();

                result.AddRange(keys);
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to get AccessKeys list");
            }

            return result;
        }

        public void RemoveAccessKeyFromList(string id)
        {
            try
            {
                var currentList = GetAccessKeyList();
                currentList.Remove(id);

                _database.Put(_accessKeyListKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove AccessKey {id} from list");
            }
        }

        public void AddAccessKey(AccessKeyEntity entity)
        {
            var bytesKey = Encoding.UTF8.GetBytes(entity.Id);

            try
            {
                _database.Put(bytesKey, JsonSerializer.SerializeToUtf8Bytes(entity));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to put AccessKey for {entity.Id}");
            }
        }

        public void RemoveAccessKey(string id)
        {
            byte[] bytesKey = Encoding.UTF8.GetBytes(id);
            try
            {
                _database.Delete(bytesKey);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove AccessKey by {id}");
            }
        }

        public AccessKeyEntity GetAccessKey(string id)
        {
            var bytesKey = Encoding.UTF8.GetBytes(id);
            try
            {
                return _database.TryRead(bytesKey, out byte[] value)
                    ? JsonSerializer.Deserialize<AccessKeyEntity>(Encoding.UTF8.GetString(value)) : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read AccessKey by {id}");
            }

            return null;
        }

        #endregion

        #region Sensors

        // AddSensorIdToList and AddSensor do what they always did: a failed write is logged
        // here and the caller is not told. WriteSensorIdToList and WriteSensor are the same
        // writes with their outcome (#1756): null when the row was written, otherwise the
        // exception of the failed write (logged as before, never thrown). The void methods
        // are those with the outcome dropped, so the two cannot drift apart.
        public void AddSensorIdToList(string sensorId) => WriteSensorIdToList(sensorId);

        public Exception WriteSensorIdToList(string sensorId)
        {
            void AddSensorIdToListIfNotExist(List<string> sensorIds)
            {
                if (!sensorIds.Contains(sensorId))
                    sensorIds.Add(sensorId);
            }

            return UpdateSensorIdsList(AddSensorIdToListIfNotExist, $"Failed to add sensor id {sensorId} to list");
        }

        public void AddSensor(SensorEntity entity) => WriteSensor(entity);

        public Exception WriteSensor(SensorEntity entity)
        {
            var bytesKey = Encoding.UTF8.GetBytes(entity.Id);
            var bytesValue = JsonSerializer.SerializeToUtf8Bytes(entity);

            try
            {
                _database.Put(bytesKey, bytesValue);

                return null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add sensor info for {entity.Id}");

                return e;
            }
        }

        public void RemoveSensorIdFromList(string sensorId) =>
            UpdateSensorIdsList(sensorIdsList => sensorIdsList.Remove(sensorId),
                                $"Failed to remove sensor id {sensorId} from list");

        public void RemoveSensor(string sensorId)
        {
            byte[] bytesKey = Encoding.UTF8.GetBytes(sensorId);

            try
            {
                _database.Delete(bytesKey);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove sensor info for {sensorId}");
            }
        }

        public bool EntityExists(string id)
        {
            try
            {
                return _database.TryRead(Encoding.UTF8.GetBytes(id), out _);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read the entity {id}; taken as present");
                return true;
            }
        }

        public SensorEntity GetSensorEntity(string sensorId)
        {
            var bytesKey = Encoding.UTF8.GetBytes(sensorId);

            try
            {
                return _database.TryRead(bytesKey, out byte[] value)
                    ? JsonSerializer.Deserialize<SensorEntity>(Encoding.UTF8.GetString(value))
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for sensor {sensorId}");
            }

            return null;
        }

        public bool? SensorEntityExists(string sensorId)
        {
            try
            {
                return _database.TryRead(Encoding.UTF8.GetBytes(sensorId), out _);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read the entity of sensor {sensorId}");
                return null;
            }
        }

        public List<string> GetAllSensorsIds() =>
            GetListOfKeys(_sensorIdsKey, "Failed to get sensors ids list");

        // Walks the entities actually stored, not the list of sensors (#1913 review): an entity whose id did not make it into
        // the list (AddSensor ignores a failed write of the list) is in the database all the same. Sensors, products, folders
        // and access keys are stored under their id as text (a Guid, 36 characters) and as JSON; a sensor is the one whose
        // object has a "Type" (ProductEntity, FolderEntity and AccessKeyEntity have none). Every other kind of row has another
        // key (a prefix, a list name, 16 bytes of a Guid). A row under such a key that is not a JSON object, or whose Type is
        // not a byte, cannot be told apart: its type is null.
        public List<(string Id, byte? Type)> GetSensorTypes()
        {
            var types = new List<(string, byte?)>();

            foreach (var (key, value) in _database.ReadAll(key => key.Length == GuidTextLength && Guid.TryParseExact(Encoding.UTF8.GetString(key), "D", out _)))
            {
                var id = Encoding.UTF8.GetString(key);
                byte? type;

                try
                {
                    using var json = JsonDocument.Parse(value);
                    var root = json.RootElement;

                    if (root.ValueKind != JsonValueKind.Object)
                        type = null;
                    else if (!root.TryGetProperty(nameof(SensorEntity.Type), out var typeProperty))
                        continue;
                    else
                        type = typeProperty.ValueKind == JsonValueKind.Number && typeProperty.TryGetByte(out var parsed) ? parsed : null;
                }
                catch (JsonException e)
                {
                    _logger.Error(e, $"The entity {id} is not JSON: taken as a sensor whose type cannot be told");
                    type = null;
                }

                types.Add((id, type));
            }

            return types;
        }

        private const int GuidTextLength = 36;

        // Null when the list was written, otherwise the logged exception (#1756).
        private Exception UpdateSensorIdsList(Action<List<string>> updateListAction, string errorMessage)
        {
            try
            {
                var sensorIds = GetAllSensorsIds();

                updateListAction?.Invoke(sensorIds);

                _database.Put(_sensorIdsKey, JsonSerializer.SerializeToUtf8Bytes(sensorIds));

                return null;
            }
            catch (Exception e)
            {
                _logger.Error(e, errorMessage);

                return e;
            }
        }

        #endregion

        #region Policies

        // Serializes the read-modify-write on the single policy-id index key
        // (#1407): template applies run concurrently on per-product queue
        // threads, and two interleaved read-append-put cycles lose one side's
        // id forever. The lock guarantees the INDEX LIST is never
        // lost-updated; the policy ROW writes stay outside it (their own
        // keys, no shared read-modify-write) — a row racing a removal can
        // still resurrect outside the index, and the boot heal (#1407)
        // absorbs exactly that class.
        //
        // The membership cache mirrors the durable index under the same lock
        // with a strict discipline: seeded only from a read that can FAIL
        // LOUDLY (GetListOfBytes swallows read errors into an empty list —
        // seeding from it would freeze a wrong cache for the process
        // lifetime), and mutated only AFTER the durable index write it
        // mirrors succeeds — in RemovePolicy deliberately AHEAD of the row
        // delete, so a failed delete cannot desynchronize the mirror. So a
        // failed Put leaves the cache untouched and the next call retries,
        // and the write payload can be built FROM the cache — a re-apply
        // re-adding an existing id is O(1) with no round trip at all, and a
        // genuinely new id costs one serialize + Put instead of a full
        // read-deserialize-serialize-write cycle.
        private readonly object _policyIdsLock = new();
        private HashSet<Guid> _policyIdsCache;

        private bool TrySeedPolicyIdsCache()
        {
            try
            {
                // An absent key is a genuinely EMPTY index; anything else
                // that goes wrong must throw so the cache is left null and
                // retried on the next mutation — never seeded with a guess.
                _policyIdsCache = _database.TryRead(_policyIdsKey, out var bytes)
                    ? [.. JsonSerializer.Deserialize<List<byte[]>>(bytes).Select(g => new Guid(g))]
                    : new HashSet<Guid>();

                return true;
            }
            catch (Exception e)
            {
                _policyIdsCache = null;
                _logger.Error(e, "Failed to read the policy-id index; the membership cache is not seeded and will be retried on the next mutation");

                return false;
            }
        }

        public void AddPolicyIdToList(Guid policyId)
        {
            try
            {
                lock (_policyIdsLock)
                {
                    if (_policyIdsCache is null && !TrySeedPolicyIdsCache())
                        return;

                    if (_policyIdsCache.Contains(policyId))
                        return;

                    var policyIds = new List<byte[]>(_policyIdsCache.Count + 1);

                    foreach (var id in _policyIdsCache)
                        policyIds.Add(id.ToByteArray());

                    policyIds.Add(policyId.ToByteArray());

                    _database.Put(_policyIdsKey, JsonSerializer.SerializeToUtf8Bytes(policyIds));

                    _policyIdsCache.Add(policyId); // durable write first, cache second
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add policy id {policyId} to list");
            }
        }

        public void AddPolicy(PolicyEntity entity)
        {
            var value = JsonSerializer.SerializeToUtf8Bytes(entity, _options);

            try
            {
                _database.Put(entity.Id, value);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add policy info for {entity.Id}");
            }
        }

        public void RemovePolicy(Guid policyId)
        {
            try
            {
                lock (_policyIdsLock)
                {
                    if (_policyIdsCache is null && !TrySeedPolicyIdsCache())
                        return;

                    if (!_policyIdsCache.Contains(policyId))
                    {
                        // Not indexed — skip the unchanged rewrite, but
                        // still drop any stray row.
                        _database.Delete(policyId.ToByteArray());
                        return;
                    }

                    // Rebuilt from the cache, which collapses any duplicate
                    // entries the index accumulated historically — a removal
                    // drops EVERY copy, so duplicates stay cleanable.
                    var policyIds = _policyIdsCache.Where(id => id != policyId).Select(id => id.ToByteArray()).ToList();

                    _database.Put(_policyIdsKey, JsonSerializer.SerializeToUtf8Bytes(policyIds));

                    // Mirrors the index Put that just succeeded — durable
                    // write first, cache second — and deliberately PRECEDES
                    // the row delete: a failed delete must leave a stray row
                    // with no index entry (a state the boot heal absorbs),
                    // not a cache that still holds an id the durable index
                    // just lost — that desync would make the next AddPolicy
                    // of this id skip the index Put and write a row
                    // GetAllPolicies never returns.
                    _policyIdsCache.Remove(policyId);

                    // The row delete stays INSIDE the lock so the index and
                    // the delete serialize against each other for THIS id;
                    // cross-id half-states (a concurrent add's row write
                    // outside the lock) are the heal's domain, see the
                    // _policyIdsLock comment.
                    _database.Delete(policyId.ToByteArray());
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove Policy by {policyId}");
            }
        }

        public List<byte[]> GetAllPoliciesIds() => GetListOfBytes(_policyIdsKey, "Failed to get all policy ids");

        public PolicyEntity GetPolicy(byte[] policyId)
        {
            try
            {
                return _database.TryRead(policyId, out byte[] value)
                       ? JsonSerializer.Deserialize<PolicyEntity>(value)
                       : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for policy {new Guid(policyId)}");
            }

            return null;
        }

        // Unlike GetPolicy, distinguishes "no row under this id" (false)
        // from "the row could not be read" (throw): the boot heal (#1407)
        // must not report a read failure as a true orphan — a transient IO
        // error would otherwise produce a confidently wrong diagnosis on
        // the very path added for diagnosis.
        public bool TryGetPolicy(byte[] policyId, out PolicyEntity entity)
        {
            if (!_database.TryRead(policyId, out byte[] value))
            {
                entity = null;
                return false;
            }

            entity = JsonSerializer.Deserialize<PolicyEntity>(value);

            return entity is not null;
        }

        #endregion

        #region User

        public void AddUser(UserEntity user)
        {
            var userKey = PrefixConstants.GetUniqueUserKey(user.UserName);
            var keyBytes = Encoding.UTF8.GetBytes(userKey);

            try
            {
                _database.Put(keyBytes, JsonSerializer.SerializeToUtf8Bytes(user));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to save user {user.UserName}");
            }
        }

        public List<UserEntity> ReadUsers()
        {
            var key = PrefixConstants.GetUsersReadKey();
            var keyBytes = Encoding.UTF8.GetBytes(key);
            List<UserEntity> users = new List<UserEntity>();
            try
            {
                List<byte[]> values = _database.GetAllStartingWith(keyBytes);
                foreach (var value in values)
                {
                    try
                    {
                        users.Add(JsonSerializer.Deserialize<UserEntity>(Encoding.UTF8.GetString(value)));
                    }
                    catch (Exception e)
                    {
                        _logger.Error(e, $"Failed to deserialize {Encoding.UTF8.GetString(value)} to UserEntity");
                    }
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to read users!");
            }

            return users;
        }

        public void RemoveUser(UserEntity user)
        {
            var userKey = PrefixConstants.GetUniqueUserKey(user.UserName);
            var keyBytes = Encoding.UTF8.GetBytes(userKey);
            try
            {
                _database.Delete(keyBytes);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to delete user '{user.UserName}'");
            }
        }

        public List<UserEntity> ReadUsersPage(int page, int pageSize)
        {
            var key = PrefixConstants.GetUsersReadKey();
            var keyBytes = Encoding.UTF8.GetBytes(key);
            List<UserEntity> users = new List<UserEntity>();
            try
            {
                List<byte[]> values = _database.GetPageStartingWith(keyBytes, page, pageSize);
                foreach (var value in values)
                {
                    try
                    {
                        users.Add(JsonSerializer.Deserialize<UserEntity>(Encoding.UTF8.GetString(value)));
                    }
                    catch (Exception e)
                    {
                        _logger.Error(e, $"Failed to deserialize {Encoding.UTF8.GetString(value)} to UserEntity");
                    }
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to read users!");
            }

            return users;
        }

        #endregion

        #region Telegram chats

        public List<byte[]> GetTelegramChatsList() => GetListOfBytes(_telegramChatIdsKey, "Failed to get telegram chats ids list");

        public TelegramChatEntity GetTelegramChat(byte[] chatId)
        {
            try
            {
                return _database.TryRead(chatId, out byte[] value)
                    ? JsonSerializer.Deserialize<TelegramChatEntity>(Encoding.UTF8.GetString(value))
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for telegram chat {new Guid(chatId)}");
            }

            return null;
        }

        #endregion

        #region Slack destinations

        public List<byte[]> GetSlackDestinationsList() => GetListOfBytes(_slackDestinationIdsKey, "Failed to get slack destinations ids list");

        public SlackDestinationEntity GetSlackDestination(byte[] id)
        {
            try
            {
                return _database.TryRead(id, out byte[] value)
                    ? JsonSerializer.Deserialize<SlackDestinationEntity>(Encoding.UTF8.GetString(value))
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for slack destination {new Guid(id)}");
            }

            return null;
        }

        #endregion

        #region Chats

        public List<byte[]> GetChatsList() => GetListOfBytes(_chatIdsKey, "Failed to get chats ids list");

        public ChatEntity GetChat(byte[] chatId)
        {
            try
            {
                return _database.TryRead(chatId, out byte[] value)
                    ? JsonSerializer.Deserialize<ChatEntity>(Encoding.UTF8.GetString(value))
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for chat {new Guid(chatId)}");
            }

            return null;
        }

        public void AddChat(ChatEntity chat)
        {
            try
            {
                _database.Put(chat.Id, JsonSerializer.SerializeToUtf8Bytes(chat));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add chat info for {chat.Id}");
            }
        }

        public void RemoveChat(byte[] chatId)
        {
            try
            {
                _database.Delete(chatId);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove info for chat {new Guid(chatId)}");
            }
        }

        public void AddChatToList(byte[] chatId)
        {
            try
            {
                var currentList = GetChatsList();

                if (!currentList.Any(existing => existing.SequenceEqual(chatId)))
                    currentList.Add(chatId);

                _database.Put(_chatIdsKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to add chat id to list");
            }
        }

        public void RemoveChatFromList(byte[] chatId)
        {
            try
            {
                var currentList = GetChatsList();

                currentList.RemoveAll(existing => existing.SequenceEqual(chatId));

                _database.Put(_chatIdsKey, JsonSerializer.SerializeToUtf8Bytes(currentList));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove chat id {chatId} from list");
            }
        }

        #endregion

        #region AlertTemplates

        public void AddAlertTemplateIdToList(byte[] id)
        {
            try
            {
                var ids = GetAllAlertTemplatesIds();

                if (!ids.Any(existingId => existingId.SequenceEqual(id)))
                {
                    ids.Add(id);
                    _database.Put(_alertTemplatesIdsKey, JsonSerializer.SerializeToUtf8Bytes(ids));
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add Alert template id {id} to list");
            }
        }

        public void AddAlertTemplate(AlertTemplateEntity entity)
        {
            try
            {
                _database.Put(entity.Id, JsonSerializer.SerializeToUtf8Bytes(entity, _options));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add alert template info for {entity.Id}");
            }
        }

        // Row overwrite for an EXISTING template whose storage failure must
        // be observable by the caller — unlike AddAlertTemplate above, which
        // logs and swallows. The #1409 schedule detach persists templates
        // through this member: a silently dropped write would leave the
        // stored entity with a dangling schedule id while memory moves on,
        // and the id would resurrect after a restart.
        public void UpdateAlertTemplate(AlertTemplateEntity entity) =>
            _database.Put(entity.Id, JsonSerializer.SerializeToUtf8Bytes(entity, _options));

        public void RemoveAlertTemplate(byte[] id)
        {
            try
            {

                var ids = GetAllAlertTemplatesIds();
                ids.RemoveAll(x => new Guid(x) == new Guid(id));
     
                _database.Put(_alertTemplatesIdsKey, JsonSerializer.SerializeToUtf8Bytes(ids));
                _database.Delete(id);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove Alert template by {id}");
            }
        }

        public List<byte[]> GetAllAlertTemplatesIds() => GetListOfBytes(_alertTemplatesIdsKey, "Failed to get all alert template Ids");


        public AlertTemplateEntity GetAlertTemplate(byte[] id)
        {
            try
            {
                return _database.TryRead(id, out byte[] value)
                       ? JsonSerializer.Deserialize<AlertTemplateEntity>(value)
                       : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for alert template {id}");
            }

            return null;
        }

        #endregion


        #region Alert Schedule
        public void AddAlertScheduleIdToList(byte[] id)
        {
            try
            {
                var ids = GetAllAlertScheduleIds();

                if (!ids.Any(existingId => existingId.SequenceEqual(id)))
                {
                    ids.Add(id);
                    _database.Put(_alertScheduleIdsKey, JsonSerializer.SerializeToUtf8Bytes(ids));
                }
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add alert schedule id {id} to list");
            }
        }

        public void AddAlertSchedule(AlertScheduleEntity entity)
        {
            try
            {
                _database.Put(entity.Id, JsonSerializer.SerializeToUtf8Bytes(entity, _options));
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to add alert schedule info for {entity.Id}");
            }
        }

        public void RemoveAlertSchedule(byte[] id)
        {
            try
            {

                var ids = GetAllAlertScheduleIds();
                ids.RemoveAll(x => new Guid(x) == new Guid(id));

                _database.Put(_alertScheduleIdsKey, JsonSerializer.SerializeToUtf8Bytes(ids));
                _database.Delete(id);
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to remove alert schedule by {id}");
            }
        }

        public List<byte[]> GetAllAlertScheduleIds() => GetListOfBytes(_alertScheduleIdsKey, "Failed to get all alert schedule Ids");


        public AlertScheduleEntity GetAlertSchedule(byte[] id)
        {
            try
            {
                return _database.TryRead(id, out byte[] value)
                       ? JsonSerializer.Deserialize<AlertScheduleEntity>(value)
                       : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read info for alert schedule {id}");
            }

            return null;
        }

        #endregion

        #region Api tokens

        // Key layout: "ApiToken_<tokenId>" rows hold ApiTokenEntity values, revocation
        // generations live under "ApiTokenGeneration_*". The prefixes differ after the
        // "ApiToken" stem, so the ReadAllApiTokens scan cannot pick generation rows up.
        // Unlike the neighboring regions, the Api token write paths (insert/rotate/put/
        // generation advances) do NOT swallow storage failures: they must be observable by
        // the caller so that a failed write leaves neither durable nor live state.
        // RemoveApiToken reports its outcome as a bool for the same reason — retention
        // must not unpublish a live record whose durable row may still exist. The boot
        // scan (ReadAllApiTokens) propagates scan failures for the fail-closed load.
        //
        // Token rows are serialized with the parameterless JsonSerializer overload ON
        // PURPOSE: the file's shared _options apply DefaultIgnoreCondition =
        // WhenWritingDefault, which would omit schema-shape fields carrying their type's
        // default value. A token row must be the exact, explicit image of its record so
        // the fail-closed load never judges a row on serializer-default artifacts.

        private const string ApiTokenPrefix = "ApiToken_";
        private const string ApiTokenGlobalGenerationKey = "ApiTokenGeneration_Global";
        private const string ApiTokenOwnerGenerationPrefix = "ApiTokenGeneration_Owner_";

        // Serializes the check-then-write token sequences inside the store boundary so that
        // an existence check and a write can never interleave from two threads.
        private readonly object _apiTokenLock = new();


        private static byte[] GetApiTokenKey(string tokenId) => Encoding.UTF8.GetBytes(ApiTokenPrefix + tokenId);


        // Persist-first creation primitive: the TokenId existence check and the row write run
        // under _apiTokenLock, never as an unlocked read plus Put. Returns false when the
        // TokenId already exists — the caller must discard the whole candidate and retry with
        // a completely new id/secret pair. Throws ServerDatabaseException on write failure,
        // leaving no durable state behind.
        public bool TryInsertApiToken(ApiTokenEntity entity)
        {
            // A null TokenId would write the bare "ApiToken_" prefix key, which the
            // ReadAllApiTokens scan then picks up — validate before touching the store.
            if (entity?.TokenId is null)
                throw new ArgumentException("API token insert requires a token id.", nameof(entity));

            lock (_apiTokenLock)
            {
                var key = GetApiTokenKey(entity.TokenId);

                if (_database.TryRead(key, out _))
                    return false;

                _database.Put(key, JsonSerializer.SerializeToUtf8Bytes(entity));

                return true;
            }
        }

        // Atomic rotation: writes the revoked predecessor and its replacement in a single
        // LevelDB batch so no reader can observe the pair half-rotated. Same collision and
        // failure contract as TryInsertApiToken.
        public bool TryRotateApiToken(ApiTokenEntity revokedOld, ApiTokenEntity replacement)
        {
            // Same bare-prefix-key hazard as insert: validate both rows before writing.
            if (revokedOld?.TokenId is null || replacement?.TokenId is null)
                throw new ArgumentException("API token rotation requires token ids on both rows.");

            lock (_apiTokenLock)
            {
                var replacementKey = GetApiTokenKey(replacement.TokenId);

                if (_database.TryRead(replacementKey, out _))
                    return false;

                _database.PutBatch(
                [
                    (GetApiTokenKey(revokedOld.TokenId), JsonSerializer.SerializeToUtf8Bytes(revokedOld)),
                    (replacementKey, JsonSerializer.SerializeToUtf8Bytes(replacement)),
                ]);

                return true;
            }
        }

        // Full-row update for lifecycle transitions (revoke, restrict). Propagates storage
        // failures: a silently dropped revocation would resurface after restart.
        public void PutApiToken(ApiTokenEntity entity)
        {
            // Same bare-prefix-key hazard as insert and removal.
            if (entity?.TokenId is null)
                throw new ArgumentException("API token update requires a token id.", nameof(entity));

            lock (_apiTokenLock)
            {
                _database.Put(GetApiTokenKey(entity.TokenId), JsonSerializer.SerializeToUtf8Bytes(entity));
            }
        }

        // Single-record read for the authentication path. A read or deserialize failure logs
        // and returns null, which the caller must treat as a failed (closed) authentication.
        public ApiTokenEntity GetApiToken(string tokenId)
        {
            try
            {
                // Span overload: no per-row string allocation, and a non-UTF8 row reaches
                // the JSON parser as bytes instead of silently becoming replacement chars.
                return _database.TryRead(GetApiTokenKey(tokenId), out byte[] value)
                    ? JsonSerializer.Deserialize<ApiTokenEntity>(value)
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to read API token by token id");
            }

            return null;
        }

        // Durable removal for retention. True means the row is gone from the store —
        // deleted, or already absent (LevelDB deletes are idempotent). False means the
        // removal failed and the row may still exist: the caller must NOT unpublish the
        // live record in that case, or the row would rejoin the authentication index
        // after the next restart.
        public bool RemoveApiToken(string tokenId)
        {
            // A null TokenId would target the bare "ApiToken_" prefix key.
            if (tokenId is null)
                throw new ArgumentException("API token removal requires a token id.", nameof(tokenId));

            try
            {
                lock (_apiTokenLock)
                {
                    _database.Delete(GetApiTokenKey(tokenId));
                }

                return true;
            }
            catch (Exception e)
            {
                _logger.Error(e, "Failed to remove API token by token id; the durable row may still exist");

                return false;
            }
        }

        // Full scan used to rebuild the in-memory authentication index at startup. The
        // scan itself propagates storage failures: an unreadable token region must fail
        // the whole index closed (an empty result is a fresh install, not a silent
        // outage). A corrupt individual record is skipped and logged; a skipped record
        // simply never authenticates. Returns the key's token id next to each record so
        // the loader can reject a row whose key does not match its payload TokenId —
        // such a row must never be republished, or a revocation written under the payload
        // id is silently undone on every restart.
        public List<(string KeyTokenId, ApiTokenEntity Entity)> ReadAllApiTokens()
        {
            var tokens = new List<(string KeyTokenId, ApiTokenEntity Entity)>();

            var pairs = _database.GetAllKeyValuePairsStartingWith(Encoding.UTF8.GetBytes(ApiTokenPrefix));

            foreach (var (key, value) in pairs)
            {
                try
                {
                    // Span overload: the boot scan must not allocate a string per row.
                    tokens.Add((Encoding.UTF8.GetString(key)[ApiTokenPrefix.Length..],
                        JsonSerializer.Deserialize<ApiTokenEntity>(value)));
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Failed to deserialize an ApiTokenEntity, record skipped");
                }
            }

            return tokens;
        }

        // Durable revocation generations. Missing state reads as 0 (fresh installation
        // baseline); corrupt state — unparsable or negative, the counter is monotonic
        // from 0 — throws so the caller can fail authentication closed. Advance persists
        // the new generation before it is published to authentication.

        public long GetGlobalRevocationGeneration() => ReadRevocationGeneration(ApiTokenGlobalGenerationKey);

        public long AdvanceGlobalRevocationGeneration()
        {
            lock (_apiTokenLock)
                return WriteRevocationGeneration(ApiTokenGlobalGenerationKey, ReadRevocationGeneration(ApiTokenGlobalGenerationKey) + 1);
        }

        public long GetOwnerRevocationGeneration(Guid ownerUserId) =>
            ReadRevocationGeneration(ApiTokenOwnerGenerationPrefix + ownerUserId);

        public long AdvanceOwnerRevocationGeneration(Guid ownerUserId)
        {
            var key = ApiTokenOwnerGenerationPrefix + ownerUserId;

            lock (_apiTokenLock)
                return WriteRevocationGeneration(key, ReadRevocationGeneration(key) + 1);
        }

        // Per-request security events, append-only. Key layout:
        // "ApiTokenSecurityEvent_<ticks:d19>_<eventId>" — the zero-padded ticks keep the
        // prefix scan chronological across the whole table, the event id keeps it
        // collision-free. Unlike the token rows these writes are fire-and-forget from a
        // bounded background queue (the sink decides volume and loss), so a failure logs
        // and surfaces to the sink's writer rather than the request path.
        private const string ApiTokenSecurityEventPrefix = "ApiTokenSecurityEvent_";


        public void PutApiTokenSecurityEvent(ApiTokenSecurityEventEntity entity)
        {
            if (entity is null)
                throw new ArgumentNullException(nameof(entity));

            var key = ApiTokenSecurityEventPrefix + entity.TimestampUtc.ToString("d19", CultureInfo.InvariantCulture) + "_" + entity.EventId;

            _database.Put(Encoding.UTF8.GetBytes(key), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public List<ApiTokenSecurityEventEntity> ReadApiTokenSecurityEvents()
        {
            var events = new List<ApiTokenSecurityEventEntity>();

            var pairs = _database.GetAllKeyValuePairsStartingWith(Encoding.UTF8.GetBytes(ApiTokenSecurityEventPrefix));

            foreach (var (_, value) in pairs)
            {
                try
                {
                    events.Add(JsonSerializer.Deserialize<ApiTokenSecurityEventEntity>(value));
                }
                catch (Exception e)
                {
                    _logger.Error(e, "Failed to deserialize an ApiTokenSecurityEventEntity, record skipped");
                }
            }

            return events;
        }

        // Retention primitive for the security-event table: removes up to `limit` events
        // whose timestamp is STRICTLY older than `ticksCutoffUtc` (the zero-padded d19
        // ticks make the key order chronological, so "older than the cutoff ticks" is a
        // prefix range ending just before prefix + cutoff-ticks; events AT the cutoff
        // tick survive). Returns the number of rows removed so the caller can log and
        // decide whether another bounded batch is due.
        public int RemoveApiTokenSecurityEventsBefore(long ticksCutoffUtc, int limit)
        {
            var exclusiveUpperBound = ApiTokenSecurityEventPrefix + ticksCutoffUtc.ToString("d19", CultureInfo.InvariantCulture);

            return _database.DeleteStartingWithBefore(
                Encoding.UTF8.GetBytes(ApiTokenSecurityEventPrefix),
                Encoding.UTF8.GetBytes(exclusiveUpperBound),
                limit);
        }

        private long ReadRevocationGeneration(string key)
        {
            if (!_database.TryRead(Encoding.UTF8.GetBytes(key), out byte[] value))
                return 0;

            // Invariant culture on both sides: a CurrentCulture change on the host must
            // never be able to turn durable generation state into the corruption path.
            if (!long.TryParse(Encoding.UTF8.GetString(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation) ||
                generation < 0)
                throw new ServerDatabaseException($"Corrupt revocation generation state under key {key}");

            return generation;
        }

        private long WriteRevocationGeneration(string key, long generation)
        {
            _database.Put(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(generation.ToString(CultureInfo.InvariantCulture)));

            return generation;
        }

        #endregion

        #region Dump passwords

        // Key layout: "DumpPasswords_<productId>" rows hold a ProductDumpPasswordsEntity (ADR-0022 point 13). No other key of
        // this database starts with the prefix: ids are lowercase guid strings and the other list keys are distinct words.
        // Unlike PutProduct, the writes propagate storage failures: a password change that did not land must fail the action,
        // not be logged and forgotten. Both are synced writes: a version answered as saved is on the disk, so a power loss
        // cannot take back a version an archive may already carry. Neither a log line nor an exception text here carries the entity or its value: the
        // product id names the row.
        //
        // Serialized with the parameterless JsonSerializer overload, as token rows are: the shared _options would omit
        // fields that carry their type's default value (a version's RetiredTicks, say).
        private const string DumpPasswordsPrefix = "DumpPasswords_";


        private static byte[] GetDumpPasswordsKey(Guid productId) => Encoding.UTF8.GetBytes(DumpPasswordsPrefix + productId.ToString());


        // A scan failure throws (the caller cannot tell an unreadable table from an empty one otherwise); a row that cannot be
        // parsed is not returned, is logged by its key, which names the product only, and its product is reported, so the
        // row is never taken for "no password" and overwritten.
        public DumpPasswordRows ReadAllDumpPasswords()
        {
            var entities = new List<ProductDumpPasswordsEntity>();
            var unreadable = new List<Guid>();

            foreach (var (key, value) in _database.GetAllKeyValuePairsStartingWith(Encoding.UTF8.GetBytes(DumpPasswordsPrefix)))
            {
                var keyText = Encoding.UTF8.GetString(key);
                var keyProductId = Guid.TryParse(keyText.AsSpan(DumpPasswordsPrefix.Length), out var parsedId) ? parsedId : Guid.Empty;

                try
                {
                    var entity = JsonSerializer.Deserialize<ProductDumpPasswordsEntity>(value);

                    // A row that parses but is not a row of its key's product, or holds no usable version, is unreadable
                    // as well: taking it for "no password" would let the next change overwrite it.
                    if (entity is not null && entity.ProductId == keyProductId && keyProductId != Guid.Empty &&
                        entity.Versions is { Count: > 0 } && entity.Versions.TrueForAll(v => v is not null && v.Version > 0 && !string.IsNullOrEmpty(v.Password)))
                    {
                        entities.Add(entity);
                        continue;
                    }
                }
                catch (Exception)
                {
                    // The exception itself is not logged: a parser message may quote a part of the row.
                }

                _logger.Error($"Failed to read the dump passwords row {keyText}: the row is kept as it is and the product's passwords are unavailable");

                if (keyProductId != Guid.Empty)
                    unreadable.Add(keyProductId);
            }

            return new DumpPasswordRows(entities, unreadable);
        }

        public void PutDumpPasswords(ProductDumpPasswordsEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            _database.PutSynced(GetDumpPasswordsKey(entity.ProductId), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveDumpPasswords(Guid productId) => _database.DeleteSynced(GetDumpPasswordsKey(productId));

        #endregion

        #region Product logs

        // Key layout (#2037): "ProductLogs_<productId>", "LogProductType_<type name>", "FolderLogTenant_<folderId>" and the
        // one "LogSettings_" row. Every key has a prefix no other key of this database starts with, and none is a bare guid
        // (the sensor-type walk takes those for sensors). Like the dump passwords: synced writes that propagate failures,
        // the parameterless serializer, and an unreadable row reported by its key and kept as it is.
        private const string ProductLogsPrefix = "ProductLogs_";
        private const string LogProductTypePrefix = "LogProductType_";
        private const string FolderLogTenantPrefix = "FolderLogTenant_";
        private static readonly byte[] LogSettingsKey = "LogSettings_"u8.ToArray();


        public ProductLogsRows<ProductLogsEntity> ReadAllProductLogs() =>
            ReadRows<ProductLogsEntity>(ProductLogsPrefix, (key, row) => row.ProductId != Guid.Empty && row.ProductId.ToString() == key);

        public void PutProductLogs(ProductLogsEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            if (entity.ProductId == Guid.Empty)
                throw new ArgumentException("A product's log model needs the product id.", nameof(entity));

            _database.PutSynced(Encoding.UTF8.GetBytes(ProductLogsPrefix + entity.ProductId), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveProductLogs(Guid productId) => _database.DeleteSynced(Encoding.UTF8.GetBytes(ProductLogsPrefix + productId));

        public ProductLogsRows<LogProductTypeEntity> ReadAllLogProductTypes() =>
            ReadRows<LogProductTypeEntity>(LogProductTypePrefix, (key, row) => !string.IsNullOrEmpty(row.Name) && row.Name == key);

        public void PutLogProductType(LogProductTypeEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            if (string.IsNullOrEmpty(entity.Name))
                throw new ArgumentException("A product type needs a name.", nameof(entity));

            _database.PutSynced(Encoding.UTF8.GetBytes(LogProductTypePrefix + entity.Name), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveLogProductType(string name) => _database.DeleteSynced(Encoding.UTF8.GetBytes(LogProductTypePrefix + name));

        public LogSettingsEntity ReadLogSettings() =>
            _database.TryRead(LogSettingsKey, out var value) ? JsonSerializer.Deserialize<LogSettingsEntity>(value) : null;

        public void PutLogSettings(LogSettingsEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            _database.PutSynced(LogSettingsKey, JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public ProductLogsRows<FolderLogTenantEntity> ReadAllFolderLogTenants() =>
            ReadRows<FolderLogTenantEntity>(FolderLogTenantPrefix, (key, row) => row.FolderId != Guid.Empty && row.FolderId.ToString() == key);

        public void PutFolderLogTenant(FolderLogTenantEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            if (entity.FolderId == Guid.Empty)
                throw new ArgumentException("A folder tenant needs the folder id.", nameof(entity));

            _database.PutSynced(Encoding.UTF8.GetBytes(FolderLogTenantPrefix + entity.FolderId), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveFolderLogTenant(Guid folderId) => _database.DeleteSynced(Encoding.UTF8.GetBytes(FolderLogTenantPrefix + folderId));

        // The sensors from logs (#2041): "LogTypeSensors_<type name>" per product type and the one "LogSensorState_" row.
        private const string LogTypeSensorsPrefix = "LogTypeSensors_";
        private static readonly byte[] LogSensorStateKey = "LogSensorState_"u8.ToArray();

        public ProductLogsRows<LogTypeSensorsEntity> ReadAllLogTypeSensors() =>
            ReadRows<LogTypeSensorsEntity>(LogTypeSensorsPrefix, (key, row) => !string.IsNullOrEmpty(row.TypeName) && row.TypeName == key);

        public void PutLogTypeSensors(LogTypeSensorsEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            if (string.IsNullOrEmpty(entity.TypeName))
                throw new ArgumentException("The log-based sensors need the name of their product type.", nameof(entity));

            _database.PutSynced(Encoding.UTF8.GetBytes(LogTypeSensorsPrefix + entity.TypeName), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveLogTypeSensors(string typeName) => _database.DeleteSynced(Encoding.UTF8.GetBytes(LogTypeSensorsPrefix + typeName));

        // The saved queries of a product type (#2043): "LogTypeQueries_<type name>".
        private const string LogTypeQueriesPrefix = "LogTypeQueries_";

        public ProductLogsRows<LogTypeQueriesEntity> ReadAllLogTypeQueries() =>
            ReadRows<LogTypeQueriesEntity>(LogTypeQueriesPrefix, (key, row) => !string.IsNullOrEmpty(row.TypeName) && row.TypeName == key);

        public void PutLogTypeQueries(LogTypeQueriesEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            if (string.IsNullOrEmpty(entity.TypeName))
                throw new ArgumentException("The saved queries need the name of their product type.", nameof(entity));

            _database.PutSynced(Encoding.UTF8.GetBytes(LogTypeQueriesPrefix + entity.TypeName), JsonSerializer.SerializeToUtf8Bytes(entity));
        }

        public void RemoveLogTypeQueries(string typeName) => _database.DeleteSynced(Encoding.UTF8.GetBytes(LogTypeQueriesPrefix + typeName));

        public LogSensorStateEntity ReadLogSensorState() =>
            _database.TryRead(LogSensorStateKey, out var value) ? JsonSerializer.Deserialize<LogSensorStateEntity>(value) : null;

        public void PutLogSensorState(LogSensorStateEntity entity)
        {
            ArgumentNullException.ThrowIfNull(entity);

            _database.PutSynced(LogSensorStateKey, JsonSerializer.SerializeToUtf8Bytes(entity));
        }


        // keyMatches: whether a parsed row is the row of its key (the key without the prefix); a row that is not is
        // unreadable too, so it is never taken for an absent one and overwritten.
        private ProductLogsRows<T> ReadRows<T>(string prefix, Func<string, T, bool> keyMatches) where T : class
        {
            var rows = new List<T>();
            var unreadable = new List<string>();

            foreach (var (key, value) in _database.GetAllKeyValuePairsStartingWith(Encoding.UTF8.GetBytes(prefix)))
            {
                var keyText = Encoding.UTF8.GetString(key);

                try
                {
                    var row = JsonSerializer.Deserialize<T>(value);

                    if (row is not null && keyMatches(keyText[prefix.Length..], row))
                    {
                        rows.Add(row);
                        continue;
                    }
                }
                catch (Exception)
                {
                    // Not logged: a parser message may quote a part of the row.
                }

                _logger.Error($"Failed to read the row {keyText}: the row is kept as it is");
                unreadable.Add(keyText);
            }

            return new ProductLogsRows<T>(rows, unreadable);
        }

        #endregion

        public void Compact()
        {
            _database.Compact();
        }

        public void Dispose() => _database.Dispose();

        private List<string> GetListOfKeys(byte[] key, string error)
        {
            try
            {
                return _database.TryRead(key, out byte[] value) ?
                    JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(value))
                    : new();
            }
            catch (Exception e)
            {
                _logger.Error(e, error);
            }

            return new();
        }

        private List<byte[]> GetListOfBytes(byte[] key, string error)
        {
            try
            {
                return _database.TryRead(key, out byte[] value) ?
                    JsonSerializer.Deserialize<List<byte[]>>(Encoding.UTF8.GetString(value))
                    : new();
            }
            catch (Exception e)
            {
                _logger.Error(e, error);
            }

            return new();
        }
    }

}
