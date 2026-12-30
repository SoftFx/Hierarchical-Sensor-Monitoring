using HSMDatabase.AccessManager;
using HSMCommon.Collections;
using HSMCommon.Constants;
using HSMCommon.Extensions;
using HSMCommon.Model;
using HSMCommon.TaskResult;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMSensorDataObjects.HistoryRequests;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.ApiObjectsConverters;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Confirmation;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Extensions;
using HSMServer.Core.Journal;
using HSMServer.Core.Managers;
using HSMServer.Core.Model;
using HSMServer.Core.Model.NodeSettings;
using HSMServer.Core.Model.Policies;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.Schedule;
using HSMServer.Core.SensorsUpdatesQueue;
using HSMServer.Core.StatisticInfo;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Threading;
using HSMServer.Core.TreeStateSnapshot;
using HSMServer.PathTemplates;
using NLog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SensorType = HSMCommon.Model.SensorType;


namespace HSMServer.Core.Cache
{
    public sealed partial class TreeValuesCache : ITreeValuesCache, IUpdateHandler, IAsyncDisposable
    {
        private class CachedValue
        {
            public IUpdatesQueue Queue { get; }

            public ProductModel Product { get; }

            public ConcurrentDictionary<string, BaseSensorModel> Sensors { get; } = new ConcurrentDictionary<string, BaseSensorModel>(StringComparer.Ordinal);

            // Old paths of moved sensors (#1718, ADR-0018): consulted only when
            // Sensors misses. Never shares a key with Sensors.
            public ConcurrentDictionary<string, BaseSensorModel> Aliases { get; } = new ConcurrentDictionary<string, BaseSensorModel>(StringComparer.Ordinal);


            public CachedValue(ProductModel product, IUpdateHandler updateHandler)
            {
                Product = product;
                Queue = new UpdatesQueue(product.DisplayName, updateHandler.ProcessRequest);
            }
        }

        private const string NotInitializedCacheError = "Cache is not initialized yet.";
        private const string NotExistingSensor = "Sensor with your path does not exist.";
        private const string ErrorProductNotFound = "Product doesn't exist.";
        private const string ErrorKeyNotFound = "Key doesn't exist.";

        private const string ErrorMasterKey =
            "Master key is invalid for this request because product is not specified.";

        public const int MaxHistoryCount = 50000;

        /// <summary>
        /// "Keep sensor history" and "Remove sensor after inactivity" of a new root
        /// product, and of a new folder (FolderModel). Three months since 2026-11-25;
        /// one month before.
        /// </summary>
        public const TimeInterval DefaultRetention = TimeInterval.ThreeMonths;

        private readonly static MigrationManager _migrator = new();

        private readonly ConcurrentDictionary<Guid, CachedValue> _cache = new();
        private readonly ConcurrentDictionary<Guid, BaseSensorModel> _sensorsById = new();
        private readonly ConcurrentDictionary<Guid, AccessKeyModel> _keys = new();
        private readonly ConcurrentDictionary<Guid, ProductModel> _tree = new();

        // #1864: the products whose history (or idle sensors) a calendar preset inherited from a folder has already
        // cleared in this process; the first such pass of a product says so in one line (see InheritedPresetCleared).
        private readonly ConcurrentDictionary<Guid, byte> _inheritedPresetHistoryCleared = new();
        private readonly ConcurrentDictionary<Guid, byte> _inheritedPresetSensorsRemoved = new();
        private readonly ConcurrentDictionary<Guid, AlertTemplateModel> _alertTemplates = new();
        private readonly ConcurrentDictionary<string, ProductModel> _productsByName = new(StringComparer.Ordinal);
        private readonly object _productsByNameLock = new();

        // The log names of products beyond their current names (#2037): one namespace with the root product names, so a
        // name belongs to one product. Guarded by _productsByNameLock, like _productsByName; the product-logs model claims
        // and releases its names through the methods below, and a rename keeps the old name here by itself.
        private readonly Dictionary<string, Guid> _logNameClaims = new(StringComparer.Ordinal);

        private readonly CDict<bool> _fileHistoryLocks = new(); // TODO: get file history should be fixed without this crutch

        // Refused registrations per (product, path) pair (#2009), for WarnRefusedRegistration: a path is
        // relative to its product, so the same path in two products is two senders, and a refusal has not
        // always a sensor to carry its counter (a table registration without a schema). Bounded: once about
        // MaxRefusedRegistrations pairs are counted no new pair is counted — the cap is approximate, the
        // check in WarnRefusedRegistration is not one step with the add — and a pair that keeps coming back
        // is never forgotten while it does: the refusals of the pairs past the cap share one counter. A pair
        // not refused for RefusedRegistrationExpiry frees its slot, so the cap counts CURRENT offenders, not
        // the pairs of the process's whole life.
        private readonly ConcurrentDictionary<(Guid ProductId, string Path), RefusedRegistrationState> _refusedRegistrations = new();

        // The refusals of the (product, path) pairs past the cap of _refusedRegistrations: counted together,
        // rate-limited the same way, so neither memory nor line count grows with the number of distinct
        // wrong registrations. Every rate-limited line carries the refusal that reached it as a sample, so
        // the shared counter still tells an operator what the pairs past the cap are refused for.
        private long _refusedRegistrationOverflow;

        // Test-visible (HSMServer.Core.Tests): the bounded-counter test fills exactly this many pairs.
        internal const int MaxRefusedRegistrations = 1024;

        // How long a pair that has stopped being refused keeps its slot in _refusedRegistrations: past this
        // window the slot is free for a current offender and the pair's next refusal is a first occurrence
        // again. In hours, so the cap measures offenders of the last day, not of the whole uptime. Tests do
        // not shrink it: they backdate the stamps (BackdateRefusedRegistrations).
        private static readonly TimeSpan RefusedRegistrationExpiry = TimeSpan.FromHours(24);

        private const int LogSampleSize = 10;

        // #1409: sensors per detach queue request — bounds one item's hold
        // time on a root product's queue; combined with the sequential
        // per-root chunk dispatch this lets ingestion interleave between
        // chunks instead of waiting out a whole-park detach.
        private const int DetachSensorsChunkSize = 100;
        // Cap on orphaned policy ids listed in the #1407 boot Warn: the first
        // boot after that fix plausibly sees many stale references at once.
        private const int MaxLoggedOrphanIds = 50;

        // Per-sweep cap on FAILING history-load retries (#1344): a whole-database outage latches
        // many sensors at once, and each retry is an inline LevelDB read in this serial loop
        // that throws while the database is still broken. Capped-out sensors stamp nothing, so
        // they stay due and the next sweep picks them up. Successful retries are deliberately
        // uncapped. Rationale: aicontext/features/server/overview.md.
        private const int MaxHistoryLoadRetriesPerSweep = 100;

        // Monotone dispatch order across ALL product queues (#1452), grown by
        // Interlocked.Increment at every order-witness stamp (the delivery
        // stamp of each value, the expiry stamp), so any two stamps are
        // strictly ordered in PROGRAM ORDER. A product's queue is
        // single-reader, so for two stamps taken on the SAME queue the later
        // one is always strictly greater; items on other queues interleave
        // increments that only widen the gaps, never reorder same-queue
        // stamps — the strictness the old wall-clock comparison lost across
        // pipeline stages.
        private long _dispatchSequence;

        private readonly Logger _logger = LogManager.GetLogger(nameof(TreeValuesCache));

        private readonly ConfirmationManager _confirmationManager = new();
        private readonly ScheduleManager _scheduleManager = new();

        private readonly Task _updateTask;
        private readonly CancellationTokenSource _cts = new();

        // The background history load of the sensors read at start (FillSensorsData). DisposeAsync stops it and waits
        // for it before it closes the database: a read still running on a closed LevelDB is a native use-after-free
        // that kills the process (the server-tests host crash of PR #1955, #1943 follow-up).
        private Task _fillSensorsDataTask = Task.CompletedTask;

        private readonly ITreeStateSnapshot _snapshot;
        private readonly IJournalService _journalService;
        private readonly IDatabaseCore _database;
        private readonly IAlertScheduleProvider _alertScheduleProvider;

        // The undo journal of change sets (#1570): entity-deletion cleanup
        // (entries of deleted nodes are dropped, their change sets go
        // partial). Optional for the mocked-cache harnesses.
        private readonly HSMServer.Core.ChangeSets.IChangeSetJournal _changeSetJournal;

        private readonly TimeSpan StateUpdatePeriod = TimeSpan.FromMinutes(1);
        private readonly TimeSpan StateUpdateStartDelay = TimeSpan.FromMinutes(2);

        public event Action<AccessKeyModel, ActionType> ChangeAccessKeyEvent;
        public event Action<BaseSensorModel, ActionType> ChangeSensorEvent;
        public event Action<ProductModel, ActionType> ChangeProductEvent;

        /// <summary>
        /// Raised after a root product took a new name or a new folder, on the product's
        /// queue, with the sensors of the product as the update saw them.
        /// </summary>
        public event Action<ProductModel, IReadOnlyList<BaseSensorModel>> RootProductNameOrFolderChangedEvent;

        public event Action<string, int, int> RequestProcessed;

        public event Action<AlertMessage> NewAlertMessageEvent;
        public event Action<FolderEventArgs> FillFolderChats;


        public int SensorsCount => _sensorsById.Count;


        public TreeValuesCache(IDatabaseCore database, ITreeStateSnapshot snapshot,
            IJournalService journalService, IAlertScheduleProvider alertScheduleProvider,
            HSMServer.Core.ChangeSets.IChangeSetJournal changeSetJournal = null)
        {
            _database = database;
            _snapshot = snapshot;

            _journalService = journalService;

            _alertScheduleProvider = alertScheduleProvider;

            _changeSetJournal = changeSetJournal;

            OpenTableBlockStore = () => _database.TableBlocks?.EnsureOpened();
            TableBlockSequence = () => _database.TableBlocks?.PeekNextSequence() ?? 0L;

            Initialize();

            _confirmationManager.NewMessageEvent += _scheduleManager.ProcessMessage;
            _scheduleManager.NewMessageEvent += SendAlertMessage;

            _updateTask = PeriodicTask.Run(UpdateCacheState, StateUpdateStartDelay, StateUpdatePeriod, _cts.Token, _logger);
        }


        public async ValueTask DisposeAsync()
        {
            _cts?.Cancel();

            // Stops between two sensors; the load of the sensor in progress ends before the database closes below.
            try
            {
                await _fillSensorsDataTask;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "The history load of the sensors failed");
            }

            if (_updateTask != null)
            {
                try
                {
                    await _updateTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    _logger.Warn("Update task timeout during disposal");
                }
            }

            // A queue that does not stop in time (UpdatesQueue waits 5 s, then throws TimeoutException) must not skip
            // the other queues and the close of the database below. What it still runs then meets a closed database:
            // ObjectDisposedException on a history read or a put that must land, a dropped write logged once per week.
            foreach (var queue in _cache.Values)
            {
                try
                {
                    await queue.Queue.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "An updates queue did not stop during disposal; the database is closed under it");
                }
            }

            _cts?.Dispose();

            _confirmationManager.NewMessageEvent -= _scheduleManager.ProcessMessage;
            _scheduleManager.NewMessageEvent -= SendAlertMessage;

            _database.Dispose();
        }


        public List<ProductModel> GetAllNodes()
        {
            return [.. _tree.Values];
        }

        public List<BaseSensorModel> GetSensors()
        {
            return [.. _sensorsById.Values];
        }

        public List<BaseSensorModel> GetSensors(string wildcard, SensorType? sensorType = null, Guid? folderId = null)
        {
            return [.. GetSensorsByWildcard(wildcard, sensorType, folderId)];
        }

        private IEnumerable<BaseSensorModel> GetSensorsByWildcard(string wildcard, SensorType? sensorType = null, Guid? folderId = null, Guid? productId = null)
        {
            PathTemplateConverter converter = new PathTemplateConverter();
            if (!converter.ApplyNewTemplate(wildcard, out string errors))
                return [];

            var result = _sensorsById.Values.Where(x => converter.IsMatch(x.FullPath));

            if (folderId != null)
                result = result.Where(x => x.Root.FolderId == folderId);

            if (sensorType.HasValue)
                result = result.Where(x => x.Type == sensorType.Value);

            if (productId.HasValue)
                result = result.Where(x => x.Root.Id == productId.Value);

            return result;
        }

        public List<AccessKeyModel> GetAccessKeys()
        {
            return [.. _keys.Values];
        }

        public async Task<ProductModel> AddProductAsync(string productName, Guid authorId, InitiatorInfo initiator = null,
            CancellationToken token = default)
        {
            var request = new AddProductRequest(productName, authorId);

            // Reserve the DisplayName atomically before touching _cache or
            // _tree. If two concurrent adds race on the same name, exactly
            // one wins; the other throws here, before any state mutation, so
            // no second root can land in _tree but go missing from
            // _productsByName (and thus from GetProducts()/GetProductByName()
            // until a restart rebuilds the index). Mirrors the rename
            // collision handling in UpdateProduct(ProductUpdate). Done here
            // rather than in AddProduct(ProductModel) because ProcessRequestAsync
            // swallows exceptions from the queue worker into TaskResult, which
            // AddProductAsync surfaces via the IsOk check below.
            //
            // Both failure modes throw InvalidOperationException for
            // consistency. AddProductAsync's signature returns ProductModel
            // (not TaskResult like UpdateProductAsync), so it cannot report a
            // graceful TaskResult error; callers like
            // ProductController.CreateProduct rely on the [UniqueValidation]
            // model-state check for the common duplicate case, and this
            // throw only fires in the TOCTOU race window.
            lock (_productsByNameLock)
            {
                if (_logNameClaims.ContainsKey(request.ProductModel.DisplayName))
                    throw new InvalidOperationException(
                        $"Cannot add root product '{productName}': name already in use as a log name of another product");

                if (!_productsByName.TryAdd(request.ProductModel.DisplayName, request.ProductModel))
                    throw new InvalidOperationException(
                        $"Cannot add root product '{productName}': name already in use by another root product");
            }

            if (!_cache.TryAdd(request.ProductModel.Id, new CachedValue(request.ProductModel, this)))
            {
                // ID collision (shouldn't happen with fresh GUIDs, but be
                // safe). Roll back the name reservation so a future add with
                // this name can succeed.
                lock (_productsByNameLock)
                    _productsByName.TryRemove(request.ProductModel.DisplayName, out _);
                throw new InvalidOperationException($"Cannot add root product '{productName}': id already in use");
            }

            var result = await ProcessRequestAsync(request.ProductModel.Id, request, token);
            if (!result.IsOk)
            {
                // The queue worker failed (DB write error, cancellation,
                // etc.) before the product entered _tree. Roll back both the
                // _cache entry and the name reservation — otherwise the name
                // stays permanently reserved for an unreachable product,
                // which is the inverse of the orphan this method prevents.
                _cache.TryRemove(request.ProductModel.Id, out _);
                lock (_productsByNameLock)
                    _productsByName.TryRemove(request.ProductModel.DisplayName, out _);
                throw new InvalidOperationException(
                    $"Cannot add root product '{productName}': {result.Error}");
            }

            // The tree-CRUD trace of the creation (#1588): journal-visible
            // only, no undo group (nothing to compensate — the delete is a
            // data purge by design).
            _journalService.AddRecord(new JournalRecordModel(request.ProductModel.Id,
                initiator ?? InitiatorInfo.System)
            {
                Enviroment = "Create product",
                PropertyName = "product",
                NewValue = request.ProductModel.FullPath,
                Kind = JournalKinds.TreeCrud,
                ProductId = request.ProductModel.Id.ToString(),
            });

            return request.ProductModel;
        }

        private void UpdateProduct(ProductModel product)
        {
            _database.UpdateProduct(product.ToEntity());
            ChangeProductEvent?.Invoke(product, ActionType.Update);
        }

        public TaskResult UpdateDisabledSensorGroups(Guid productId, IEnumerable<string> disabled)
        {
            if (!_tree.TryGetValue(productId, out var product))
                return TaskResult.FromError("Product not found.");

            product.UpdateDisabledSensorGroups(disabled);
            // Route through UpdateProduct so ChangeProductEvent fires — otherwise the tree view-model
            // keeps its stale (by-reference) DisabledSensorGroups set and the Edit Product checkboxes
            // show outdated state until the next unrelated product update.
            UpdateProduct(product);
            return TaskResult.Ok;
        }

        public bool TryGetProduct(Guid productId, out ProductModel product)
        {
            return _tree.TryGetValue(productId, out product);
        }

        public bool TryGetProduct(string productId, out ProductModel product)
        {
            product = null;

            if (string.IsNullOrWhiteSpace(productId))
                return false;

            if (Guid.TryParse(productId, out var id))
                return TryGetProduct(id, out product);

            return false;
        }

        public async Task<TaskResult> UpdateProductAsync(ProductUpdate request, CancellationToken token)
        {
            var product = GetProduct(request.Id);

            if (product == null)
                return TaskResult.FromError(ErrorProductNotFound);

            // Answered here, before the queue: the handler's own check throws,
            // which the queue logs as an error.
            if (RenameRefusal(product, request) is { } refusal)
                return TaskResult.FromError(refusal);

            if (product.IsRoot && request.Name is { } newName && newName != product.DisplayName &&
                GetNameHolder(newName) is { } holder && holder != product.Id)
                return TaskResult.FromError($"Cannot rename '{product.DisplayName}' to '{newName}': the name is already in use by another product " +
                                            "(as its name or as one of its log names).");

            if (!product.IsRoot)
                product = product.Root;

            return await ProcessRequestAsync(product.Id, request, token);
        }


        // Why a ProductUpdate may not change the node's name, or null.
        //
        // A node below the root is never renamed. Its name is a segment of the
        // path of every sensor under it, and the ingestion index
        // (CachedValue.Sensors) and the aliases are keyed by those paths: a
        // rename that only changed DisplayName left the index on the old
        // paths until the next restart rebuilt it from the new ones, so the
        // old path kept feeding the renamed sensors, the new path created a
        // second sensor with the same name in the same node, and after the
        // restart the old path created a new node. Renaming a node means
        // moving its sensors (MoveSensorAsync, which leaves an alias at each
        // old path); nodes themselves are never moved (ADR-0018).
        //
        // A root's name is no part of the root-relative paths the index and
        // the aliases are keyed by, so a root rename leaves them valid. Two
        // root renames are refused: to an empty name, which would leave the
        // root in _productsByName under its old name, and of the
        // self-monitoring product, which the server's own collector finds by
        // its name at every start and creates anew when the name is gone
        // (DataCollectorWrapper): a rename would split its history at the
        // next restart.
        private static string RenameRefusal(ProductModel product, ProductUpdate update)
        {
            if (update.Name is null || update.Name == product.DisplayName)
                return null;

            if (string.IsNullOrWhiteSpace(update.Name))
                return $"Cannot rename '{product.FullPath}': the name is empty.";

            if (!product.IsRoot)
                return $"Cannot rename node '{product.FullPath}' to '{update.Name}': only a root product can be renamed, " +
                       "a node's name is part of its sensors' paths. Move the sensors to the new path instead.";

            if (product.DisplayName == CommonConstants.SelfMonitoringProductName)
                return $"Cannot rename '{product.DisplayName}': it is the server's self-monitoring product, " +
                       "which the server finds by this name at every start.";

            return null;
        }

        private void UpdateProduct(ProductUpdate update)
        {
            if (!_tree.TryGetValue(update.Id, out ProductModel product))
                return;

            if (RenameRefusal(product, update) is { } refusal)
                throw new InvalidOperationException(refusal);

            var oldName = product.DisplayName;
            var oldFolder = product.FolderId;

            // Whether the product takes the name is the model's decision: the
            // change-ownership rule of a node property (ProductModel.Update)
            // keeps a name a higher-priority initiator set. Re-keying the
            // by-name index ahead of that decision listed a product under a
            // name it did not get, lost it under the name it kept and left the
            // declined name reserved. A rename the rule declines therefore
            // reserves nothing; the rest of the update is applied.
            var requestedName = product.IsRoot && !string.IsNullOrEmpty(update.Name) && oldName != update.Name && product.AcceptsRename(update.Initiator)
                ? update.Name
                : null;

            // The requested name is reserved before anything changes, so a name
            // another root holds refuses the whole update. The old name is
            // released only after the model has the new one, and the index is
            // settled by the name the model ended up with, not by the forecast
            // above: at every instant the index holds the product under its
            // current name.
            if (requestedName is not null)
            {
                lock (_productsByNameLock)
                {
                    if (_logNameClaims.TryGetValue(requestedName, out var holder) && holder != product.Id)
                        throw new InvalidOperationException(
                            $"Cannot rename root product {product.Id} from '{oldName}' to '{requestedName}': target name already in use as a log name of another product");

                    if (!_productsByName.TryAdd(requestedName, product))
                        throw new InvalidOperationException(
                            $"Cannot rename root product {product.Id} from '{oldName}' to '{requestedName}': target name already in use");
                }
            }

            try
            {
                product.Update(update);
            }
            finally
            {
                if (requestedName is not null)
                {
                    var renamed = product.DisplayName == requestedName;
                    var nameToRelease = renamed ? oldName : requestedName;

                    lock (_productsByNameLock)
                    {
                        _productsByName.TryRemove(new KeyValuePair<string, ProductModel>(nameToRelease, product));

                        // A product with logs in use already holds its own name as a log name (#2037): that claim stays
                        // through the rename, so no other product can take the old name in between, and the product-logs
                        // model records it as a former name. Any other product's old name is free from here on.
                    }
                }
            }

            _database.UpdateProduct(product.ToEntity());

            try
            {
                NotifyAboutProductChange(product);
            }
            finally
            {
                // Required work, not a notification: a subscriber that throws
                // above must not leave the sensors on the templates of the old
                // name or the old folder.
                if (product.IsRoot && (product.DisplayName != oldName || product.FolderId != oldFolder))
                    FollowRootNameOrFolderChange(product, oldName, oldFolder);
            }
        }

        // Alert templates and dashboard panel subscriptions match a sensor by
        // its full path and by the folder of its root. A root's name is the
        // first segment of the full path of every sensor under it, and its
        // folder is the folder of all of them, so a product update that
        // changes either changes the match for every sensor of the product at
        // once. The sensors are treated as a moved sensor is (#1718 decision
        // 5): as if the product had always had this name and this folder.
        // Otherwise the sensors already there keep the templates of the old
        // name or folder and miss those of the new one, next to sensors
        // created afterwards that get the new one's.
        //
        // Runs inside the update, on the product's own queue, which owns the
        // policies of every sensor here: no value of the product is evaluated
        // between the change and the re-evaluation, and the update returns
        // when it is over. The queue is held for as long as it takes (every
        // sensor of the product against every template).
        private void FollowRootNameOrFolderChange(ProductModel root, string oldName, Guid? oldFolder)
        {
            List<BaseSensorModel> sensors;

            // A sensor being moved in is in the tree before its move is
            // complete; under the lock only complete moves are seen.
            lock (_treeStructureLock)
                sensors = [.. root.GetAllSensors()];

            if (!_alertTemplates.IsEmpty)
            {
                foreach (var sensor in sensors)
                {
                    try
                    {
                        ReevaluateTemplates(sensor);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, $"Template re-evaluation of sensor {sensor.Id} failed after the name or folder change of product {root.Id}");
                    }
                }
            }

            _logger.Info($"Root product name or folder changed: Id = {root.Id}, Name = '{oldName}' -> '{root.DisplayName}', " +
                         $"Folder = {oldFolder} -> {root.FolderId}, Sensors = {sensors.Count}");

            // One subscriber (a dashboard) that fails does not cost the others
            // their turn. They get the sensors captured above, not the live tree.
            foreach (var subscriber in RootProductNameOrFolderChangedEvent?.GetInvocationList() ?? [])
            {
                try
                {
                    ((Action<ProductModel, IReadOnlyList<BaseSensorModel>>)subscriber).Invoke(root, sensors);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"A subscriber failed on the name or folder change of product {root.Id}");
                }
            }
        }

        // Every table sensor in the subtree of a node.
        private static List<TableSensorModel> TableSensorsIn(ProductModel node)
        {
            var tables = new List<TableSensorModel>();

            void Visit(ProductModel n)
            {
                foreach (var (_, sensor) in n.Sensors)
                    if (sensor is TableSensorModel table)
                        tables.Add(table);

                foreach (var (_, child) in n.SubProducts)
                    Visit(child);
            }

            Visit(node);
            return tables;
        }

        // Tells the batch store (#1850 part 4d) that the entities of marked table sensors and root products left the database:
        // the merge job acts on a mark of this run only then (a crash in between would bring the entity back). In memory.
        private void ConfirmTableRemoval(IReadOnlyCollection<Guid> sensors, IReadOnlyCollection<Guid> products)
        {
            if ((sensors.Count == 0 && products.Count == 0) || _database.TableBatches is not { } batches)
                return;

            try
            {
                // Only what the environment database no longer holds: its deletes are logged and swallowed when they fail,
                // so a removal that "returned" may have left the entity, which comes back at the next start.
                batches.ConfirmRemoved(sensors.Where(id => !_database.EntityExists(id)).ToList(), products.Where(id => !_database.EntityExists(id)).ToList());
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The removal of the stored rows of table sensors and products could not be confirmed; it is made after the next restart: {ex.Message}");
            }
        }

        // Records in the batch store (#1850 part 4d) that the stored rows of table sensors (with their root products,
        // Guid.Empty when not known) and of root products are to be deleted, before the tree removes them. A record that
        // cannot be written is logged and the removal goes on (it must not make anything come back): the rows are then
        // kept, and the merge job reports them as orphan placements.
        private void MarkTableRemoval(IReadOnlyCollection<(Guid Product, Guid Sensor)> sensors, IReadOnlyCollection<Guid> products)
        {
            if ((sensors.Count == 0 && products.Count == 0) || _database.TableBatches is not { } batches)
                return;

            try
            {
                batches.MarkRemoved(sensors, products);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The removal of the stored rows of table sensors [{string.Join(", ", sensors.Select(s => s.Sensor))}] and products " +
                                  $"[{string.Join(", ", products)}] could not be recorded; the removal goes on, their rows are kept and reported as orphan " +
                                  $"table placements: {ex.Message}");
            }
        }

        public async Task RemoveProductAsync(Guid productId, InitiatorInfo initiator = null, CancellationToken token = default)
        {
            var product = GetProduct(productId);
            if (product != null)
            {
                if (!product.IsRoot)
                    product = product.Root;

                await ProcessRequestAsync(product.Id, new RemoveProductRequest(productId, initiator), token);
            }
        }

        private void RemoveProduct(RemoveProductRequest request)
        {
            // #1570 deletion cleanup: the whole subtree purges in ONE journal
            // pass (every removed node's id collected here) — a per-node
            // purge would rescan and deserialize every change set once
            // per sensor of the deleted tree, under the journal-wide lock.
            List<Guid> purgedEntityIds = [];
            // The sensors whose entities left the database (#1850 part 4d: their table removals are confirmed).
            List<Guid> removedSensors = [];

            void RemoveProduct(Guid productId, InitiatorInfo initiator)
            {
                if (!_tree.Remove(productId, out var product))
                    return;

                foreach (var (subProductId, _) in product.SubProducts)
                    RemoveProduct(subProductId, initiator);

                foreach (var (sensorId, _) in product.Sensors)
                    if (RemoveSensor(sensorId, initiator, product.Parent?.Id, purgeIds: purgedEntityIds, tableMarked: true))
                        removedSensors.Add(sensorId);

                RemoveBaseNodeSubscription(product);

                _logger.Info($"Node removed: Id = {product.Id}, Name = {product.DisplayName}, Path = {product.Path}, RootId = {product.Root?.Id}, RootName = {product.RootProductName}, Created = {product.CreationDate}, Settings = {product.Settings.SelfDestroy}");

                product.Parent?.SubProducts.TryRemove(productId, out _);
                _database.RemoveProduct(product.Id.ToString());

                purgedEntityIds.Add(product.Id);

                foreach (var (id, _) in product.AccessKeys)
                    RemoveAccessKey(id);

                ChangeProductEvent?.Invoke(product, ActionType.Delete);
            }


            try
            {
                if (TryGetProduct(request.Id, out var product))
                {
                    if (product.IsRoot)
                    {
                        lock (_productsByNameLock)
                            _productsByName.TryRemove(product.DisplayName, out _);
                    }

                    // The stored table rows of the subtree (#1850 part 4d), recorded in one write before anything leaves the
                    // tree: its table sensors, and a root product itself (its folder of batches and its blocks go whole; its
                    // sensors' marks then go with it, and they stand alone when the product's own removal did not complete).
                    // A root product is marked only when it has table sensors or the table store exists on disk (it may hold
                    // rows of its table sensors removed before): a server that never had a table sensor writes no record, so
                    // a product removal does not create the table store and the merge job does not open it.
                    var root = product.IsRoot ? product.Id : product.Root?.Id ?? Guid.Empty;
                    var tables = TableSensorsIn(product);
                    Guid[] tableProducts = product.IsRoot && (tables.Count > 0 || _database.TableBlocks?.Exists == true) ? [product.Id] : [];
                    MarkTableRemoval(tables.Select(t => (root, t.Id)).ToList(), tableProducts);

                    RemoveProduct(request.Id, request.InitiatorInfo);

                    // Confirmed only for an entity the database no longer holds (a removal that failed stays unconfirmed:
                    // the merge job deletes nothing for it in this run, and after a restart it acts by whether the entity
                    // loaded).
                    ConfirmTableRemoval(tables.Select(t => t.Id).Where(removedSensors.Contains).ToList(), tableProducts);

                    RemoveProductFromCache(product);

                    PurgeChangeSets(purgedEntityIds);

                    // The tree-CRUD trace of the deletion (#1588): one record
                    // for the whole request, keyed by the SURVIVING parent
                    // (the removed subtree's own records would be keyed by
                    // dead ids) and stamped with the ROOT product — the id
                    // the product filter and the sight checks resolve.
                    // Journal-visible only — a product deletion irreversibly
                    // purges data, there is no rollback by design.
                    _journalService.AddRecord(new JournalRecordModel(product.Parent?.Id ?? product.Id,
                        request.InitiatorInfo)
                    {
                        Enviroment = "Remove node",
                        PropertyName = "product",
                        OldValue = product.FullPath,
                        Kind = JournalKinds.TreeCrud,
                        ProductId = (product.Root ?? product).Id.ToString(),
                    });

                    if (!product.IsRoot)
                        UpdateProduct(product.Parent);
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex);
            }
        }

        public async Task RunSensorsSelfDestroyAsync(CancellationToken token = default)
        {
            _logger.Info("Start sensors sefl destroy");

            var sensors = GetSensors();
            var removed = 0;
            var notRemoved = 0;
            var deferred = 0;
            var deferredSample = new List<Guid>(LogSampleSize);
            var failedLoadCount = 0;
            var failedLoadSample = new List<Guid>(LogSampleSize);
            var failedSweep = 0;
            var loadRetries = 0;
            var cappedOut = false;
            var retryRestored = 0;
            var retryRestoredSample = new List<Guid>(LogSampleSize);

            static void Sample(List<Guid> sample, Guid id)
            {
                if (sample.Count < LogSampleSize)
                    sample.Add(id);
            }

            // #1570: one purge collector for the whole sweep — every removed
            // sensor's undo records purge in a single journal pass at the end,
            // not one full rescan per sensor under the journal-wide lock.
            // The finally guarantees the purge even when the sweep breaks on
            // cancellation or an unexpected throw.
            var purgedSensorIds = new List<Guid>();

            // #1864: the removals due to a calendar preset inherited from a folder, per root product.
            var removedByInheritedPreset = new Dictionary<Guid, (ProductModel Product, int Count, TimeIntervalModel Preset)>();

            try
            {
                foreach (var sensor in sensors)
                {
                    if (token.IsCancellationRequested)
                        break;

                    // Same isolation as CheckSensorHistory: one throwing sensor (e.g.
                    // TimeIntervalModel.GetShiftedTime's NotImplementedException on a legacy
                    // Interval value) must not skip the destruction check for every later sensor.
                    try
                    {
                        // Self-sufficiency: CheckSensorsHistoryAsync only reaches sensors present in
                        // a CachedValue, and sensors lost to a product-name or sensor-path collision
                        // are not. Initialize them here (the load was never attempted — the failed-
                        // load latch case is handled by the bounded retry below). The Initialize()-
                        // inside-ShouldDestroy() objection does not apply: this is the maintenance
                        // sweep, where policy evaluation belongs.
                        if (sensor.SelfDestroyIsActive && !sensor.IsHistoryLoaded && !sensor.HistoryLoadFailed)
                            sensor.Initialize();

                        // #1344: without a retry, one transient LevelDB error during a lazily
                        // triggered load disables self-destroy for the sensor until restart. The
                        // maintenance sweep is the safe place to rerun it; the per-value paths
                        // never retry (#1296), and RetryFailedHistoryLoad's own backoff bounds the
                        // rate per sensor.
                        // else if: a sensor this iteration just Initialize()d must not be retried in
                        // the same breath. (The wider same-tick hazard — CheckSensorsHistoryAsync's
                        // eager Initialize() one await earlier — is held off by the backoff, which
                        // measures the first retry from the failed load itself.)
                        // The clock is read per sensor, not snapshotted for the sweep: a sensor whose
                        // lazy Initialize() fails WHILE this loop runs stamps its attempt clock from
                        // the real clock, and a snapshot taken before that would read as "overdue"
                        // and retry back-to-back against the database that just failed it.
                        else if (sensor.SelfDestroyIsActive && sensor.HistoryLoadFailed)
                        {
                            // Only Failed is charged: Suppressed did no database work, and Loaded is
                            // an ordinary read pair that must not throttle recovery.
                            if (loadRetries >= MaxHistoryLoadRetriesPerSweep)
                                cappedOut = true;
                            else if (sensor.RetryFailedHistoryLoad(DateTime.UtcNow) is HistoryLoadRetryResult.Failed)
                                loadRetries++;
                        }

                        if (sensor.ShouldDestroy())
                        {
                            // Read before the removal detaches the sensor from its product.
                            var selfDestroy = sensor.Settings.SelfDestroy.Value;
                            var root = sensor.Root;

                            await RemoveSensorAsync(sensor.Id, InitiatorInfo.AsSystemInfo("Clean up"), parentId: null,
                            token: token, purgeIds: purgedSensorIds);

                            // RemoveSensorAsync discards its TaskResult and the handler swallows throws,
                            // so verify: a sensor still present after the call failed to delete and is
                            // retried silently every hour — count attempts and successes separately.
                            // Cancellation is not a removal failure.
                            if (token.IsCancellationRequested)
                                break;
                            if (TryGetSensorById(sensor.Id, out _))
                                notRemoved++;
                            else
                            {
                                removed++;

                                if (selfDestroy.FolderPreset is not null && root is not null)
                                {
                                    var count = removedByInheritedPreset.TryGetValue(root.Id, out var counted) ? counted.Count : 0;
                                    removedByInheritedPreset[root.Id] = (root, count + 1, counted.Preset ?? selfDestroy);
                                }
                            }
                        }
                        // Count only sensors the sweep could act on: SelfDestroy is None (the default)
                        // for most of the tree, and for those a failed load changes nothing.
                        else if (sensor.SelfDestroyIsActive)
                        {
                            if (sensor.HistoryLoadFailed)
                            {
                                failedLoadCount++;
                                Sample(failedLoadSample, sensor.Id);
                            }
                            else if (!sensor.IsHistoryLoaded)
                            {
                                deferred++;
                                Sample(deferredSample, sensor.Id);
                            }
                            else if (sensor.HistoryRestoredByRetry)
                            {
                                retryRestored++;
                                Sample(retryRestoredSample, sensor.Id);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failedSweep++;
                        _logger.Error(ex, $"Self destroy check failed for [{sensor.Id}][{sensor.FullPath}]");
                    }
                }
            }
            finally
            {
                if (purgedSensorIds.Count > 0)
                    PurgeChangeSets(purgedSensorIds);
            }

            foreach (var (_, (product, count, preset)) in removedByInheritedPreset)
                InheritedPresetCleared(_inheritedPresetSensorsRemoved, product, $"{count} idle sensor(s) removed by 'Remove sensor after inactivity' {preset}");

            _logger.Info($"Stop sensors self destroy: removed {removed} of {sensors.Count}, deferred {deferred} self-destroy-enabled (history not loaded), not removed {notRemoved}, failed {failedSweep}");

            // Beyond the registration race between the two awaits, a deferred sensor is a
            // permanently uninitialized one (a sensor lost to a product-name or sensor-path
            // collision, or one whose Initialize() here threw). Same severity as the failed-load
            // case: self-destroy is off until restart either way.
            if (deferred > 0)
                _logger.Warn($"Sensors self destroy deferred for {deferred} self-destroy-enabled sensor(s) — never initialized — {string.Join(", ", deferredSample)}{(deferred > deferredSample.Count ? ", ..." : string.Empty)}");

            // Not "deferred": until the bounded retry succeeds, self-destroy stays off for these
            // sensors. Separate from the Info line so operators can alert on it; the id sample
            // makes the alert diagnosable without grepping hours-old init logs. The retried count
            // is attempts that reached the database and failed again; zero means every failed
            // sensor is waiting out its backoff. Whether the cap bound this sweep is spelled out
            // rather than left for an operator to infer from the constant.
            if (failedLoadCount > 0)
            {
                // cappedOut, not loadRetries == cap: the budget can be exhausted by the last
                // failing sensor in the enumeration, with nothing actually deferred.
                var capped = cappedOut
                    ? $", cap {MaxHistoryLoadRetriesPerSweep} reached — remaining sensors deferred to the next sweep"
                    : string.Empty;

                _logger.Warn($"Sensors self destroy disabled after failed history load for {failedLoadCount} sensor(s) (bounded retry in progress, {loadRetries} retried this sweep{capped}, #1344) — {string.Join(", ", failedLoadSample)}{(failedLoadCount > failedLoadSample.Count ? ", ..." : string.Empty)}");
            }

            // A successful retry restores only the activity floor, so such a sensor decides
            // self-destroy again while LastValue, Status, IsExpired and its TTL clocks stay
            // unset until it reports. Without this line it would simply vanish from the
            // failed-load warning above and stay silently degraded — for a quiet sensor with a
            // long self-destroy interval, potentially for weeks.
            if (retryRestored > 0)
                _logger.Warn($"History restored by retry but cache still empty for {retryRestored} sensor(s) (#1344) — {string.Join(", ", retryRestoredSample)}{(retryRestored > retryRestoredSample.Count ? ", ..." : string.Empty)}");

            if (notRemoved > 0 && !token.IsCancellationRequested)
                _logger.Warn($"{notRemoved} sensor(s) due for destruction were not removed (removal failed) and will be retried next sweep");

            // Aliases of moved sensors expire by the same SelfDestroy interval
            // (#1718); their pass is isolated so a failure cannot hide the
            // sensor sweep's own report above.
            try
            {
                await RunAliasMaintenanceAsync(token);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Sensor alias sweep failed");
            }
        }

        public async Task RunProductsSelfDestroyAsync(CancellationToken token = default)
        {
            _logger.Info("Start product self destroy");

            var products = GetProducts();

            var removed = 0;
            foreach (var product in products)
            {
                if (token.IsCancellationRequested)
                    break;

                await ClearEmptyNodesAsync(product, token);
                removed++;
            }

            _logger.Info($"Stop product self destroy: removed {removed} of {products.Count}");
        }


        public ProductModel GetProduct(Guid id)
        {
            return _tree.GetValueOrDefault(id);
        }

        public ProductModel GetProductByName(string name)
        {
            _productsByName.TryGetValue(name, out var product);
            return product;
        }

        public bool TryGetProductByName(string name, out ProductModel product)
        {
            return _productsByName.TryGetValue(name, out product);
        }

        public Guid? GetNameHolder(string name)
        {
            if (name is null)
                return null;

            lock (_productsByNameLock)
            {
                if (_productsByName.TryGetValue(name, out var product))
                    return product.Id;

                return _logNameClaims.TryGetValue(name, out var holder) ? holder : null;
            }
        }

        public bool TryClaimLogName(string name, Guid productId, out Guid holder)
        {
            ArgumentNullException.ThrowIfNull(name);

            lock (_productsByNameLock)
            {
                if (_productsByName.TryGetValue(name, out var product) && product.Id != productId)
                {
                    holder = product.Id;
                    return false;
                }

                if (_logNameClaims.TryGetValue(name, out holder) && holder != productId)
                    return false;

                _logNameClaims[name] = productId;
                holder = productId;
                return true;
            }
        }

        public void ReleaseLogName(string name, Guid productId)
        {
            if (name is null)
                return;

            lock (_productsByNameLock)
                if (_logNameClaims.TryGetValue(name, out var holder) && holder == productId)
                    _logNameClaims.Remove(name);
        }

        public IReadOnlyDictionary<string, Guid> GetLogNameClaims()
        {
            lock (_productsByNameLock)
                return new Dictionary<string, Guid>(_logNameClaims, StringComparer.Ordinal);
        }

        public bool TryGetProductNameById(Guid id, out string name)
        {
            name = string.Empty;
            if (TryGetProduct(id, out var product))
            {
                name = product.DisplayName;
                return true;
            }

            return false;
        }

        /// <returns>list of root products (without parent)</returns>
        public List<ProductModel> GetProducts()
        {
            // Distinct: while a root is being renamed, both its old and its
            // requested name find it (UpdateProduct(ProductUpdate)).
            return [.. _productsByName.Values.Distinct()];
        }


        public bool TryCheckKeyWritePermissions(Guid key, string[] parts, out string message) =>
            TryCheckKeyWritePermissions(key, parts, aliasPath: null, valueType: null, out message);

        // The check of a VALUE's key. A value sent to a moved sensor's old path (#1718)
        // lands in that sensor through its alias: the sensor exists, so the key needs no
        // right to add one, and a blocked sensor refuses the value as it does on its own
        // path. A value of another type is not the moved sensor's — it displaces the alias
        // and creates a sensor — so it is checked as a value for a missing sensor.
        private bool TryCheckValueKeyWritePermissions(AddSensorValueRequest request, out string message) =>
            TryCheckKeyWritePermissions(request.Key, request.PathParts, request.Path, request.BaseValue.Type, out message);

        private bool TryCheckKeyWritePermissions(Guid key, string[] parts, string aliasPath, SensorType? valueType, out string message)
        {

            if (!TryCheckProductKey(key, out var product, out message))
                return false;

            var accessKey = GetAccessKeyModel(key);

            if (!accessKey.IsValid(KeyPermissions.CanSendSensorData, out message))
                return false;

            var sensorChecking = TryGetSensor(parts, product, accessKey, out var sensor, out message);

            if (sensor is null && aliasPath is not null && TryPeekAlias(product.Id, aliasPath, out var moved) && moved.Type == valueType)
            {
                sensor = moved;
                sensorChecking = true;
                message = string.Empty;
            }

            if (sensor?.State == SensorState.Blocked)
            {
                message = $"Sensor {sensor.RootProductName}{sensor.Path} is blocked.";
                return false;
            }

            return sensorChecking;
        }

        public void SetLastKeyUsage(Guid key, string ip)
        {
            if (!TryGetKey(key, out var keyModel, out _))
                return;

            var usageTime = DateTime.UtcNow;

            keyModel.UpdateUsageInfo(ip, usageTime);
            _snapshot.Keys[key].Update(ip, usageTime);

            ChangeAccessKeyEvent?.Invoke(keyModel, ActionType.Update);
        }

        public bool TryGetKey(Guid id, out AccessKeyModel key, out string message)
        {

            key = _keys.TryGetValue(id, out var keyModel) ? keyModel : AccessKeyModel.InvalidKey;

            if (!key.IsValidState(out message))
                return false;

            if (!key.IsMaster)
                return true;

            message = ErrorMasterKey;
            return false;
        }

        public bool TryGetRootProduct(Guid id, out ProductModel product, out string error)
        {
            var ok = TryGetProduct(id, out product) && product.IsRoot;
            error = !ok ? ErrorProductNotFound : null;

            return ok;
        }

        //public bool TryCheckKeyReadPermissions(BaseUpdateRequest request, out string message) =>
        //    TryGetProductByKeyInternal(request, out var product, out message) &&
        //    GetAccessKeyModel(request).IsValid(KeyPermissions.CanReadSensorData, out message) &&
        //    TryGetSensor(request, product, null, out _, out message);

        //public bool TryCheckSensorUpdateKeyPermission(BaseUpdateRequest request, out Guid sensorId, out string message)
        //{
        //    sensorId = Guid.Empty;

        //    if (!TryCheckProductKey(request, out var product, out message))
        //        return false;

        //    var accessKey = GetAccessKeyModel(request);
        //    var sensorChecking = TryGetSensor(request, product, accessKey, out var sensor, out message);

        //    if (sensor is not null)
        //        sensorId = sensor.Id;

        //    return sensorChecking;
        //}

        private bool TryCheckProductKey(Guid accessKey, out ProductModel product, out string message)
        {
            if (!TryGetProductByKeyInternal(accessKey, out product, out message))
                return false;

            // TODO: remove after refactoring sensors data storing
            if (!product.IsRoot)
            {
                message = "Temporarily unavailable feature. Please select a product without a parent";
                return false;
            }

            return true;
        }


        public AccessKeyModel AddAccessKey(AccessKeyModel key)
        {
            try
            {
                if (TryAddKeyToTree(key))
                {
                    _database.AddAccessKey(key.ToAccessKeyEntity());

                    ChangeAccessKeyEvent?.Invoke(key, ActionType.Add);

                    return key;
                }
                else
                {
                    _logger.Error($"{nameof(AddAccessKey)} an error occurred: {key}");
                    return null;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(nameof(AddAccessKey), ex);
                return null;
            }
        }

        public AccessKeyModel RemoveAccessKey(Guid id)
        {
            try
            {
                if (_keys.Remove(id, out var key))
                {
                    if (TryGetProduct(key.ProductId, out var product))
                    {
                        product.AccessKeys.TryRemove(id, out _);
                        ChangeProductEvent?.Invoke(product, ActionType.Update);
                    }

                    _database.RemoveAccessKey(id);
                    _snapshot.Keys.Remove(id);

                    ChangeAccessKeyEvent?.Invoke(key, ActionType.Delete);

                    return key;
                }
                else
                {
                    _logger.Error($"{nameof(RemoveAccessKey)}: key not found");
                    return null;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"{nameof(RemoveAccessKey)}: an error occurred"); // no id: it is the credential
                return null;
            }
        }

        public AccessKeyModel UpdateAccessKey(AccessKeyUpdate updatedKey)
        {
            try
            {
                if (_keys.TryGetValue(updatedKey.Id, out var key))
                {

                    key.Update(updatedKey);
                    _database.UpdateAccessKey(key.ToAccessKeyEntity());

                    ChangeAccessKeyEvent?.Invoke(key, ActionType.Update);

                    return key;
                }
                else
                {
                    _logger.Error($"{nameof(UpdateAccessKey)} key not found: {updatedKey}");
                    return null;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(nameof(UpdateAccessKey), ex);
                return null;
            }
        }

        public AccessKeyModel UpdateAccessKeyState(Guid id, KeyState newState)
        {
           return !_keys.TryGetValue(id, out var key) ? null : UpdateAccessKey(new AccessKeyUpdate(key.Id, newState));
        }

        public AccessKeyModel GetAccessKey(Guid id)
        {
            return _keys.GetValueOrDefault(id);
        }

        public List<AccessKeyModel> GetMasterKeys()
        {
            return _keys.Values.Where(x => x.IsMaster).ToList();
        }

        // How long AddOrUpdateSensorAsync waits for the outcome of a registration it
        // forwarded to another product's queue (#1756). 20 s, below the 30 s a collector
        // waits for an answer by default (RequestTimeout): the collector then gets the 500
        // and sends the registration again, instead of giving up on a request without an
        // answer, which on a collector session also costs it the session. A queue that
        // needs longer than this for one registration is not working. Settable for tests.
        internal TimeSpan ForwardedRegistrationWait { get; set; } = TimeSpan.FromSeconds(20);

        // The sequence number the next reserved table block will get (#1844): a new table
        // sensor records it as its FirstSequence, so blocks numbered before it existed (an
        // earlier sensor of the same path) are never read as its rows. The block store of
        // the database by default (set in the constructor); a test seam.
        internal Func<long> TableBlockSequence { get; set; }

        // Opens the block store before a table sensor is created (#1844), outside the tree-structure lock: the first open
        // of a process loads the index and may rebuild it from every block, and nothing of that may hold up the other
        // registrations of the server. Under the lock, TableBlockSequence then only reads the open store. A test seam.
        internal Action OpenTableBlockStore { get; set; }

        internal bool IsTreeStructureLockHeld => Monitor.IsEntered(_treeStructureLock);

        // The one place where a failed registration is sorted into a fault and a refusal
        // (#1756). The Sensor API answers a fault 500, on which a collector sends the
        // registration again, and a refusal as delivered, so only a failure that has a
        // reason to pass on a repeat may be a fault:
        //   - an error result of the queue. For a registration that is always an exception
        //     caught on the way (by the queue, or by ProcessRequestAsync): the handler of
        //     a registration never answers an error itself, see ProcessRequest;
        //   - a failed write to the store, which the handler reports through request.Fault.
        // Everything else the handler fails on (a product or a sensor that went away, an
        // exception while the settings are applied in memory) is answered as before: logged
        // there, Ok here. It is not known to pass, and a failure that repeats would be
        // sent again by every collector on every cycle.
        //
        // Nothing but the IsFault mark of the result is new, so a caller that does not ask
        // for it sees what it saw before, except that a failed write to the store is now
        // an error result and no longer Ok.
        //
        // A registration forwarded through an alias to the queue of another root product
        // is sorted by the same rule. Its handler does not wait for that queue (no handler
        // waits for another queue: two forwarding to each other would deadlock); it leaves
        // the pending outcome on the request, and it is awaited here, outside any queue,
        // for no longer than ForwardedRegistrationWait.
        public async Task<TaskResult> AddOrUpdateSensorAsync(SensorAddOrUpdateRequest request, CancellationToken token = default)
        {
            var result = await ProcessRequestAsync(request.ProductId, request, token);

            if (!result.IsOk)
                return TaskResult.FromFault(result.Error);

            if (request.Fault is not null)
                return TaskResult.FromFault(request.Fault);

            // A refusal is not a fault: sending it again cannot change the answer, so it
            // must not reach the caller as one (a fault is answered 500 and repeated by
            // the collector every cycle).
            if (request.Refusal is not null)
                return TaskResult.FromError(request.Refusal);

            if (request.Forwarded is { } forwarded)
            {
                string fault;

                try
                {
                    // Bounded: the outcome is completed by the other product's queue, and
                    // a queue that is disposed with the request still unread (its product
                    // is removed, the server stops) never completes it. Before #1756 the
                    // caller was answered at once, so without a bound that would be a
                    // request that hangs where none did.
                    fault = await forwarded.Fault.WaitAsync(ForwardedRegistrationWait, token);
                }
                catch (TimeoutException)
                {
                    // Not answered is not applied: a fault, so the collector sends the
                    // registration again.
                    fault = $"The registration forwarded through an alias to another product was not answered within {ForwardedRegistrationWait.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s";
                }
                catch (OperationCanceledException ex)
                {
                    // As the wait for the own queue answers a cancellation: an error
                    // result, not an exception.
                    fault = ex.Message;
                }

                if (fault is not null)
                    return TaskResult.FromFault(fault);
            }

            return result;
        }

        // storeFailed (#1756): true when the registration failed in a write to the store
        // (creating the sensor, or saving its settings), false for every other failure.
        private bool TryAddOrUpdateSensor(SensorAddOrUpdateRequest request, out string error, out bool storeFailed)
        {
            storeFailed = false;

            var update = request.Update;

            if (!TryCheckTableRegistration(request, out error))
            {
                request.Refusal = error;
                WarnRefusedRegistration(request.ProductId, request.Path, error);

                return false;
            }

            if (!TryGetSensorFromCache(request.ProductId, request.Path, out var sensor))
            {
                // A registration of the old path updates the moved sensor
                // (ADR-0018); only an explicit different type displaces the alias.
                switch (ResolveAlias(request.ProductId, request.Path, request.TypeIsExplicit ? request.Type : null, out sensor))
                {
                    case AliasResolution.Forwarded:
                        // Not applied here: handed to the queue that owns the sensor. This
                        // handler returns at once and does not wait for that queue; what
                        // comes of the registration there is left on the request for
                        // AddOrUpdateSensorAsync (#1756).
                        request.Forwarded = new ForwardedRegistration();
                        DispatchForwarded(sensor.Root, new AliasRegistrationRequest(update with { Id = sensor.Id }, sensor.Root.Id, Hops: 0) { Outcome = request.Forwarded });
                        error = null;
                        return true;

                    case AliasResolution.None:
                        if (!TryAddSensor(request, request.Type, request.ProductId, request.Update.DefaultAlertsOptions, checkStore: true, out sensor, out error, out storeFailed))
                            return false;
                        break;
                }
            }

            update = update with { Id = sensor.Id };
            var applied = TryUpdateSensor(update, checkStore: true, out error, out storeFailed);

            // A registration that went through spends its pair's refusal counter (#2009): broken again
            // after a fix, the path is a first occurrence once more, not a silent total past one.
            if (applied)
                _refusedRegistrations.TryRemove((request.ProductId, request.Path), out _);

            return applied;
        }

        // Table sensors (ADR-0021, #1844). A table registration needs a schema, and on a path
        // that already holds a table sensor the same schema (names and types, in order): a
        // different shape is a different sensor. A path held by a sensor of another kind
        // does not become a table, and a table path takes no registration of an explicit
        // other type. Path only: an alias is never a table sensor's (they do not move), and
        // a table registration on an alias of another sensor displaces it as any other
        // explicit type does (ResolveAlias). A registration of a table sensor that carries
        // what a table sensor cannot take (alerts, aggregation) is refused before anything
        // is created: it would fail the same way on every repeat.
        private bool TryCheckTableRegistration(SensorAddOrUpdateRequest request, out string error)
        {
            error = null;
            TryGetSensorFromCache(request.ProductId, request.Path, out var existing);

            if (request.Type is not SensorType.Table)
            {
                if (existing is TableSensorModel && request.TypeIsExplicit)
                    error = $"Sensor '{request.Path}' is a table sensor: it cannot be registered as a {request.Type} sensor.";
                else if (existing is TableSensorModel && request.Update is not null)
                    error = RefuseTableUpdate(request.Path, request.Update);

                return error is null;
            }

            if (request.Schema is null)
                error = $"Table sensor '{request.Path}': a table registration needs a schema.";
            else if (request.Update is not null && RefuseTableUpdate(request.Path, request.Update) is { } updateError)
                error = updateError;
            else if (existing is null)
                return true;
            else if (existing is not TableSensorModel table)
                error = $"Sensor '{request.Path}' already exists as a {existing.Type} sensor: it cannot become a table sensor.";
            else if (!table.Schema.SameAs(request.Schema))
                error = $"Table sensor '{request.Path}' is registered with the schema {DescribeSchema(table.Schema)}; " +
                        $"a registration with {DescribeSchema(request.Schema)} is refused: a different shape is a different sensor.";

            return error is null;
        }

        private static string DescribeSchema(HSMTableBlocks.TableSchema schema) =>
            $"({string.Join(", ", schema.Columns.Select(c => $"{c.Name} {c.Type}"))})";

        // Updates a table sensor cannot take (#1844): alerts of any kind, TTL policies included
        // (it has no values to judge), and aggregation of values. Null when the update is fine.
        private static string RefuseForTableSensor(BaseSensorModel sensor, SensorUpdate update) =>
            sensor is TableSensorModel ? RefuseTableUpdate(sensor.FullPath, update) : null;

        private static string RefuseTableUpdate(string path, SensorUpdate update)
        {
            if (update.Policies is { Count: > 0 } || update.TTLPolicies is { Count: > 0 })
                return $"Sensor '{path}' is a table sensor: {TableSensorPolicyCollection.NoAlertsError}";

            if (update.AggregateValues is true)
                return $"Sensor '{path}' is a table sensor: it has no values to aggregate.";

            return null;
        }

        // The write of a sensor's row on the registration path (#1756). The store's void
        // methods do not tell a write the storage engine failed on (it logs it and
        // returns), which is what every other caller of them relies on; a registration
        // must know, so it asks for the outcome and turns a reported failure into the
        // exception a throwing store would have raised at the same place.
        private static void ThrowIfNotWritten(Exception failure)
        {
            if (failure is not null)
                throw new InvalidOperationException($"The store did not write the sensor: {failure.Message}", failure);
        }

        public async Task<TaskResult> UpdateSensorAsync(SensorUpdate update)
        {
            if (!TryGetSensorById(update.Id, out var sensor))
                return TaskResult.FromError($"Sensor {update.Id} was not found");

            // Said to the caller here; the queue handler refuses the same update again (#1844).
            if (RefuseForTableSensor(sensor, update) is { } tableError)
                return TaskResult.FromError(tableError);

            return await ProcessRequestAsync(sensor.Root.Id, update);
        }


        // policyFailures (#1401/#1563): optional per-policy failure collector
        // of the template-apply path — one entry per update the sensor's
        // policy collection refused (Rejected) or failed to re-evaluate
        // after applying it (EvaluationError; the policy applied and
        // persisted). Null for every other caller.
        private bool TryUpdateSensor(SensorUpdate update, out string error, List<PolicyUpdateFailure> policyFailures = null) =>
            TryUpdateSensor(update, checkStore: false, out error, out _, policyFailures);

        // storeFailed (#1756): true when the update failed in the write to the store, the
        // one failure here that is known to be able to pass on a repeat. Only the
        // registration path asks; for every other caller this is the method it was.
        //
        // checkStore: true on the registration path only. The write then asks the store
        // for its outcome (UpdateSensorChecked), so a write the storage engine failed on
        // without throwing is seen too. False for every other caller: the void write, with
        // which such a failure is logged by the store and not seen here, as always.
        private bool TryUpdateSensor(SensorUpdate update, bool checkStore, out string error, out bool storeFailed, List<PolicyUpdateFailure> policyFailures = null)
        {
            storeFailed = false;

            var storing = false;

            try
            {
                if (!TryGetSensorById(update.Id, out var sensor))
                {
                    error = $"Sensor doesn't exist {update.Id}";
                    return false;
                }

                if (RefuseForTableSensor(sensor, update) is { } tableError)
                {
                    error = tableError;
                    policyFailures?.Add(new PolicyUpdateFailure(PolicyUpdateFailureKind.Rejected, tableError));
                    return false;
                }

                sensor.TryUpdate(update, out error, policyFailures);

                var entity = sensor.ToEntity();

                storing = true;

                if (checkStore)
                    ThrowIfNotWritten(_database.UpdateSensorChecked(entity));
                else
                    _database.UpdateSensor(entity);

                storing = false;

                SensorUpdateView(sensor);

                // #1563: SOFT failure — applied AND persisted, but a policy was
                // rejected or its post-update revalidation failed. The
                // template-apply path (policyFailures != null) reports each
                // failure through its per-policy warnings channel, evaluation
                // errors included; every other caller — including the generic
                // SensorUpdate queue case, which logs only the hard failure —
                // used to drop the error silently.
                if (!string.IsNullOrEmpty(error) && policyFailures is null)
                    _logger.Warn($"Sensor {update.Id} updated with policy errors: {error}");

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                storeFailed = storing;
                return false;
            }
        }

        public async Task<TaskResult> UpdateSensorValueAsync(UpdateSensorValueRequestModel request, CancellationToken token = default)
        {
            // #1709: the manual value/comment edit from the web UI's status
            // modal rides this path, bypassing the API converters' ingestion
            // gate — run the two text fields through the SAME SanitizeText
            // gate, so a pasted connection string — entity-encoded or
            // tag-split included — stores exactly what collector ingestion
            // would store. WithText builds a COPY, not a mutation: the
            // caller's request keeps its original text.
            var masked = request.WithText(
                comment: Services.HtmlSanitizerService.SanitizeText(request.Comment),
                value: Services.HtmlSanitizerService.SanitizeText(request.Value));

            if (!TryGetSensorById(masked.Id, out var sensor))
                return TaskResult.FromError($"Sensor {masked.Id} was not found");

            if (sensor is TableSensorModel)
                return TaskResult.FromError($"Sensor '{sensor.FullPath}' is a table sensor: {TableSensorModel.NoValuesError}");

            return await ProcessRequestAsync(sensor.Root.Id, masked, token);
        }

        private void UpdateSensorValue(UpdateSensorValueRequestModel request)
        {
            try
            {
                if (TryGetSensorById(request.Id, out var sensor) && sensor is not TableSensorModel)
                {
                    var lastValue = sensor.LastValue;

                    if (request.Comment is not null && (!request.ChangeLast || lastValue is not null))
                    {
                        var value = request.BuildNewValue(sensor);
                        var addedResult = AddValueResult.Cached;
                        var result = request.ChangeLast ? sensor.TryUpdateLastValue(value) : TryAddValueWithDeliveryStamp(sensor, value, out addedResult);

                        if (result)
                        {
                            // The journal's "new" side is the value this request produced. For an
                            // out-of-order add the cached newest does not change (the value went
                            // straight to the database), so sensor.LastValue would record the OLD
                            // value as new; use the persisted out-of-order value instead. Otherwise
                            // the value can be rebuilt in storage, so LastValue is the right source.
                            var newValueForJournal = !request.ChangeLast && addedResult.Kind == AddValueKind.OutOfOrder
                                ? addedResult.OutOfOrderValue
                                : sensor.LastValue;

                            var (oldValue, newValue) =
                                request.GetValues(lastValue, newValueForJournal);

                            _journalService.AddRecord(new JournalRecordModel(request.Id, request.Initiator)
                            {
                                PropertyName = request.PropertyName,
                                Enviroment = request.Environment,
                                Path = sensor.FullPath,
                                OldValue = request.BuildComment(lastValue?.Status, lastValue?.Comment, oldValue),
                                NewValue = request.BuildComment(value: newValue)
                            });

                            if (!request.ChangeLast)
                                PersistAddedValue(sensor, sensor.FullPath, request.Id, value, addedResult, lastValue?.Time);
                            else if (sensor.LastDbValue != null)
                                SaveSensorValueToDb(sensor.LastDbValue, request.Id, false);

                            SensorUpdateViewAndNotify(sensor);
                        }
                    }
                }
                else
                {
                    _logger.Error($"Update Sensor error: [{request.Id}] sensor not found. {request}");
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"Update Sensor error: {request}", ex);
            }
        }

        public async Task RemoveSensorAsync(Guid sensorId, InitiatorInfo initiator = null, Guid? parentId = null, CancellationToken token = default) =>
            await RemoveSensorAsync(sensorId, initiator, parentId, token, purgeIds: null);

        // The self-destroy sweep's twin: it passes one collector for the whole
        // sweep so the journal purges ONCE for every removed sensor instead of
        // rescanning all change sets per sensor under the journal-wide lock.
        private async Task RemoveSensorAsync(Guid sensorId, InitiatorInfo initiator, Guid? parentId,
            CancellationToken token, List<Guid> purgeIds)
        {
            if (!TryGetSensorById(sensorId, out var sensor))
                return;

            var request = new RemoveSensorRequest(sensorId, initiator, parentId, purgeIds);

            await ProcessRequestAsync(sensor.Root.Id, request, token);
        }

        // #1570 deletion cleanup, mirroring the Journal lifecycle: undo
        // records must not outlive their entities. A purge failure is logged
        // and swallowed — it must not break the deletion itself.
        private void PurgeChangeSets(Guid entityId) => PurgeChangeSets([entityId]);

        private void PurgeChangeSets(IReadOnlyCollection<Guid> entityIds)
        {
            try
            {
                _changeSetJournal?.PurgeReferences(entityIds);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"Change-set purge failed for {entityIds.Count} entity(ies)");
            }
        }

        // Returns false when the sensor's entity may still be in the database
        // (the removal threw before or inside the database step): a merge must
        // report that, the occupant would come back on restart (#1720 review).
        //
        // tableMarked: the caller recorded the removal of the sensor's stored table rows already (a product's removal
        // records its whole subtree in one write).
        private bool RemoveSensor(Guid sensorId, InitiatorInfo initiator = null, Guid? parentId = null,
            List<Guid> purgeIds = null, bool tableMarked = false)
        {
            var removedFromDatabase = false;

            try
            {
                if (!TryGetSensorById(sensorId, out var sensor))
                    return true;

                // Before the sensor leaves the tree (#1850 part 4d): the merge job deletes a table sensor's stored rows once
                // it is gone, by this record. Written first, so a crash before the entity goes leaves a record of a sensor
                // still in the tree, which the job clears without deleting anything.
                if (sensor is TableSensorModel && !tableMarked)
                    MarkTableRemoval([(sensor.Root?.Id ?? Guid.Empty, sensor.Id)], []);

                RemoveSensorFromCache(sensor);
                UnindexAliases(sensor);

                RemoveSensorPolicies(sensor); // should be before removing from parent

                if (sensor.Parent is not null && (TryGetProduct(sensor.Parent.Id, out var parent) || parentId is not null))
                {
                    parent?.RemoveSensor(sensorId);
                    _journalService.RemoveRecords(sensorId, parentId ?? parent.Id);

                    _journalService.AddRecord(new JournalRecordModel(parentId ?? parent.Id, initiator)
                    {
                        Enviroment = "Remove sensor",
                        Path = sensor.FullPath,
                        Kind = JournalKinds.TreeCrud,
                        ProductId = parent?.Root?.Id.ToString() ?? sensor.Root?.Id.ToString(),
                    });
                }
                else
                    _journalService.RemoveRecords(sensorId);


                _logger.Info($"Sensor removed: Id = {sensor.Id}, Name = {sensor.DisplayName}, Path = {sensor.Path}, ProductId = {sensor.Root?.Id}, ProductName = {sensor.RootProductName}, LastUpdate = {sensor.LastUpdate}, Created = {sensor.CreationDate}, Settings = {sensor.Settings.SelfDestroy}, Initiator = {initiator}");

                _database.RemoveSensorWithMetadata(sensorId);
                removedFromDatabase = true;

                // Its large files go with it (#1883), as with a clear; the store's pass is the backstop.
                RemoveLargeFilesOfSensor(sensor);

                if (sensor is TableSensorModel && !tableMarked)
                    ConfirmTableRemoval([sensor.Id], []);

                // Inside a product deletion the sensor's id joins the
                // subtree's single batch purge; a standalone sensor removal
                // purges on its own.
                if (purgeIds is not null)
                    purgeIds.Add(sensorId);
                else
                    PurgeChangeSets(sensorId);

                ChangeSensorEvent?.Invoke(sensor, ActionType.Delete);
            }
            catch (Exception ex)
            {
                _logger.Error($"An error was occured by removing sensor {sensorId}", ex);
            }

            return removedFromDatabase;
        }

        public async Task UpdateMutedSensorStateAsync(Guid sensorId, InitiatorInfo initiator, DateTime? endOfMuting = null)
        {
            if (!TryGetSensorById(sensorId, out var sensor) || sensor.State is SensorState.Blocked)
                return;

            if (sensor.EndOfMuting != endOfMuting)
            {
                var update = new SensorUpdate
                {
                    Id = sensorId,
                    State = endOfMuting is null ? SensorState.Available : SensorState.Muted,
                    EndOfMutingPeriod = endOfMuting,
                    Initiator = initiator
                };

                await ProcessRequestAsync(sensor.Root.Id, update);
            }
        }

        public async Task ClearNodeHistoryAsync(ClearHistoryRequest request, CancellationToken token = default)
        {
            if (!TryGetProduct(request.Id, out var product))
                return;

            foreach (var (subProductId, _) in product.SubProducts)
                await ClearNodeHistoryAsync(request with {Id = subProductId}, token);

            // A table sensor's rows are not values (#1844): a node clear skips it.
            foreach (var (sensorId, sensor) in product.Sensors)
                if (sensor is not TableSensorModel)
                    await ClearSensorHistoryAsync(request with {Id = sensorId}, token);
        }

        public async Task CheckSensorsHistoryAsync(CancellationToken token = default)
        {
            foreach (var product in GetProducts())
            {
                if (token.IsCancellationRequested)
                    break;

                var result = await ProcessRequestAsync(product.Id, new CheckSensorsHistoryRequest(product.Id), token);

                // The self-destroy sweep runs right after this and skips uninitialized sensors,
                // so a swallowed failure here would silently disable self-destroy for the whole
                // product — log it instead of discarding the TaskResult. Cancellation is not a
                // failure: the queue logs it itself, and a burst of Error lines per remaining
                // product on an ordinary shutdown is noise, not signal.
                if (!result.IsOk && !token.IsCancellationRequested)
                    _logger.Error($"Check sensors history failed for product {product.Id} ({product.DisplayName}): {result.Error}");
            }
        }

        private void CheckSensorHistory(CheckSensorsHistoryRequest request)
        {
            _cache.TryGetValue(request.ProductId, out var value);

            int removed = 0;
            int nothingOlder = 0;
            int notCleared = 0;
            int neverRemoves = 0;
            int tableSensors = 0;
            int failed = 0;
            int removedByInheritedPreset = 0;
            TimeIntervalModel inheritedPreset = null;
            foreach (var sensor in value.Sensors.Values)
            {
                // One throwing sensor must not freeze maintenance for the whole product: without
                // this catch the throw aborts the loop, every later sensor stays uninitialized and
                // the self-destroy sweep that runs right after silently skips them.
                try
                {
                    // Per-sensor retention does not apply to a table sensor (#1844, #1850).
                    if (sensor is TableSensorModel)
                    {
                        _logger.Debug($"Skipped [{sensor.Id}][{sensor.FullPath}]: a table sensor");
                        tableSensors++;
                        continue;
                    }

                    sensor.Initialize();

                    var from = sensor.From;

                    var policy = sensor.Settings.KeepHistory.Value;

                    // The cutoff is the history floor's too (HistoryFloor: late values, large files), so what retention
                    // removes and what they take as removed cannot drift. One reading of the clock gives it, and it is
                    // the test as well: the history is cleared when it starts before the cutoff, which is what the clear
                    // needs, since it deletes from From up to the cutoff. The test used to be TimeIsUp, on a reading of
                    // the clock of its own: a history start that passed it between the two readings could lie at or after
                    // the cutoff, and so could one on the last day of a month under a calendar preset (AddMonths clamps
                    // the day), and the pass then announced a clear whose range was empty and logged that it failed.
                    if (policy.RetentionCutoff(DateTime.UtcNow) is not { } cutoff)
                    {
                        _logger.Debug($"Skipped [{sensor.Id}][{sensor.FullPath}] {policy} : the period never removes history");
                        neverRemoves++;
                        continue;
                    }

                    if (from >= cutoff)
                    {
                        _logger.Debug($"Skipped [{sensor.Id}][{sensor.FullPath}] {policy} : history starts at {FormatUtc(from)}, nothing older than the cutoff {FormatUtc(cutoff)}");
                        nothingOlder++;
                        continue;
                    }

                    // The history starts before the cutoff. Whether a row is stored below it is the clear's question
                    // (#2151): From is 01/01/0001 for every sensor whose start no load or removal moved, and for most
                    // of them nothing lies below the cutoff. The pass counts a sensor, and says a line for it, by how
                    // the clear ended; its line is written right before the delete, of a removal that cannot be undone (#2018).
                    switch (ClearSensorHistory(new(sensor.Id, cutoff), () => _logger.Info($"Clearing history [{sensor.Id}][{sensor.FullPath}] {policy} : values older than {FormatUtc(cutoff)}")))
                    {
                        case HistoryClearResult.Deleted:
                            removed++;

                            if (policy.FolderPreset is not null)
                            {
                                removedByInheritedPreset++;
                                inheritedPreset ??= policy;
                            }

                            break;

                        case HistoryClearResult.NothingToDelete:
                            _logger.Debug($"Skipped [{sensor.Id}][{sensor.FullPath}] {policy} : no value is stored older than the cutoff {FormatUtc(cutoff)}");
                            nothingOlder++;
                            break;

                        // NotCleared: rows older than the cutoff may well be there (an aggregated run that straddles it is
                        // kept whole); the clear said why in its own line.
                        default:
                            notCleared++;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.Error(ex, $"Check sensor history failed for [{sensor.Id}][{sensor.FullPath}]");
                }
            }

            // #2151: one line per product and pass, with every sensor in exactly one of the counts. It used to be one
            // Info line per sensor on every pass, most of them for a sensor nothing was removed from, and a count of
            // the sensors whose period fired, not of those that lost a row.
            _logger.Info($"Clear history: [{value.Product.Id}] {value.Product.DisplayName} : history removed from {removed} of {value.Sensors.Values.Count} sensors, " +
                         $"nothing older than the cutoff {nothingOlder}, not cleared {notCleared}, the period never removes history {neverRemoves}, table sensors {tableSensors}, failed {failed}");

            if (removedByInheritedPreset > 0)
                InheritedPresetCleared(_inheritedPresetHistoryCleared, value.Product, $"history of {removedByInheritedPreset} sensor(s) cleared by 'Keep sensor history' {inheritedPreset}");
        }

        // A time in a log line of the retention pass and of a clear: the round-trip format, as UTC whatever kind the
        // instant carries. The default format (11/03/2026 08:59:59) does not say which of the first two is the day.
        private static string FormatUtc(DateTime time) => new DateTime(time.Ticks, DateTimeKind.Utc).ToString("O");

        // #1864: a calendar preset a product inherits from its folder used to be kept for ever, so once applied it deletes
        // history and sensors operators have had for longer than the folder says. The first pass that does so for a
        // product in this process says so in one Info line per product, not one per sensor.
        private void InheritedPresetCleared(ConcurrentDictionary<Guid, byte> logged, ProductModel product, string what)
        {
            if (logged.TryAdd(product.Id, 0))
                _logger.Info($"Product [{product.Id}] {product.DisplayName}: {what}, a period inherited from its folder and applied since #1864 (the first such pass for the product since the start)");
        }

        public async Task<TaskResult> ClearSensorHistoryAsync(ClearHistoryRequest request, CancellationToken token = default)
        {
            if (!TryGetSensorById(request.Id, out var sensor))
                return TaskResult.FromError($"Sensor {request.Id} was not found");

            if (sensor is TableSensorModel)
                return TaskResult.FromError(TableHistoryNotCleared(sensor));

            return await ProcessRequestAsync(sensor.Root.Id, request, token);
        }

        // The history of a table sensor is its rows in the block store (#1844), which neither a
        // history clear nor the per-sensor retention reaches: retention is one period per
        // product (#1850).
        private static string TableHistoryNotCleared(BaseSensorModel sensor) =>
            $"Sensor '{sensor.FullPath}' is a table sensor: clearing its history is not supported.";

        // How the clear of a sensor's history ended (#2151); the retention pass counts a sensor by it.
        private enum HistoryClearResult
        {
            // The delete ran: rows were in the range, or the read that asks could not tell.
            Deleted,

            // Nothing to delete: every week that could hold a row was read, and none held one in the range.
            NothingToDelete,

            // The clear stopped before its delete and said why in a line of its own: the sensor is not found or is a
            // table sensor, or its range was refused (an aggregated run that straddles the bound is kept whole).
            NotCleared,
        }

        // Removes the history of the sensor up to the request's bound, and says how that ended (#2151).
        // <paramref name="beforeDelete"/> runs once the range is known to hold a row, or the read that asks has failed,
        // and before anything is deleted: the retention pass writes the line of a sensor whose history it removes there.
        private HistoryClearResult ClearSensorHistory(ClearHistoryRequest request, Action beforeDelete = null)
        {
            if (!TryGetSensorById(request.Id, out var sensor))
            {
                _logger.Info($"{nameof(ClearSensorHistory)} {request.Id} failed: sensor not found");
                return HistoryClearResult.NotCleared;
            }

            if (sensor is TableSensorModel)
            {
                _logger.Debug($"{nameof(ClearSensorHistory)} {request.Id} skipped: {TableHistoryNotCleared(sensor)}");
                return HistoryClearResult.NotCleared;
            }

            sensor.Initialize();

            var from = sensor.From;

            var to = request.To;

            if (from > to)
            {
                _logger.Info($"{nameof(ClearSensorHistory)} {request.Id} failed: {FormatUtc(from)} > {FormatUtc(to)}");
                return HistoryClearResult.NotCleared;
            }

            sensor.Clear(to);

            if (!sensor.HasData)
                sensor.ResetSensor();

            if (sensor.AggregateValues)
            {
                if (IsBorderedValue(sensor, from.Ticks - 1, out var latestFrom) && from <= latestFrom.LastUpdateTime &&
                    latestFrom.LastUpdateTime <= to)
                    from = latestFrom.Time;

                if (IsBorderedValue(sensor, to.Ticks, out var latestTo))
                    to = latestTo.Time.AddTicks(-1);

                if (from > to)
                {
                    _logger.Info($"{nameof(ClearSensorHistory)} {request.Id} failed: {FormatUtc(from)} > {FormatUtc(to)}");
                    return HistoryClearResult.NotCleared;
                }
            }

            // #2151: whether the range holds a stored row. The newest row at or below `to` answers it with one read, the
            // kind the border checks above make, through the read path of every week (a sealed one merged). Nothing is
            // deleted, and no file of a large value removed, for a range without a row: the retention pass sends one for
            // every sensor whose From lies before the cutoff, and for most of them nothing lies below it.
            //
            // The read is the checked one (IDatabaseCore.GetNewestValueChecked): a week answers a read that fails as "no
            // value here", and the plain GetLatestValue goes on to an older week, so a failed read would come back as an
            // empty range. Taken for that, it spared the delete and still moved From up to the bound below, and the rows
            // the failed week held were never covered again until a restart. A read that cannot tell, the failure of any
            // kind (an unreadable chunk of a sealed week included), and a row that cannot be read as a value (a readable
            // row of bad bytes: the formatter throws on it) are taken for yes: the delete goes on as it did before the
            // question was asked, when a sensor without aggregation read no row here, and it is the way to remove that
            // chunk, that row. So NothingToDelete is reached only through a complete read of a readable row, which is
            // what lets From move to the bound below.
            //
            // The question takes the delete's range: its weeks are the ones overlapping [from, to], so a range with no row
            // stops where the range does, and does not walk back to the oldest week; and its bounds are the delete's, the ticks
            // of the times as UTC (ClearSensorValues converts them too), so the rows the read sees are the rows the delete takes.
            var fromTicks = from.ToUniversalTime().Ticks;
            var toTicks = to.ToUniversalTime().Ticks;

            var failure = _database.GetNewestValueChecked(sensor.Id, fromTicks, toTicks, out var newest);

            var inRange = NewestIsInRange(sensor, fromTicks, to, failure, newest);

            var result = inRange == false ? HistoryClearResult.NothingToDelete : HistoryClearResult.Deleted;

            if (result is HistoryClearResult.Deleted)
            {
                beforeDelete?.Invoke();

                _database.ClearSensorValues(sensor.Id, from, to);

                // The files of the large values just erased (#1883): removed now, not left to the store's pass, whose floor
                // (HistoryClearedTo) is not kept across a restart.
                RemoveLargeFilesOfClearedRange(sensor, from, to);
            }

            // The retention-floor half for late values: everything up to the clear
            // was just erased on purpose — an out-of-order write must not re-fill
            // the cleared window (#1441 round-3). Storage.From is not usable for
            // this: the history load seeds it with the oldest row.
            //
            // The floor is the moment the clear REACHED, not the requested bound:
            // a UI full clear sends To = MaxValue (ClearHistoryRequest default),
            // and stamping that verbatim would drop every later out-of-order value
            // until restart — switching the #1441 fix off with a routine operator
            // action. Clamped to UtcNow, a full clear floors at the clear moment:
            // values stamped after it are new data, a replay of pre-clear stamps
            // is refused. Monotone (max): the automatic KeepHistory pass also runs
            // through here with its own cutoff, and it must never LOWER a floor a
            // later operator clear raised — only widen the protected window.
            //
            // Stamped AFTER the database erase (#1441 round-6): the bordered-value
            // adjustment above can return early without erasing anything, and a
            // floor stamped on that path would refuse backfill for rows that are
            // still in the database.
            var clearFloor = to < DateTime.UtcNow ? to : DateTime.UtcNow;
            if (sensor.HistoryClearedTo is null || sensor.HistoryClearedTo < clearFloor)
                sensor.HistoryClearedTo = clearFloor;

            // Where the history starts after the clear (#2151): at the bound, whatever the clear found. The retention pass
            // deletes from From, so From must not lie above a row the sensor has or may get. The rows it has lie past the
            // bound: those below it are deleted, or the question saw that there are none. What may come is another matter.
            // A value entering a cache that still holds values lies at or after the cached newest, past the bound (a later
            // one is refused by the floor above). A value entering an empty cache, a full clear or one that took the newest
            // value, is taken whatever its time, so it lowers From to its own (ValuesStorage.AddValueBase, WidenFrom), as a
            // direct late write and a timeout marker do. The bound used to be stamped with nothing lowering it again: a full
            // clear left 9999-12-31 in From, nothing was ever older than that, and the period removed nothing more until a
            // restart seeded From with the oldest row. And From must not go back to 01/01/0001 on an empty cache either (the
            // first version of this change, found in the review of #2241): with no row to stop the question, every pass read
            // every retained week of every sensor with an empty cache, for ever. With the bound, the next pass reads the
            // weeks since it, and a replayed old value brings From down with it.
            sensor.Cut(to);

            SensorUpdateView(sensor);

            return result;
        }

        // Whether the newest stored row of the sensor in [from, to] lies at or above <paramref name="from"/>, so that the range
        // holds a row (#2151); the bounds are the delete's, in ticks. False when there is no such row; null when that cannot be
        // told, the read having failed (<paramref name="failure"/> comes from the checked read, which does not log it) or the row
        // not reading as a value. Either is said here, once per clear: before #2151 the same read error went through
        // GetLatestValue, which logs it.
        private bool? NewestIsInRange(BaseSensorModel sensor, long from, DateTime to, Exception failure, byte[] newest)
        {
            const string takenForYes = "; whether the range holds a row is not known, and the delete goes on";

            if (failure is not null)
            {
                _logger.Warn($"{nameof(ClearSensorHistory)} {sensor.Id}: the newest value at or below {FormatUtc(to)} cannot be read ({failure.Message}){takenForYes}");

                return null;
            }

            if (newest is null)
                return false;

            BaseValue value;

            try
            {
                value = sensor.Convert(newest);
            }
            catch (Exception ex)
            {
                _logger.Warn($"{nameof(ClearSensorHistory)} {sensor.Id}: the newest value at or below {FormatUtc(to)} cannot be read as a value ({ex.Message}){takenForYes}");

                return null;
            }

            // The formatter throws on bytes that are not a value, or answers null for them: either way the row has no time to
            // place it in the range by.
            if (value is null)
            {
                _logger.Warn($"{nameof(ClearSensorHistory)} {sensor.Id}: the newest value at or below {FormatUtc(to)} cannot be read as a value (the bytes are no value){takenForYes}");

                return null;
            }

            return value.Time.Ticks >= from;
        }

        private bool IsBorderedValue(BaseSensorModel sensor, long pointTicks, out BaseValue latest)
        {
            latest = null;
            byte[] bytes;

            try
            {
                bytes = _database.GetLatestValue(sensor.Id, pointTicks); // get prev pointTicks value
            }
            catch (SealedChunkReadException ex)
            {
                // The value is in a sealed chunk that cannot be read (#1803; logged and counted where it was found).
                // Without it the range is not adjusted, and the delete goes on: a corrupt chunk must not block the
                // clear or retention delete that is the way to remove it.
                _logger.Warn($"{nameof(ClearSensorHistory)} {sensor.Id}: the value at tick {pointTicks} cannot be read ({ex.Message}); the range is not adjusted to it");
                return false;
            }

            if (bytes is not null)
            {
                latest = sensor.Convert(bytes);

                return latest.Time.Ticks <= pointTicks && pointTicks <= latest.LastUpdateTime.Ticks;
            }

            return false;
        }


        public BaseSensorModel GetSensor(Guid sensorId)
        {
            if(!TryGetSensorById(sensorId, out var sensor))
                return null;

            return sensor;
        }


        public IEnumerable<BaseSensorModel> GetSensorsByFolder(HashSet<Guid> folderIds = null)
        {
            bool GetAnySensor(BaseSensorModel _) => true;
            bool GetSensorByFolder(BaseSensorModel sensor) => folderIds.Contains(sensor.Root.FolderId ?? Guid.Empty);

            Predicate<BaseSensorModel> filter = folderIds switch
            {
                null => GetAnySensor,
                _ => GetSensorByFolder,
            };

            return _sensorsById.Where(x => filter(x.Value)).Select(x => x.Value).ToList();
        }

        public bool TryGetSensorByPath(Guid productId, string path, out BaseSensorModel sensor)
        {
            if (!_cache.TryGetValue(productId, out var value))
            {
                sensor = null;
                return false;
            }

            return value.Sensors.TryGetValue(path, out sensor);
        }

        public void SendAlertMessage(AlertMessage message)
        {
            if (message.IsEmpty)
                return;

            var sensorId = message.SensorId;

            if (!TryGetSensorById(sensorId, out var sensor) || !sensor.CanSendNotifications)
                return;

            var product = GetProductByName(sensor.RootProductName);

            if (product == null || !product.FolderId.HasValue)
                return;

            //TODO: move to Policy => GetParentChats when FolderModel will be moved into Core project
            List<Guid> folderChats = GetFolderChats(product.FolderId.Value);

            if (folderChats.Count != 0)
            {
                foreach (AlertResult alert in message)
                {
                    foreach (Guid folderId in folderChats)
                    {
                        alert.Destination.Chats.Add(folderId);
                    }
                }
            }

            _logger.Debug($"TSend: NewAlertMessageEvent Invoke");
            NewAlertMessageEvent?.Invoke(message.ApplyFolder(product));
        }


        private List<Guid> GetFolderChats(Guid folderId)
        {
            FolderEventArgs args = new FolderEventArgs(folderId);
            FillFolderChats?.Invoke(args);

            if (!string.IsNullOrEmpty(args.Error))
                _logger.Error($"Loading folder temegrem chats error: {args.Error}");

            return args.ChatIDs;
        }


        private void SensorUpdateViewAndNotify(BaseSensorModel sensor)
        {
            SensorUpdateView(sensor);

            if (!sensor.Notifications.IsEmpty)
            {
                SendNotification(sensor.Id, sensor.Notifications);
            }
            else
            {
                if (!sensor.ConfirmationResult.IsEmpty)
                    _confirmationManager.UpdateNotifications(sensor.Id, sensor.ConfirmationResult);
            }
        }

        private void SendNotification(Guid sensorId, PolicyResult result) => _confirmationManager.RegisterNotification(sensorId, result);

        // Reachable from inside a sensor's initialization lock via SetExpiredSnapshot (#1296), so
        // subscribers must not block. Reasoning: aicontext/features/server/overview.md.
        private void SensorUpdateView(BaseSensorModel sensor) => ChangeSensorEvent?.Invoke(sensor, ActionType.Update);


        public IAsyncEnumerable<List<BaseValue>> GetSensorValues(HistoryRequestModel request)
        {
            if (!TryGetProductByKeyInternal(request.Key, out var product, out _) ||
                !TryGetSensor(request.PathParts, product, null, out var sensor, out _))
                return null;

            if (sensor is null)
                return null;

            var count = request.Count switch
                {
                    > 0 => Math.Min(request.Count.Value, MaxHistoryCount),
                    < 0 => Math.Max(request.Count.Value, -MaxHistoryCount),
                    _ => MaxHistoryCount
                };

            return count > 0
                ? GetSensorValuesPageInternal(sensor, request.From, request.To ?? DateTime.UtcNow.AddDays(1), count,
                    request.Options)
                : GetSensorValuesPageInternal(sensor, DateTime.MinValue, request.From, count, request.Options);
        }

        private ValueTask<List<BaseValue>> GetSensorValues(Guid sensorId, SensorHistoryRequest request) =>
            GetSensorValuesPage(sensorId, request.From, request.To, request.Count, request.Options).Flatten();

        public IAsyncEnumerable<List<BaseValue>> GetSensorValuesPage(Guid sensorId, DateTime from, DateTime to, int count, RequestOptions options = default)
        {

            var sensor = GetSensor(sensorId);
            return GetSensorValuesPageInternal(sensor, from, to, count, options);
        }

        // A query, not a mutation: the CDict indexer would GetOrAdd a default
        // entry for every id asked about (#1387 review, round 4).
        public bool IsFileHistoryReadInProgress(Guid sensorId) =>
            _fileHistoryLocks.TryGetValue(sensorId, out var busy) && busy;

        private async IAsyncEnumerable<List<BaseValue>> GetSensorValuesPageInternal(BaseSensorModel sensor, DateTime from, DateTime to, int count, RequestOptions options = default)
        {
            bool IsNotTimout(BaseValue value) => !value.IsTimeout;

            if (sensor is FileSensorModel && !TryAcquireFileHistoryLock(sensor.Id))
                yield return new List<BaseValue>();
            else
            {
                try
                {
                    var includeTtl = options.HasFlag(RequestOptions.IncludeTtl);

                    if (sensor.AggregateValues && IsBorderedValue(sensor, from.Ticks - 1, out var latest) &&
                        (includeTtl || IsNotTimout(latest)))
                        from = latest.Time;

                    var result = new List<BaseValue>(_database.SensorValuesPageCount);
                    var totalCount = 0;
                    var requestedCount = Math.Abs(count);

                    await foreach (var byteValue in _database.GetSensorValues(sensor.Id, from, to))
                    {
                        var convertedValue = sensor.Convert(byteValue);
                        if (!includeTtl && convertedValue.IsTimeout)
                            continue;

                        result.Add(convertedValue);
                        totalCount++;

                        if (result.Count == _database.SensorValuesPageCount)
                        {
                            yield return result.ToList();
                            result.Clear();
                        }

                        if (requestedCount == totalCount)
                        {
                            yield return result.ToList();
                            yield break;
                        }
                    }

                    yield return result.ToList();
                }
                finally
                {
                    // Every exit path must release the per-sensor file-history lock:
                    // the count-reached `yield break` above used to SKIP the release
                    // when it was plain trailing code, latching the lock forever —
                    // every later history read of that sensor answered an empty
                    // page until restart (#1386 review, pass 3). try/finally with
                    // yields inside is legal in an async iterator.
                    if (sensor is FileSensorModel)
                        _fileHistoryLocks[sensor.Id] = false;
                }
            }
        }

        // Atomic acquire of the per-sensor file-history lock: the previous
        // read-then-set could interleave two readers through the same gap (both
        // read false, both set true, both streamed — the "crutch" existed to
        // prevent exactly that, so it must actually prevent it, #1387 review r3).
        private bool TryAcquireFileHistoryLock(Guid sensorId) =>
            _fileHistoryLocks.TryAdd(sensorId, true) ||
            _fileHistoryLocks.TryUpdate(sensorId, true, false);



        // GetSensorValuesPageInternalOld was deleted (#1387 review, round 3):
        // unreferenced dead code carrying the ORIGINAL latch bug (trailing lock
        // release that the count-reached exit skips) — a copy-paste source for
        // reintroducing it next door.

        public SensorHistoryInfo GetSensorHistoryInfo(Guid sensorId)
        {

            var (dataCnt, keysSize, valueSize) = _database.CalculateSensorHistorySize(sensorId);

            return new SensorHistoryInfo
            {
                ValuesSizeBytes = valueSize,
                KeysSizeBytes = keysSize,
                DataCount = dataCnt,
            };
        }

        public NodeHistoryInfo GetNodeHistoryInfo(Guid nodeId)
        {
            void CalculateHistoryInfo(ProductModel model, NodeHistoryInfo rootInfo)
            {
                if (model.IsEmpty)
                    return;

                foreach (var (sensorId, _) in model.Sensors)
                    rootInfo.SensorsInfo.Add(sensorId, GetSensorHistoryInfo(sensorId));

                foreach (var (nodeId, subNode) in model.SubProducts)
                {
                    var subNodeInfo = new NodeHistoryInfo();

                    CalculateHistoryInfo(subNode, subNodeInfo);

                    rootInfo.SubnodesInfo.Add(nodeId, subNodeInfo);
                }
            }


            var nodeInfo = new NodeHistoryInfo();

            if (TryGetProduct(nodeId, out var nodeModel))
                CalculateHistoryInfo(nodeModel, nodeInfo);

            return nodeInfo;
        }


        public async Task RemoveChatsFromPoliciesAsync(Guid folderId, List<Guid> chats, InitiatorInfo initiator)
        {
            if (chats.Count == 0)
                return;

            var chatsHash = new HashSet<Guid>(chats);
            var forceInitiator = InitiatorInfo.AsSystemForce("RemoveChatsFromPolicies");

            // Collect every product (including sub-products) and sensor in the folder.
            // Mutations are dispatched to each entity's own queue so no sensor.Policies or
            // product.Policies is touched from outside its queue thread.
            var branchProducts = new List<ProductModel>();
            var branchSensors = new List<BaseSensorModel>();

            foreach (var rootProduct in GetProducts().Where(p => p.FolderId == folderId))
                CollectBranch(rootProduct, branchProducts, branchSensors);

            var productTasks = branchProducts
                .Where(p => p.Policies.TTLPolicies.Any(t => CanRemoveChatsFromPolicy(t.Destination, chatsHash)))
                .Select(product => Task.Run(async () =>
                {
                    var productTtlUpdates = new List<PolicyUpdate>();
                    foreach (var ttl in product.Policies.TTLPolicies)
                    {
                        if (!TryGetPolicyUpdate(ttl, chatsHash, forceInitiator, out var ttlUpdate))
                            ttlUpdate = BuildFullPolicyCopy(ttl, forceInitiator);

                        productTtlUpdates.Add(ttlUpdate);
                    }

                    var update = new ProductUpdate
                    {
                        Id = product.Id,
                        TTLPolicies = productTtlUpdates,
                        Initiator = forceInitiator,
                    };

                    // Route to the ROOT product's queue, matching UpdateProductAsync's contract.
                    // Each CachedValue owns its own queue thread; dispatching to a sub-product's
                    // own queue would race with admin edits that arrive on the root queue.
                    await ProcessRequestAsync(product.Root.Id, update);
                }));

            var sensorTasks = branchSensors
                .Select(sensor => ProcessRequestAsync(sensor.Root.Id, new RemoveChatsFromSensorRequest(sensor.Id, chatsHash, forceInitiator)));

            try
            {
                await Task.WhenAll(productTasks.Concat(sensorTasks));
            }
            catch (Exception ex)
            {
                // Exception-first overload: NLog binds Error(string, Exception)
                // to the structured-template method and silently drops the
                // exception when the message has no placeholder.
                _logger.Error(ex, $"An error was occurred while removing chats {string.Join(',', chats)} from folder {folderId} policies");
            }
        }

        // #1409: a schedule being deleted must not leave dangling ScheduleIds
        // on policies — they fail open at evaluation (#1405) and log a
        // missing-id error on lookups. Owners of the reference: sensor
        // policies (regular and TTL), product TTL policies, and alert
        // templates (a template surviving with the id re-mints it on every
        // matching sensor). Ordering, completion contract and residuals:
        // aicontext/features/server/alerts/feature.md (#1409).
        // The result reports COMPLETION and the method never throws: any
        // per-entity HARD failure (queue result, sensor or template persist)
        // or a cancellation marks the detach incomplete, so the caller must
        // NOT delete the schedule over an incomplete detach. SOFT per-policy
        // rebuild noise (update applied and persisted) does not block — see
        // DetachAlertScheduleFromSensor (#1409 review round 5).
        public async Task<TaskResult> DetachAlertScheduleFromPoliciesAsync(Guid scheduleId, CancellationToken token = default)
        {
            var errors = new List<string>();

            try
            {
                if (token.IsCancellationRequested)
                    return IncompleteDetach(scheduleId, ["cancelled before any work was dispatched"]);

                var initiator = InitiatorInfo.AsSystemForce("DetachAlertSchedule");

                // One cancellation event yields ONE error entry (#1409
                // review round 5): the first walk that observes the
                // cancelled token returns immediately — the follow-up walks
                // would only re-describe the same event in extra flash
                // slots. Already-dispatched queue items are left to finish
                // on their own (their outcome stays in the Error log); the
                // detach is non-Ok either way, so the schedule survives
                // for the operator's retry.
                if (!DetachAlertScheduleFromTemplates(scheduleId, token, errors))
                {
                    errors.Add("cancelled during the template walk");
                    return IncompleteDetach(scheduleId, errors);
                }

                var productTasks = new List<Task<TaskResult>>();

                // Raw per-root chunk-error lists (no IncompleteDetach wrap —
                // the wrap happens ONCE, at the aggregate, below).
                var sensorRootTasks = new List<Task<List<string>>>();

                // Product arm: the full-list update is built ON the queue
                // thread (inside the request handler), so a TTL policy added
                // between this walk and the handler's execution is not
                // silently dropped by the full-list semantics.
                foreach (var product in GetProducts().SelectMany(EnumerateProducts))
                {
                    if (token.IsCancellationRequested)
                    {
                        errors.Add("cancelled during the product walk");
                        return IncompleteDetach(scheduleId, errors);
                    }

                    if (!product.Policies.TTLPolicies.Any(t => t.ScheduleId == scheduleId))
                        continue;

                    // Route to the ROOT product's queue — see the comment in
                    // RemoveChatsFromPoliciesAsync for why dispatching to a
                    // sub-product's own queue would race with admin edits.
                    var request = new DetachAlertScheduleFromProductRequest(product.Id, scheduleId, initiator);
                    productTasks.Add(DetachAndReportAsync(product.Root.Id, request, scheduleId, token));
                }

                // Sensor arm: matching sensors are batched per ROOT product in
                // CHUNKS — one multi-thousand-sensor item would monopolize the
                // root product's queue (the same queue AddSensorValueAsync
                // uses). Chunks of one root are dispatched SEQUENTIALLY, each
                // awaited before the next is enqueued: the bounded channel
                // accepts writes synchronously while capacity is free, so
                // eagerly created chunk tasks filled the queue back-to-back
                // and a concurrent ingestion item landed behind every chunk
                // anyway — sequential dispatch is what actually lets data
                // interleave between chunks. Roots still drain in parallel.
                foreach (var sensorsByRoot in GetSensorsByAlertSchedule(scheduleId).GroupBy(sensor => sensor.Root.Id))
                {
                    if (token.IsCancellationRequested)
                    {
                        errors.Add("cancelled during the sensor walk");
                        return IncompleteDetach(scheduleId, errors);
                    }

                    sensorRootTasks.Add(DetachRootSequentiallyAsync(sensorsByRoot, scheduleId, initiator, token));
                }

                // WhenAll completes immediately over an empty task list, so
                // the "nothing referenced the schedule" walk needs no special
                // case — the detach is trivially complete.
                errors.AddRange((await Task.WhenAll(productTasks)).Where(result => !result.IsOk).Select(result => result.Error));

                // The per-root chunk errors arrive RAW (unwrapped — see
                // DetachRootSequentiallyAsync), so they fold into ONE
                // wrapping level here (#1409 review round 5).
                foreach (var rootErrors in await Task.WhenAll(sensorRootTasks))
                    errors.AddRange(rootErrors);
            }
            catch (Exception ex)
            {
                // Per-entity failures are reported per arm (queue results are
                // checked, per-sensor and template persists are collected);
                // this catch is only for the caller-thread walk blowing up —
                // reported as an incomplete detach so the caller does not
                // delete the schedule over an unknown state (#1409).
                _logger.Error(ex, $"An error was occurred while detaching alert schedule {scheduleId} from policies");
                errors.Add($"the tree walk failed: {ex.Message}");
            }

            return errors.Count == 0 ? TaskResult.Ok : IncompleteDetach(scheduleId, errors);
        }

        // Bounded aggregate: the detach result reaches the operator through a
        // cookie-backed TempData flash, so a mass outage's per-entity errors
        // are truncated here — the full per-entity detail is Error-logged in
        // the arms above (#1409). The cap is TWO-sided (#1409 review round
        // 5): an item-count cap AND a hard character budget — a handful of
        // long exception messages could already exceed the browser's ~4 KB
        // cookie limit, and an oversized TempData payload is silently
        // dropped (clean Index page, no error, schedule not deleted). Both
        // cut-offs point at the server log. Internal consts so the pins in
        // AlertScheduleDetachTests assert against the real budgets.
        internal const int MaxReportedDetachErrors = 5;
        internal const int MaxDetachErrorCharacters = 1500;

        private static TaskResult IncompleteDetach(Guid scheduleId, List<string> errors)
        {
            var details = errors.Count <= MaxReportedDetachErrors
                ? string.Join("; ", errors)
                : $"{string.Join("; ", errors.Take(MaxReportedDetachErrors))}; and {errors.Count - MaxReportedDetachErrors} more (see the server log)";

            var message = $"detach of alert schedule {scheduleId} did not complete ({details})";

            if (message.Length <= MaxDetachErrorCharacters)
                return TaskResult.FromError(message);

            const string tail = " ... (see the server log)";
            var cut = MaxDetachErrorCharacters - tail.Length;

            // Do not split a UTF-16 surrogate pair at the cut boundary.
            if (char.IsHighSurrogate(message[cut]))
                cut--;

            return TaskResult.FromError(string.Concat(message.AsSpan(0, cut), tail));
        }

        // One root's sensor chunks, awaited one-by-one — see the sensor-arm
        // comment in DetachAlertScheduleFromPoliciesAsync for why the chunks
        // must not be enqueued eagerly. Chunk-level failures (queue results
        // plus the per-sensor failures the handler collects into the request)
        // are returned as a RAW message list (#1409 review round 5): the
        // caller folds them into the detach's single wrapping level instead
        // of nesting an IncompleteDetach per root, which re-repeated the
        // prefix per root and could overflow the cookie flash.
        private async Task<List<string>> DetachRootSequentiallyAsync(
            IGrouping<Guid, BaseSensorModel> sensorsByRoot, Guid scheduleId, InitiatorInfo initiator, CancellationToken token)
        {
            var chunkErrors = new List<string>();

            foreach (var chunk in sensorsByRoot.Chunk(DetachSensorsChunkSize))
            {
                if (token.IsCancellationRequested)
                {
                    chunkErrors.Add("cancelled during chunk dispatch");
                    break;
                }

                var request = new DetachAlertScheduleFromSensorsRequest(
                    [.. chunk.Select(sensor => sensor.Id)], scheduleId, initiator, []);

                var result = await DetachAndReportAsync(sensorsByRoot.Key, request, scheduleId, token);

                if (!result.IsOk)
                    chunkErrors.Add(result.Error);

                // Per-sensor failures logged by the queue handler; reading
                // them here is ordered by the chunk round-trip completing
                // first.
                chunkErrors.AddRange(request.Errors);
            }

            return chunkErrors;
        }

        // Shared dispatch tail for both detach arms: ProcessRequestAsync
        // never throws (queue failures come back as TaskResult), and its own
        // log line carries no schedule or product context — add both here so
        // a failed detach is actionable (#1409). The queue result is also
        // RETURNED: it is one of the signals the detach's completion
        // TaskResult aggregates.
        private async Task<TaskResult> DetachAndReportAsync(Guid rootProductId, IUpdateRequest request, Guid scheduleId, CancellationToken token)
        {
            var result = await ProcessRequestAsync(rootProductId, request, token);

            if (!result.IsOk)
                _logger.Error($"Failed to detach alert schedule {scheduleId} on root product {rootProductId}: {result.Error}");

            return result;
        }

        // #1409: templates are detached PERSIST-FIRST through the
        // failure-propagating UpdateAlertTemplate (the template already
        // exists, so the row Put alone is the upsert); only on a successful
        // write are the in-memory ids nulled — a failed write leaves the
        // template carrying the id so the operator's Remove retry re-runs
        // the detach. Returns false when the token aborted the walk mid-way
        // (the same abort semantics as the two dispatch loops); per-template
        // persist failures are logged AND appended to `errors` — they leave
        // the dangling id in place, so the detach counts as incomplete.
        // RESIDUAL (#1409 review round 5, feature.md): this walk runs on the
        // HTTP thread and nulls ids on LIVE template models — a sensor
        // created during the walk can still mint a policy carrying a
        // not-yet-nulled ScheduleId via ApplyTemplateToSensor; the
        // ReferenceEquals guard below covers template SAVES, not reads.
        // Backstopped by the fail-open lookup + throttled report.
        // Full ordering rationale: feature.md (#1409).
        private bool DetachAlertScheduleFromTemplates(Guid scheduleId, CancellationToken token, List<string> errors)
        {
            foreach (var template in _alertTemplates.Values)
            {
                if (token.IsCancellationRequested)
                    return false;

                if (!TemplateReferencesSchedule(template, scheduleId))
                    continue;

                // Lost-update guard: AddAlertTemplateAsync REPLACES the
                // dictionary entry on every save, so a save that interleaved
                // with this walk makes the snapshotted model stale — writing
                // its entity would revert the operator's edit in storage,
                // not just restore the id. Re-read right before the write
                // and skip when the entry was replaced; the save's own
                // persist is authoritative. Not atomic with the Put — the
                // residual window is the Put itself (feature.md, #1409).
                if (!_alertTemplates.TryGetValue(template.Id, out var current) || !ReferenceEquals(current, template))
                    continue;

                try
                {
                    _database.UpdateAlertTemplate(BuildDetachedTemplateEntity(template, scheduleId));
                }
                catch (Exception ex)
                {
                    // Memory untouched on purpose — the retry must still see
                    // the dangling ids to detach.
                    _logger.Error(ex, $"An error was occurred while detaching alert schedule {scheduleId} from alert template {template.Id}");
                    errors.Add($"alert template {template.Id} persist failed: {ex.Message}");
                    continue;
                }

                NullTemplateScheduleIds(template, scheduleId);
            }

            return true;
        }

        private static bool TemplateReferencesSchedule(AlertTemplateModel template, Guid scheduleId) =>
            (template.Policies ?? Enumerable.Empty<Policy>()).Any(p => p.ScheduleId == scheduleId) ||
            (template.TtlEntries ?? Enumerable.Empty<TtlEntry>()).Any(e => e.Policy.ScheduleId == scheduleId);

        // The stored image of the template with the deleted schedule's
        // references cleared — built from ToEntity() WITHOUT mutating the
        // live model, so a failed persist below leaves nothing half-applied.
        private static AlertTemplateEntity BuildDetachedTemplateEntity(AlertTemplateModel template, Guid scheduleId)
        {
            var entity = template.ToEntity();

            return entity with
            {
                Policies = DetachEntityPolicies(entity.Policies, scheduleId),
                TTLPolicies = DetachEntityPolicies(entity.TTLPolicies, scheduleId),
            };
        }

        // AlertTemplateModel.ToEntity always emits a non-null list (`?? []`),
        // so no null branch here. A malformed stored ScheduleId (not 16
        // bytes) is treated as "no id" — the same semantics as Policy.Apply
        // and AlertTemplateDtoMapper — instead of throwing from new Guid(...).
        private static List<PolicyEntity> DetachEntityPolicies(List<PolicyEntity> policies, Guid scheduleId) =>
            policies.Select(p => p.ScheduleId is { Length: 16 } id && new Guid(id) == scheduleId
                ? p with { ScheduleId = [] }
                : p).ToList();

        private static void NullTemplateScheduleIds(AlertTemplateModel template, Guid scheduleId)
        {
            foreach (var policy in template.Policies ?? Enumerable.Empty<Policy>())
            {
                if (policy.ScheduleId == scheduleId)
                    policy.ScheduleId = null;
            }

            foreach (var entry in template.TtlEntries ?? Enumerable.Empty<TtlEntry>())
            {
                if (entry.Policy.ScheduleId == scheduleId)
                    entry.Policy.ScheduleId = null;
            }
        }

        private static void CollectBranch(ProductModel product, List<ProductModel> products, List<BaseSensorModel> sensors)
        {
            products.Add(product);

            foreach (var (_, sensor) in product.Sensors)
                sensors.Add(sensor);

            foreach (var (_, subProduct) in product.SubProducts)
                CollectBranch(subProduct, products, sensors);
        }

        // Lazy branch walk for pre-scans that only filter a handful of
        // products (the #1409 detach): unlike CollectBranch it materializes
        // nothing — the caller enumerates and discards.
        private static IEnumerable<ProductModel> EnumerateProducts(ProductModel product)
        {
            yield return product;

            foreach (var (_, subProduct) in product.SubProducts)
                foreach (var nested in EnumerateProducts(subProduct))
                    yield return nested;
        }

        private void RemoveChatsFromSensor(RemoveChatsFromSensorRequest request)
        {
            if (!TryGetSensorById(request.SensorId, out var sensor))
                return;

            var chats = request.Chats;
            var initiator = request.Initiator;

            List<PolicyUpdate> sensorTtlUpdates = null;
            if (sensor.Policies.TTLPolicies.Any(t => CanRemoveChatsFromPolicy(t.Destination, chats)))
            {
                sensorTtlUpdates = new List<PolicyUpdate>(sensor.Policies.TTLPolicies.Count);

                foreach (var ttl in sensor.Policies.TTLPolicies)
                {
                    if (!TryGetPolicyUpdate(ttl, chats, initiator, out var ttlUpdate))
                        ttlUpdate = BuildFullPolicyCopy(ttl, initiator);

                    sensorTtlUpdates.Add(ttlUpdate);
                }
            }

            List<PolicyUpdate> policiesUpdate = null;
            if (sensor.Policies.Any(p => CanRemoveChatsFromPolicy(p.Destination, chats)))
            {
                policiesUpdate = new List<PolicyUpdate>(sensor.Policies.Count());

                foreach (var policy in sensor.Policies)
                {
                    if (!TryGetPolicyUpdate(policy, chats, initiator, out var policyUpdate))
                        policyUpdate = BuildFullPolicyCopy(policy, initiator);

                    policiesUpdate.Add(policyUpdate);
                }
            }

            if (policiesUpdate is null && sensorTtlUpdates is null)
                return;

            var update = new SensorUpdate
            {
                Id = sensor.Id,
                Policies = policiesUpdate,
                TTLPolicies = sensorTtlUpdates,
                Initiator = initiator,
            };

            TryUpdateSensor(update, out _);
        }


        // One queue pass for every matching sensor of a root branch (#1409):
        // the Remove POST pays one queue round-trip per CHUNK of sensors
        // (DetachSensorsChunkSize) instead of one per sensor, all on this
        // same queue thread. Per-sensor failures are appended to the
        // request's error bag — the dispatcher folds them into the detach's
        // completion TaskResult after the round-trip completes.
        private void DetachAlertScheduleFromSensors(DetachAlertScheduleFromSensorsRequest request)
        {
            foreach (var sensorId in request.SensorIds)
            {
                var failure = DetachAlertScheduleFromSensor(sensorId, request.ScheduleId, request.Initiator);

                if (failure is not null)
                    request.Errors?.Add(failure);
            }
        }

        // #1409: queue-thread counterpart of the product arm — the full-list
        // update is built from the LIVE product.Policies here (not from a
        // caller-thread snapshot), so a TTL policy added between the dispatch
        // walk and this execution rides through instead of being dropped by
        // the full-list semantics. UpdateProduct persists and throws on DB
        // failure; the queue converts that into the reported TaskResult.
        private void DetachAlertScheduleFromProduct(DetachAlertScheduleFromProductRequest request)
        {
            if (!_tree.TryGetValue(request.ProductId, out var product))
                return;

            if (!product.Policies.TTLPolicies.Any(t => t.ScheduleId == request.ScheduleId))
                return;

            // Full-list semantics: re-assert EVERY TTL policy of the
            // product, patching only the matching ScheduleId.
            var update = new ProductUpdate
            {
                Id = product.Id,
                TTLPolicies = product.Policies.TTLPolicies
                    .Select(ttl => DetachFromSchedule(ttl, request.ScheduleId, request.Initiator))
                    .ToList(),
                Initiator = request.Initiator,
            };

            UpdateProduct(update);
        }

        // #1409: null out ScheduleId on the sensor's policies that point at the
        // schedule being deleted, so the persisted policy degrades to schedule-less
        // semantics instead of keeping a dangling id. Full-list semantics like
        // RemoveChatsFromSensor: the update re-asserts EVERY policy of the sensor,
        // patching only the matching ScheduleId — a partial list would drop the rest.
        // Returns null on a clean detach, the failure description otherwise.
        private string DetachAlertScheduleFromSensor(Guid sensorId, Guid scheduleId, InitiatorInfo initiator)
        {
            if (!TryGetSensorById(sensorId, out var sensor))
                return null;

            List<PolicyUpdate> sensorTtlUpdates = null;
            if (sensor.Policies.TTLPolicies.Any(t => t.ScheduleId == scheduleId))
            {
                sensorTtlUpdates = new List<PolicyUpdate>(sensor.Policies.TTLPolicies.Count);

                foreach (var ttl in sensor.Policies.TTLPolicies)
                    sensorTtlUpdates.Add(DetachFromSchedule(ttl, scheduleId, initiator));
            }

            List<PolicyUpdate> policiesUpdate = null;
            if (sensor.Policies.Any(p => p.ScheduleId == scheduleId))
            {
                policiesUpdate = new List<PolicyUpdate>();

                foreach (var policy in sensor.Policies)
                    policiesUpdate.Add(DetachFromSchedule(policy, scheduleId, initiator));
            }

            if (policiesUpdate is null && sensorTtlUpdates is null)
                return null;

            var update = new SensorUpdate
            {
                Id = sensor.Id,
                Policies = policiesUpdate,
                TTLPolicies = sensorTtlUpdates,
                Initiator = initiator,
            };

            // Unlike a dispatched SensorUpdate (whose failure the queue handler
            // logs), this direct call would otherwise drop the error silently —
            // the dangling id would stay in storage with no trace (#1409).
            // The failure semantics are SPLIT by the TryUpdateSensor return
            // value (#1409 review round 5), same split as ApplyTemplateToSensor:
            //
            // HARD (false): the sensor was gone, the in-memory update threw, or
            // the DB write failed — the dangling id may survive in storage, so
            // the failure is RETURNED: it marks the whole detach incomplete and
            // the controller keeps the schedule alive for the retry.
            if (!TryUpdateSensor(update, out var error))
            {
                _logger.Error($"Detach of schedule {scheduleId} from sensor {sensorId} failed: {error}");
                return $"sensor {sensorId} detach failed: {error}";
            }

            // SOFT (true with a non-empty error): the update was applied AND
            // persisted, but a per-policy rebuild failed — validation noise of
            // the "AnyType Value condition re-asserted on a bar sensor" class
            // feature.md documents for the apply path. A deterministic noise
            // policy must not make the schedule permanently undeletable, so
            // this arm is NOT returned: the deletion proceeds, and whatever
            // reference that policy kept degrades to the documented backstop
            // — fail-open lookup (#1405) plus the throttled missing-id
            // report. The soft error is WARNED once by TryUpdateSensor's
            // #1563 line (this caller passes no failure collector); this
            // detach-specific Debug line carries the scheduleId context that
            // generic warn cannot — without it, the log cannot tell a detach
            // entry apart from a TryAddOrUpdateSensor or chat-removal update
            // over the same sensor (#1563 review).
            if (!string.IsNullOrEmpty(error))
                _logger.Debug($"Detach of schedule {scheduleId} from sensor {sensorId}: update applied with policy errors: {error}");

            return null;
        }

        public AlertTemplateModel GetAlertTemplate(Guid id)
        {
            try
            {
                if (!_alertTemplates.TryGetValue(id, out AlertTemplateModel result))
                    return null;

                return result;
            }
            catch (Exception ex)
            {
                _logger.Error($"An error was occurred while getting alert template with id = {id}", ex);
                return null;
            }
        }


        private void ApplyTemplateToSensor(ApplyTemplateRequest request)
        {
            if (!TryGetSensorById(request.SensorId, out var sensor))
                return;

            var template = request.AlertTemplateModel;

            // The journaled fan-out initiator (#1610): the administration
            // service stamps the write's undo group onto the AlertTemplate
            // type, so every policy record this apply journals carries the
            // group link; every other caller keeps the canonical initiator.
            var initiator = request.Initiator ?? InitiatorInfo.AlertTemplate;

            // Categorize existing sensor policies by TemplateAlertId.
            // Only track the first policy per TemplateAlertId; extras become orphans to clean up.
            var existingPoliciesWithId = sensor.Policies
                .Where(p => p.TemplateId == template.Id && p.TemplateAlertId != null)
                .GroupBy(p => p.TemplateAlertId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            var existingPoliciesWithoutId = sensor.Policies
                .Where(p => p.TemplateId == template.Id && p.TemplateAlertId == null)
                .ToList();

            var existingTtlsWithId = sensor.Policies.TTLPolicies
                .Where(t => t.TemplateId == template.Id && t.TemplateAlertId != null)
                .GroupBy(t => t.TemplateAlertId!.Value)
                .ToDictionary(g => g.Key, g => g.First());

            var existingTtlsWithoutId = sensor.Policies.TTLPolicies
                .Where(t => t.TemplateId == template.Id && t.TemplateAlertId == null)
                .ToList();

            var policyUpdates = new List<PolicyUpdate>();
            var ttlPolicyUpdates = new List<PolicyUpdate>();
            var matchedSensorPolicyIds = new HashSet<Guid>();
            var matchedSensorTtlIds = new HashSet<Guid>();

            // Buffered divergence reports of preserved operator toggles:
            // collected while the update lists are built and emitted only
            // after the apply PERSISTED (TryUpdateSensor == true) — a failed
            // orphan persist or update must not leave a journal record
            // describing a preservation that never landed. Each entry also
            // carries the pre-apply rendered content, so the emission can
            // skip saves that carry no new information (see
            // ReportPreservedOperatorToggle).
            var pendingToggleReports = new List<PreservedToggleReport>();

            // Handle regular policies
            foreach (var templatePolicy in template.Policies)
            {
                Policy existing = null;

                // Try exact match by TemplateAlertId
                if (existingPoliciesWithId.TryGetValue(templatePolicy.Id, out var exact))
                {
                    existing = exact;
                }
                else
                {
                    // Fallback: match by conditions signature for legacy policies without TemplateAlertId.
                    // Remove matched policy from candidates to prevent double-matching.
                    var sig = GetSignature(templatePolicy);
                    var matchIndex = existingPoliciesWithoutId.FindIndex(p => GetSignature(p) == sig);
                    if (matchIndex >= 0)
                    {
                        existing = existingPoliciesWithoutId[matchIndex];
                        existingPoliciesWithoutId.RemoveAt(matchIndex);
                    }
                }

                if (existing != null)
                {
                    // UPDATE in-place: keep the existing policy Id; the
                    // template's IsDisabled re-syncs the sensor policy
                    // (#1606) — UNLESS a user made a per-sensor toggle: the
                    // toggle stamps a User change-table owner, and the
                    // operator's choice of IsDisabled wins over the template
                    // while the template's CONTENT still re-applies (#1077).
                    // The flags ride the update: PreservesOperatorToggle
                    // opens the CanChange gates, PreserveChangeOwnership
                    // keeps the User owner stamped as the toggle marker for
                    // the next apply. The request's journaled initiator rides
                    // here as everywhere in this apply (#1610) —
                    // AlertTemplate-typed, carrying the write's undo group.
                    // Only a USER owner marks an operator's toggle; another
                    // higher-priority owner is machinery that the apply
                    // reclaims the entry from (the template's IsDisabled
                    // lands, ownership re-stamps, nothing is reported).
                    var changeInfo = sensor.ChangeTable.Policies[existing.Id.ToString()];
                    var preserveToggle = !changeInfo.CanChange(initiator) && changeInfo.Initiator.Type == InitiatorType.User;

                    policyUpdates.Add(new PolicyUpdate(templatePolicy, initiator)
                    {
                        Id = existing.Id,
                        TemplateId = template.Id,
                        TemplateAlertId = templatePolicy.Id,
                        IsDisabled = preserveToggle ? existing.IsDisabled : templatePolicy.IsDisabled,
                        PreserveChangeOwnership = preserveToggle,
                        PreservesOperatorToggle = preserveToggle,
                    });

                    if (preserveToggle)
                        pendingToggleReports.Add(new PreservedToggleReport(existing, existing.ToString(),
                            existing.IsDisabled, templatePolicy.IsDisabled,
                            request.IsDisabledChangedAlertIds?.Contains(templatePolicy.Id) == true, IsTtl: false));

                    matchedSensorPolicyIds.Add(existing.Id);
                }
                else
                {
                    // ADD new policy
                    policyUpdates.Add(new PolicyUpdate(templatePolicy, initiator)
                    {
                        Id = Guid.NewGuid(),
                        TemplateId = template.Id,
                        TemplateAlertId = templatePolicy.Id,
                    });
                }
            }

            // Handle TTL policies
            if (template.TtlEntries is not null)
            {
                foreach (var entry in template.TtlEntries)
                {
                    var ttlPolicy = entry.Policy;
                    var ttlInterval = entry.Interval;

                    long? ttlTicks = ttlInterval?.IsFromParent == false && ttlInterval.Ticks != long.MaxValue
                        ? ttlInterval.Ticks
                        : null;

                    TTLPolicy existing = null;

                    // Try exact match by TemplateAlertId
                    if (existingTtlsWithId.TryGetValue(ttlPolicy.Id, out var exact))
                    {
                        existing = exact;
                    }
                    else if (existingTtlsWithoutId.Count > 0)
                    {
                        // Fallback: positional match for legacy TTL policies without TemplateAlertId.
                        // TTL entries rarely have distinguishable conditions, so positional matching
                        // is the best available heuristic for one-time migration of pre-TemplateAlertId data.
                        existing = existingTtlsWithoutId[0];
                        existingTtlsWithoutId.RemoveAt(0);
                    }

                    if (existing != null)
                    {
                        // Same contract as the regular-policy arm above: the
                        // template's IsDisabled re-syncs the sensor TTL
                        // policy (#1606) unless a user's per-sensor toggle
                        // holds a User change-table owner — then the
                        // operator's IsDisabled wins while the template's
                        // content (interval included) still re-applies
                        // (#1077), per-entry instead of an all-or-nothing
                        // node freeze. The journaled initiator rides as
                        // everywhere (#1610); the toggle marker is a USER
                        // owner only, like the regular arm above.
                        var changeInfo = sensor.ChangeTable.TtlPolicies[existing.Id.ToString()];
                        var preserveToggle = !changeInfo.CanChange(initiator) && changeInfo.Initiator.Type == InitiatorType.User;

                        ttlPolicyUpdates.Add(new PolicyUpdate(ttlPolicy, initiator)
                        {
                            Id = existing.Id,
                            TemplateId = template.Id,
                            TemplateAlertId = ttlPolicy.Id,
                            TTL = ttlTicks,
                            IsDisabled = preserveToggle ? existing.IsDisabled : ttlPolicy.IsDisabled,
                            PreserveChangeOwnership = preserveToggle,
                            PreservesOperatorToggle = preserveToggle,
                        });

                        if (preserveToggle)
                            pendingToggleReports.Add(new PreservedToggleReport(existing, existing.ToString(),
                                existing.IsDisabled, ttlPolicy.IsDisabled,
                                request.IsDisabledChangedAlertIds?.Contains(ttlPolicy.Id) == true, IsTtl: true));

                        matchedSensorTtlIds.Add(existing.Id);
                    }
                    else
                    {
                        ttlPolicyUpdates.Add(new PolicyUpdate(ttlPolicy, initiator)
                        {
                            Id = Guid.NewGuid(),
                            TemplateId = template.Id,
                            TemplateAlertId = ttlPolicy.Id,
                            TTL = ttlTicks,
                        });
                    }
                }
            }

            // Remove orphaned policies (belong to this template but no longer
            // matched) — PERSIST FIRST, mutate memory only on success (#1127):
            // if the write fails with the orphans already dropped from memory,
            // a retry finds nothing to remove, the stale policies stay in the
            // persisted entity, and the alert RESURRECTS after a restart —
            // the #1394 symptom, now on the surfaced-error path.
            var orphanPolicyIds = sensor.Policies
                .Where(p => p.TemplateId == template.Id && !matchedSensorPolicyIds.Contains(p.Id))
                .Select(p => p.Id)
                .ToList();
            var orphanTtlIds = sensor.Policies.TTLPolicies
                .Where(t => t.TemplateId == template.Id && !matchedSensorTtlIds.Contains(t.Id))
                .Select(t => t.Id)
                .ToList();

            // Whether the apply-update arm below will run (new/updated
            // policies). Computed once so the orphan arm can skip its own
            // sensor-row view push when TryUpdateSensor does it anyway.
            var hasUpdateWork = policyUpdates.Count > 0 || ttlPolicyUpdates.Count > 0 ||
                                matchedSensorPolicyIds.Count > 0 || matchedSensorTtlIds.Count > 0;

            if (orphanPolicyIds.Count > 0 || orphanTtlIds.Count > 0)
            {
                // Two entity writes per sensor when the edit ALSO updates
                // policies (this one + TryUpdateSensor's below) — deliberate,
                // durability over write count: merging them would mean either
                // mutating memory before this persist (reintroducing #1127's
                // unretryable state) or folding the orphan removal into the
                // update-only condition below (resurrecting #1394's skip).
                var targetEntity = sensor.ToEntity();
                var orphanPolicyIdStrings = orphanPolicyIds.Select(id => id.ToString()).ToHashSet();
                var orphanTtlIdSet = orphanTtlIds.ToHashSet();
                targetEntity.Policies.RemoveAll(orphanPolicyIdStrings.Contains);
                targetEntity.TTLPolicies.RemoveAll(p => p.Id is { Length: 16 } && orphanTtlIdSet.Contains(new Guid(p.Id)));

                try
                {
                    _database.UpdateSensor(targetEntity);
                }
                catch (Exception ex)
                {
                    // Memory untouched on purpose: the retry must still see
                    // the orphans to target.
                    request.Error = $"Failed to apply template {template.Id} to sensor {sensor.Id}: {ex.Message}";
                    _logger.Error(ex, request.Error);
                    return;
                }

                foreach (var id in orphanPolicyIds)
                    sensor.Policies.RemovePolicy(id, initiator);

                foreach (var id in orphanTtlIds)
                    sensor.Policies.RemoveTTLPolicy(id, initiator);

                sensor.Revalidate();

                // TryUpdateSensor pushes the view itself when it runs; push
                // here only when the update arm will not.
                if (!hasUpdateWork)
                    SensorUpdateView(sensor);
            }

            // Persist new/updated policies (the orphan removal is already
            // durable by here — it no longer needs an arm in this condition).
            if (hasUpdateWork)
            {
                var update = new SensorUpdate()
                {
                    Id = sensor.Id,
                    Policies = policyUpdates,
                    TTLPolicies = ttlPolicyUpdates,
                    Initiator = initiator
                };

                // Keyed to the RETURN VALUE, not the out string: false means
                // the sensor was gone or the DB write threw — the "not
                // persisted" case this channel exists for. A non-empty error
                // with `true` is per-policy noise (the DB write succeeded);
                // escalating it would turn, e.g., an AnyType template's Value
                // condition on a bar sensor into a PERMANENT 409 on every
                // save while everything persisted.
                var policyFailures = new List<PolicyUpdateFailure>();

                if (!TryUpdateSensor(update, out var error, policyFailures))
                {
                    request.Error = $"Failed to apply template {template.Id} to sensor {sensor.Id}: {error}";
                    _logger.Error(request.Error);
                }
                else
                {
                    if (!string.IsNullOrEmpty(error))
                    {
                        // Two failure kinds ride the #1401 warnings channel to the
                        // caller (rendered by every transport of
                        // AddAlertTemplateAsync), each with its own journal record
                        // naming the sensor and the reason — the same "Alert"
                        // record shape the #1394 removal records use:
                        // - REJECTED: the policy is never created — not on the
                        //   sensor, not in the DB — while the save reports
                        //   success. This is the real "partially applied" case:
                        //   Error level (#1563 review reserved it for rejections;
                        //   an error with no collected entry keeps the Error
                        //   default too — not a shape the apply produces today).
                        // - EVALUATION ERROR (#1563): the policy applied and
                        //   persisted, but its post-update revalidation threw —
                        //   nothing was skipped, so the journal must not claim
                        //   "not applied" and the log is a warn, not an error.
                        if (policyFailures.Count == 0 ||
                            policyFailures.Any(f => f.Kind == PolicyUpdateFailureKind.Rejected))
                            _logger.Error($"Template {template.Id} partially applied to sensor {sensor.Id}: {error}");
                        else
                            _logger.Warn($"Template {template.Id} applied to sensor {sensor.Id} with policy evaluation errors: {error}");

                        foreach (var failure in policyFailures)
                        {
                            request.Warnings.Add(new TemplateApplyWarning(sensor.FullPath, failure.Reason));

                            var verdict = failure.Kind == PolicyUpdateFailureKind.EvaluationError
                                ? "evaluation failed"
                                : "not applied";

                            _journalService.AddRecord(new JournalRecordModel(sensor.Id, InitiatorInfo.AlertTemplate)
                            {
                                Enviroment = "Alert collection",
                                PropertyName = "Alert",
                                OldValue = string.Empty,
                                NewValue = $"{verdict}: {failure.Reason}",
                                Path = sensor.FullPath,
                            });
                        }
                    }

                    // The buffered preserved-toggle reports are emitted only
                    // here, after the apply PERSISTED — the same success arm
                    // the #1401 rejection records write from. On the
                    // hard-failure paths above nothing is journaled: a
                    // "toggle preserved" record must describe state the apply
                    // actually landed.
                    foreach (var pending in pendingToggleReports)
                        ReportPreservedOperatorToggle(request, sensor, pending, initiator);
                }
            }
        }

        // One buffered divergence report of a preserved operator toggle —
        // built while the update lists are assembled and emitted only after
        // the apply PERSISTED. ContentBefore is the policy's rendered
        // content (the same Policy.ToString() the change journal compares)
        // captured BEFORE the update ran, so the emission can tell whether
        // this apply actually changed the policy.
        private readonly record struct PreservedToggleReport(
            Policy ExistingPolicy,
            string ContentBefore,
            bool PreservedIsDisabled,
            bool TemplateIsDisabled,
            bool TemplateIsDisabledChanged,
            bool IsTtl)
        {
            public Guid PolicyId => ExistingPolicy.Id;
        }

        // #1077: the apply re-applied a template policy whose change-table
        // owner is a user's per-sensor disable toggle — the operator's
        // IsDisabled was kept, the template's content landed. The
        // disagreement is reported, never silently re-enabled — but only
        // when THIS save carries new information: when the kept choice
        // DIVERGES from the template's isDisabled AND either the apply
        // changed the policy's rendered content or the template's
        // isDisabled for the entry changed since the previously stored
        // template (diffed in AddAlertTemplateAsync). An unchanged re-save
        // (a rename, a description edit) reports nothing — it carries
        // nothing new to report. The report runs only on the persisted
        // arm — the caller buffers it and emits it after TryUpdateSensor
        // succeeds. When the choices agree there is nothing to report —
        // the toggle marker still rides the change table for the next
        // apply.
        private void ReportPreservedOperatorToggle(ApplyTemplateRequest request, BaseSensorModel sensor,
            PreservedToggleReport report, InitiatorInfo initiator)
        {
            if (report.PreservedIsDisabled == report.TemplateIsDisabled)
                return;

            if (report.ExistingPolicy.ToString() == report.ContentBefore && !report.TemplateIsDisabledChanged)
                return;

            var kind = report.IsTtl ? "ttl policy" : "policy";

            request.Warnings.Add(new TemplateApplyWarning(sensor.FullPath,
                $"{kind} {report.PolicyId}: operator's per-sensor enable/disable choice preserved; template isDisabled={report.TemplateIsDisabled} not applied"));

            _journalService.AddRecord(new JournalRecordModel(sensor.Id, initiator)
            {
                Enviroment = "Alert collection",
                PropertyName = "Alert",
                OldValue = string.Empty,
                NewValue = $"operator toggle preserved: {kind} {report.PolicyId} keeps isDisabled={report.PreservedIsDisabled}; template isDisabled={report.TemplateIsDisabled} not applied",
                Path = sensor.FullPath,
            });
        }

        // The template alert ids (regular policies and TTL entry policies
        // alike — the id is the TemplateAlertId the apply matches sensor
        // policies by) whose IsDisabled differs between the previously
        // stored version of the template and the one being saved. The
        // production save paths build a fresh AlertTemplateModel per
        // request, so the diff sees the previous state; entries matched only
        // by id, added ones are ignored (nothing applied can hold them).
        private HashSet<Guid> GetIsDisabledChangedAlertIds(AlertTemplateModel previous, AlertTemplateModel current)
        {
            var changedIds = new HashSet<Guid>();

            if (previous is null)
                return changedIds;

            // A caller that mutates the STORED instance in place and saves it
            // again passes the same reference as both versions: the diff
            // below would compare the object with itself and silently report
            // nothing (losing every flip-only divergence report). No
            // production caller does this — say so instead of going quiet.
            if (ReferenceEquals(previous, current))
            {
                _logger.Warn($"Alert template {current?.Id} re-saved as the same in-memory instance; the isDisabled diff is empty");
                return changedIds;
            }

            foreach (var oldPolicy in previous.Policies)
            {
                var newPolicy = current.Policies?.FirstOrDefault(p => p.Id == oldPolicy.Id);

                if (newPolicy is not null && newPolicy.IsDisabled != oldPolicy.IsDisabled)
                    changedIds.Add(oldPolicy.Id);
            }

            foreach (var oldEntry in previous.TtlEntries)
            {
                var newEntry = current.TtlEntries?.FirstOrDefault(e => e.Policy.Id == oldEntry.Policy.Id);

                if (newEntry is not null && newEntry.Policy.IsDisabled != oldEntry.Policy.IsDisabled)
                    changedIds.Add(oldEntry.Policy.Id);
            }

            return changedIds;
        }

        public async Task SaveLastStateToDbAsync(CancellationToken token = default)
        {
            var products = GetProducts();

            await Parallel.ForEachAsync(products, new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = token
            }, async (product, ct) =>
            {
                await ProcessRequestAsync(product.Id, new SaveLastStateRequest(product.Id), ct);
            });
        }


        private void SaveLastStateToDb(SaveLastStateRequest request)
        {
            if (_cache.TryGetValue(request.ProductId, out var value))
            {
                foreach (var sensor in _sensorsById.Values)
                    if (sensor is IBarSensor barModel && barModel.LocalLastValue != default)
                        SaveSensorValueToDb(barModel.LocalLastValue, sensor.Id);
            }
        }


        // Result of a template save: Success/Error keep the #1394 contract
        // (false + products-naming error → the 409 with failed products);
        // Warnings (#1401) carry the per-policy VALIDATION rejections of an
        // apply that PERSISTED — one entry per rejected policy — and, since
        // #1565, one entry per path pattern that matched no sensors
        // (SensorPath = the pattern; the save persists the template anyway),
        // ordered deterministically (sensor path, then reason) so every
        // transport renders the same list. Warnings never flip Success: a
        // save that persisted is not failed over validation noise or a dead
        // pattern.
        public async Task<(bool Success, string Error, List<TemplateApplyWarning> Warnings)> AddAlertTemplateAsync(AlertTemplateModel alertTemplateModel, InitiatorInfo initiator = null, CancellationToken token = default)
        {
            var products = GetProducts().Where(x => x.FolderId == alertTemplateModel.FolderId).ToList();

            if (products.Count == 0)
                return (false, "No products found in the selected folder.", []);

            // Persist the template once before dispatching per-sensor applications.
            // This makes it visible to concurrent AddSensor calls and removes the previous
            // reliance on a queue-thread "isPrimary" side effect.
            // Capture the previous folder before replacing so the stale-sensor scan can also
            // visit sensors in the old folder when the template is moved to another folder (#1209).
            Guid? previousFolderId = null;
            if (_alertTemplates.TryGetValue(alertTemplateModel.Id, out var previousTemplate))
                previousFolderId = previousTemplate.FolderId;

            // The template alert ids whose IsDisabled changed in THIS save,
            // diffed against the previously stored version of the template —
            // the saves (besides a content change landing on a toggled
            // policy) that re-report a preserved operator toggle; see
            // ReportPreservedOperatorToggle. Empty for a first save, where
            // nothing can diverge yet (no sensor policy carries this
            // template's id).
            var isDisabledChangedIds = GetIsDisabledChangedAlertIds(previousTemplate, alertTemplateModel);

            _alertTemplates[alertTemplateModel.Id] = alertTemplateModel;
            _database.AddAlertTemplate(alertTemplateModel.ToEntity());

            // Declared ABOVE the try so an exception mid-loop still surfaces
            // whatever failures were collected before it. Captures per-sensor
            // failures — a single DB error must not silently leave the
            // template half-applied (#1394, the RemoveAlertTemplateAsync
            // pattern): UpdatesQueue converts THROWN exceptions into
            // TaskResult.FromError, while the apply path reports contained
            // TryUpdateSensor failures through request.Error — both land here.
            var failedProducts = new ConcurrentDictionary<Guid, string>();

            // #1401: per-policy validation rejections of PERSISTED applies
            // (request.Warnings, one entry per rejected policy). Concurrent:
            // applies run on per-product queue threads in parallel.
            var warnings = new ConcurrentBag<TemplateApplyWarning>();

            try
            {
                var matchedSensors = new HashSet<BaseSensorModel>();
                foreach (var path in alertTemplateModel.Paths.Where(p => !string.IsNullOrEmpty(p)))
                {
                    var pathMatched = false;

                    foreach (var product in products)
                    {
                        // A table sensor has no alerts (#1844): no template applies to it.
                        foreach (var sensor in GetSensorsByWildcard(path, alertTemplateModel.GetSensorType(), alertTemplateModel.FolderId, product.Id)
                                     .Where(s => s is not TableSensorModel))
                        {
                            matchedSensors.Add(sensor);
                            pathMatched = true;
                        }
                    }

                    // #1565: a pattern that matched nothing is still a legal save
                    // (the template may precede its sensors — see
                    // AlertTemplatePathValidation), but a clean-success answer
                    // left the caller no feedback loop at all: the dead pattern
                    // surfaced only when someone re-checked in the UI. One
                    // warning per dead pattern rides the #1401 channel —
                    // SensorPath carries the PATTERN itself, there being no
                    // sensor to name — and never flips Success.
                    if (!pathMatched)
                        warnings.Add(new TemplateApplyWarning(path,
                            "path pattern matched no sensors in the template's folder"));
                }

                // Reconcile sensors that previously held policies from this template but no longer
                // match after the edit (path, sensor-type, or folder change). Their template-derived
                // policies must be pruned, otherwise they stay attached with no template to manage
                // them (#1209). On a new-template creation no sensor carries the id yet, so this
                // scan is empty and the pass is a no-op. When the template moved folders, sensors
                // in the old folder are also scanned because they can no longer match the new folder.
                var scanProducts = products;
                if (previousFolderId is Guid oldFolder && oldFolder != alertTemplateModel.FolderId)
                    scanProducts = [.. products, .. GetProducts().Where(x => x.FolderId == oldFolder)];

                var staleSensors = new List<BaseSensorModel>();
                foreach (var product in scanProducts)
                {
                    foreach (var sensor in product.GetAllSensors())
                    {
                        if (matchedSensors.Contains(sensor))
                            continue;

                        var hasTemplateTtl = sensor.Policies.TTLPolicies.Any(t => t.TemplateId == alertTemplateModel.Id);
                        var hasTemplatePolicy = sensor.Policies.Any(p => p.TemplateId == alertTemplateModel.Id);
                        if (hasTemplateTtl || hasTemplatePolicy)
                            staleSensors.Add(sensor);
                    }
                }

                // Each sensor's policies are mutated only on its own product queue thread. A sensor
                // cannot appear in both sets because staleSensors excludes matchedSensors, so the
                // two dispatch loops are independent.
                await Parallel.ForEachAsync(matchedSensors, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Environment.ProcessorCount,
                    CancellationToken = token
                }, async (sensor, ct) =>
                {
                    var request = new ApplyTemplateRequest(sensor.Id, alertTemplateModel, initiator, isDisabledChangedIds);
                    var result = await ProcessRequestAsync(sensor.Root.Id, request, ct);

                    if (!result.IsOk || !string.IsNullOrEmpty(request.Error))
                        failedProducts.TryAdd(sensor.Root.Id, sensor.RootProductName);
                    else
                        foreach (var warning in request.Warnings)
                            warnings.Add(warning);
                });

                await Parallel.ForEachAsync(staleSensors, new ParallelOptions
                {
                    MaxDegreeOfParallelism = Environment.ProcessorCount,
                    CancellationToken = token
                }, async (sensor, ct) =>
                {
                    var request = new RemoveTemplateFromSensorRequest(sensor.Id, alertTemplateModel.Id, initiator);
                    var result = await ProcessRequestAsync(sensor.Root.Id, request, ct);

                    if (!result.IsOk)
                        failedProducts.TryAdd(sensor.Root.Id, sensor.RootProductName);
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"An error was occurred while adding alert template {alertTemplateModel}");

                // The reconcile itself failed (wildcard matching, the stale
                // scan, or the dispatch) — reporting success here would be the
                // swallow this PR removes. FIXED message: it flows into the
                // management-API 409 body, which keeps internals (DB paths,
                // key names, type details) out of responses — the exception
                // stays in the log line above.
                return (false, "Failed to apply the template to the folder's sensors; see server logs.", []);
            }

            // The partial-failure answer the DELETE side has always given
            // (#1394): a per-sensor apply failure must not read as success —
            // the template IS persisted and will keep retrying on edits, but
            // the caller needs to know some sensors did not get their alerts.
            // Warnings are NOT rendered on this arm: the 409 body keeps its
            // exact shape (#1401 renders warnings on the success answer only).
            if (failedProducts is { IsEmpty: false })
            {
                var names = string.Join(", ", failedProducts.Values.OrderBy(n => n));
                var error = $"Failed to apply template to products: {names}";
                _logger.Error($"Partial failure applying template {alertTemplateModel.Id}: {error}");
                return (false, error, []);
            }

            // Deterministic order (sensor path, then reason) so REST, MCP,
            // the cookie UI and RestoreService all render the same list.
            var orderedWarnings = warnings
                .OrderBy(w => w.SensorPath, StringComparer.Ordinal)
                .ThenBy(w => w.Reason, StringComparer.Ordinal)
                .ToList();

            return (true, null, orderedWarnings);
        }


        public List<AlertTemplateModel> GetAlertTemplateModels()
        {
            return [.. _alertTemplates.Values];
        }

        public async Task<(bool Success, string Error)> RemoveAlertTemplateAsync(Guid id, InitiatorInfo initiator = null, CancellationToken token = default)
        {
            var templateModel = GetAlertTemplate(id);

            if (templateModel == null)
                return (true, null);

            var products = GetProducts().Where(x => x.FolderId == templateModel.FolderId).ToList();

            // Collect all sensors (across products and their sub-products) that hold policies
            // from this template, then dispatch a per-sensor removal request to each sensor's
            // own product queue. This guarantees no sensor.Policies mutation happens outside
            // the owning queue thread.
            var affectedSensors = new List<BaseSensorModel>();
            foreach (var product in products)
            {
                foreach (var sensor in product.GetAllSensors())
                {
                    var hasTemplateTtl = sensor.Policies.TTLPolicies.Any(t => t.TemplateId == id);
                    if (hasTemplateTtl || sensor.Policies.Any(p => p.TemplateId == id))
                        affectedSensors.Add(sensor);
                }
            }

            // Capture per-sensor failures so a single DB error does not silently leave orphaned
            // policies behind. UpdatesQueue converts thrown exceptions into TaskResult.FromError,
            // so we inspect the returned TaskResult rather than wrapping the loop in try/catch.
            var failedProducts = new ConcurrentDictionary<Guid, string>();

            await Parallel.ForEachAsync(affectedSensors, new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = token
            }, async (sensor, ct) =>
            {
                var request = new RemoveTemplateFromSensorRequest(sensor.Id, id, initiator);
                var result = await ProcessRequestAsync(sensor.Root.Id, request, ct);

                if (!result.IsOk)
                    failedProducts.TryAdd(sensor.Root.Id, sensor.RootProductName);
            });

            if (!failedProducts.IsEmpty)
            {
                var names = string.Join(", ", failedProducts.Values.OrderBy(n => n));
                var error = $"Failed to remove template from products: {names}";
                _logger.Error($"Partial failure removing template {id}: {error}");
                return (false, error);
            }

            _alertTemplates.TryRemove(id, out _);
            _database.RemoveAlertTemplate(id);

            return (true, null);
        }


        private void RemoveTemplateFromSensor(RemoveTemplateFromSensorRequest request)
        {
            if (!TryGetSensorById(request.SensorId, out var sensor))
                return;

            var templatePolicyIds = sensor.Policies
                .Where(p => p.TemplateId == request.TemplateId)
                .Select(p => p.Id.ToString())
                .ToHashSet();

            var hasTemplateTtl = sensor.Policies.TTLPolicies.Any(t => t.TemplateId == request.TemplateId);

            if (templatePolicyIds.Count == 0 && !hasTemplateTtl)
                return;

            // Persist FIRST, mutate in-memory only on success. If UpdateSensor throws, the
            // in-memory sensor keeps its template policies so a retry of RemoveAlertTemplateAsync
            // still targets this sensor. Mutating in-memory before the DB write would leave the
            // sensor invisible to retry while the DB row still references the now-missing
            // policies — orphaning them after the template is purged on the next attempt (#1127).
            var targetEntity = sensor.ToEntity();
            targetEntity.Policies.RemoveAll(templatePolicyIds.Contains);
            targetEntity.TTLPolicies.RemoveAll(p => p.TemplateId is { Length: 16 } && new Guid(p.TemplateId) == request.TemplateId);

            _database.UpdateSensor(targetEntity);

            // The journaled strip initiator (#1610): stamped with the delete's
            // undo group by the administration service so the strip's
            // per-policy removal records link to its rollback group.
            var initiator = request.Initiator ?? InitiatorInfo.AlertTemplate;

            foreach (var policy in sensor.Policies.Where(p => p.TemplateId == request.TemplateId).ToList())
                sensor.Policies.RemovePolicy(policy.Id, initiator);

            foreach (var ttl in sensor.Policies.TTLPolicies.Where(t => t.TemplateId == request.TemplateId).ToList())
                sensor.Policies.RemoveTTLPolicy(ttl.Id, initiator);

            sensor.Revalidate();

            SensorUpdateView(sensor);
        }

        /// <summary>
        /// Builds a deterministic signature from policy conditions for legacy fallback matching.
        /// Note: only conditions are compared; alerts with identical conditions but different
        /// actions/status are indistinguishable. Only used for one-time migration of
        /// pre-TemplateAlertId data, so this limitation is acceptable.
        /// </summary>
        private static string GetSignature(Policy policy)
        {
            return string.Join("|", policy.Conditions
                .OrderBy(c => c.Property)
                .ThenBy(c => c.Operation)
                .ThenBy(c => c.Target.Value)
                .Select(c => $"{c.Property}:{c.Operation}:{c.Target}"));
        }

        // #1451: full copy of a policy for a full-list re-assert. The copy
        // constructor carries Destination/Schedule/ScheduleId/TemplateId/
        // TemplateAlertId but NOT TTL — and a null TTL in full-list
        // semantics is an explicit FromParent reset — so the interval must
        // be re-asserted here (an explicit Never degrades to FromParent).
        // Callers override only what their flow mutates; the chat-removal
        // fallbacks for policies that never held the chat override nothing.
        // Every consumer is system-initiated housekeeping (chat removal
        // #1451, schedule detach #1409) re-asserting content it does not
        // own, so the copy also opts out of change-table ownership: a
        // System initiator must not downgrade a recorded User owner and
        // release the CanChange protection that blocks later template
        // applies — including on the chat-carrier updates, where the only
        // change is folder housekeeping (a chat dropped from the
        // destination), not a user's policy edit. The opt-out covers BOTH
        // policy kinds: the TTL loop in BaseNodeModel.Update skips its
        // stamp for flagged updates, and the regular arm gates the
        // CallJournal stamp in SensorPolicyCollection.TryUpdate (the
        // journal record for a real content change still fires). The USER
        // editor path (UpdateSensorAsync with a user initiator) builds its
        // own updates and still takes ownership. See
        // PolicyUpdate.PreserveChangeOwnership, feature.md (#1409, #1451).
        private static PolicyUpdate BuildFullPolicyCopy(Policy policy, InitiatorInfo initiator) =>
            new(policy, initiator)
            {
                TTL = policy is TTLPolicy { IsTTLFromParent: false } ttl ? ttl.TTLTicks : null,
                PreserveChangeOwnership = true,
            };

        // #1409: full copy of the policy with the deleted schedule's reference
        // nulled — the copy keeps every other field (the full-list update
        // semantics re-assert the whole policy), so a ScheduleId bound to a
        // DIFFERENT schedule rides through unchanged. TTL must be re-asserted
        // explicitly (a null TTL in full-list semantics is an explicit
        // FromParent reset; an explicit Never degrades to FromParent). The
        // opt-out of change-table ownership is inherited from
        // BuildFullPolicyCopy. Full mapping notes: feature.md (#1409).
        private static PolicyUpdate DetachFromSchedule(Policy policy, Guid scheduleId, InitiatorInfo initiator) =>
            BuildFullPolicyCopy(policy, initiator) with
            {
                ScheduleId = policy.ScheduleId == scheduleId ? null : policy.ScheduleId,
            };

        private static bool TryGetPolicyUpdate(Policy policy, HashSet<Guid> chats, InitiatorInfo initiator,
            out PolicyUpdate update)
        {
            update = null;

            var destination = policy.Destination;
            if (CanRemoveChatsFromPolicy(destination, chats))
            {
                var destinationUpdate = new PolicyDestinationUpdate(destination.Chats.ExceptBy(chats, ch => ch.Key)
                    .ToDictionary(k => k.Key, v => v.Value));

                update = BuildPolicyUpdate(policy, destinationUpdate, initiator);
            }

            return update is not null;
        }

        private static bool CanRemoveChatsFromPolicy(PolicyDestination destination, HashSet<Guid> chats) =>
            destination.IsCustom && destination.Chats.Any(pair => chats.Contains(pair.Key));

        // #1451: chat removal is content-preserving — the full-list re-assert
        // may change ONLY the destination (the removed chat dropped); TTL
        // intervals, ScheduleIds and TemplateId/TemplateAlertId ride through
        // on the full copy. The field-by-field construction this replaced
        // left those fields null, and Policy.TryUpdate assigns them
        // unconditionally: TTL intervals reset to FromParent (persisted as
        // TTL = null), scheduled alerts silently became 24/7, and
        // template-owned policies became unmanaged orphans — for EVERY
        // policy of the affected entity, not just the one losing the chat.
        // The change-ownership opt-out is inherited from BuildFullPolicyCopy:
        // the dropped chat is folder housekeeping, not a user's policy edit.
        private static PolicyUpdate BuildPolicyUpdate(Policy policy, PolicyDestinationUpdate destination,
            InitiatorInfo initiator) =>
            BuildFullPolicyCopy(policy, initiator) with { Destination = destination };


        private bool TryGetSensorById(Guid id, out BaseSensorModel sensor)
        {
            return _sensorsById.TryGetValue(id, out sensor);
        }

        private void UpdatePolicy(ActionType type, Policy policy)
        {
            switch (type)
            {
                case ActionType.Add:
                    _database.AddPolicy(policy.ToEntity());
                    return;
                case ActionType.Update:
                    _database.UpdatePolicy(policy.ToEntity());
                    return;
                case ActionType.Delete:
                    _database.RemovePolicy(policy.Id);
                    return;
            }
        }

        private void AddBaseNodeSubscription(BaseNodeModel model)
        {
            // Settings records get their root product id resolved HERE
            // (#1588 review round 3): the settings collection has no node
            // reference, and without the stamp the Journal's product filter
            // hides every settings change of the product. The method group
            // matches the -= detach below.
            model.Settings.ChangesHandler += AddSettingsRecord;
            model.Policies.ChangesHandler += _journalService.AddRecord;
            model.ChangesHandler += _journalService.AddRecord;
        }

        private void RemoveBaseNodeSubscription(BaseNodeModel model)
        {
            model.Settings.ChangesHandler -= AddSettingsRecord;
            model.Policies.ChangesHandler -= _journalService.AddRecord;
            model.ChangesHandler -= _journalService.AddRecord;
        }

        private void AddSettingsRecord(JournalRecordModel record)
        {
            record.ProductId ??= RootProductIdOfRecord(record.Key.Id)?.ToString();

            _journalService.AddRecord(record);
        }

        private Guid? RootProductIdOfRecord(Guid nodeId)
        {
            if (TryGetProduct(nodeId, out var product))
                return product.Root?.Id ?? product.Id;

            return GetSensor(nodeId)?.Root?.Id;
        }

        private void SubscribeSensorToPolicyUpdate(BaseSensorModel sensor)
        {
            sensor.Policies.SensorExpired += SetExpiredSnapshot;
            sensor.Policies.Uploaded += UpdatePolicy;

            sensor.UpdateFromParentSettings += _database.UpdateSensor;
            sensor.ReadDataFromDb += GetSensorValues;

            AddBaseNodeSubscription(sensor);
        }

        private void RemoveSensorPolicies(BaseSensorModel sensor)
        {
            foreach (var policyId in sensor.Policies.Select(u => u.Id))
                sensor.Policies.RemovePolicy(policyId);

            sensor.Policies.SensorExpired -= SetExpiredSnapshot;
            sensor.Policies.Uploaded -= UpdatePolicy;

            sensor.UpdateFromParentSettings -= _database.UpdateSensor;
            sensor.ReadDataFromDb -= GetSensorValues;

            RemoveBaseNodeSubscription(sensor);
        }


        public async Task<TaskResult> AddSensorValueAsync(Guid key, Guid productId, SensorValueBase value, CancellationToken token = default)
        {
            var request = new AddSensorValueRequest(key, productId, value.Path, value.Convert());

            if (!request.TryCheckRequest(out var message))
                return TaskResult.FromError(message);

            if (!TryCheckValueKeyWritePermissions(request, out message))
                return TaskResult.FromError(message);

            await ProcessRequestAsync(productId, request, token);

            // A value the cache refused for what it is (#1991) is an error result, like the refusal of a
            // registration: sending it again is refused the same way, so the caller answers it as a
            // refusal and not as stored. Everything else is as before: Ok, also when the handler or the
            // queue failed for another reason (both are logged there).
            return request.Refusal is null ? TaskResult.Ok : TaskResult.FromError(request.Refusal);
        }


        public async Task<Dictionary<string, string>> AddSensorValuesAsync(Guid key, Guid productId, IEnumerable<SensorValueBase> values, CancellationToken token = default)
        {
            var request = new AddSensorValuesRequest(key, productId, values);

            await ProcessRequestAsync(productId, request, token);

            return request.Response;
        }


        void IUpdateHandler.ProcessRequest(IUpdatesQueue queue, IUpdateRequest item)
        {
            queue.Stopwatch.Restart();

            switch (item)
            {
                case AddSensorValueRequest request when !TryAddNewSensorValue(request, out var error):
                    // A value refused for its type was logged where it was refused (#1991), once per
                    // thousand: a line per value would flood, as a sender that got a sensor's type wrong
                    // sends it wrong on every cycle. Its text is the caller's answer (request.Refusal).
                    if (request.Refusal is null)
                        _logger.Error(error);
                    break;
                case AddSensorValuesRequest request:
                    AddNewSensorValues(request);
                    break;
                case ServerSensorValuesRequest request:
                    AddServerValues(request);
                    break;
                case SensorAddOrUpdateRequest command when !TryAddOrUpdateSensor(command, out var error, out var storeFailed):
                    // A registration refused for what it is (#2009) was logged where it was refused, once per
                    // thousand: its text is the sender's answer (command.Refusal), and a client that repeats
                    // the call would write a line each time. The other failures stay Errors, a store's included.
                    if (command.Refusal is null)
                        _logger.Error(error);

                    // A registration that failed is answered Ok, as it always was, with
                    // one exception (#1756): a failed write to the store goes back to
                    // AddOrUpdateSensorAsync as a fault. The handler must not throw to
                    // tell it: for a registration a thrown exception is a fault too.
                    if (storeFailed)
                        command.Fault = error;
                    break;
                case SensorUpdate update when !TryUpdateSensor(update, out var error):
                    _logger.Error(error);
                    break;
                case UpdateSensorValueRequestModel request:
                    UpdateSensorValue(request);
                    break;
                case ExpireSensorsRequest request:
                    CheckSensorsTimeout(request);
                    break;
                case RemoveSensorRequest request:
                    RemoveSensor(request.SensorId, request.InitiatoInfo, request.ParentId, request.PurgeIds);
                    break;
                case ApplyTemplateRequest request:
                    ApplyTemplateToSensor(request);
                    break;
                case RemoveTemplateFromSensorRequest request:
                    RemoveTemplateFromSensor(request);
                    break;
                case RemoveChatsFromSensorRequest request:
                    RemoveChatsFromSensor(request);
                    break;
                case DetachAlertScheduleFromSensorsRequest request:
                    DetachAlertScheduleFromSensors(request);
                    break;
                case DetachAlertScheduleFromProductRequest request:
                    DetachAlertScheduleFromProduct(request);
                    break;
                case ClearHistoryRequest request:
                    ClearSensorHistory(request);
                    break;
                case AddProductRequest request:
                    AddProduct(request.ProductModel);
                    break;
                case ProductUpdate request:
                    UpdateProduct(request);
                    break;
                case RemoveProductRequest request:
                    // A structural change like sensor creation and move: a move
                    // must not attach a sensor to a node being removed (ADR-0018).
                    lock (_treeStructureLock)
                        RemoveProduct(request);
                    break;
                case SaveLastStateRequest request:
                    SaveLastStateToDb(request);
                    break;
                case CheckSensorsHistoryRequest request:
                    CheckSensorHistory(request);
                    break;
                case SensorMoveRequest request:
                    MoveSensor(request);
                    break;
                case AliasValueRequest request:
                    AddAliasValue(request);
                    break;
                case SensorAliasMaintenanceRequest request:
                    MaintainAliases(request);
                    break;
                case AliasRegistrationRequest request:
                    UpdateThroughAlias(request);
                    break;
                case SensorTemplateReevaluationRequest request:
                    ReevaluateMovedSensorTemplates(request);
                    break;
                case SensorAbsorbRequest request:
                    AbsorbSensor(request);
                    break;
                case SensorMergeRefreshRequest request:
                    RefreshMergedSensor(request);
                    break;
                case LargeFileValueRequest request:
                    AddLargeFileValue(request);
                    break;
                case LargeFileCheckRequest request:
                    CheckLargeFiles(request);
                    break;
            }

            queue.Stopwatch.Stop();
            int time = (int)queue.Stopwatch.ElapsedMilliseconds;
            RequestProcessed?.Invoke(queue.Name, queue.QueueSize, time);

            if (time > 300)
                _logger.Warn($"Longtime processing request occurred: {time} ms, {item}");
        }

        private void AddNewSensorValues(AddSensorValuesRequest request)
        {
            foreach (var value in request.Values)
            {
                var addRequest = new AddSensorValueRequest(request.Key, request.ProductId, value.Path, value.Convert()) { Key = request.Key};

                if (!addRequest.TryCheckRequest(out var message))
                {
                    request.Response[addRequest.Path] = message;
                    continue;
                }

                if (!TryCheckValueKeyWritePermissions(addRequest, out message))
                {
                    request.Response[addRequest.Path] = message;
                    continue;
                }

                if (!TryAddNewSensorValue(addRequest, out var error))
                {
                    request.Response[addRequest.Path] = error;
                }
            }
        }

        // The single gate a queue-delivered value passes through to enter the
        // cache (#1452): stamp a fresh dispatch sequence onto the value, then
        // add it. The TTL resolution discriminator reachable inside TryAddValue
        // (TryValidate -> SensorTimeout -> SetExpiredSnapshot) compares this
        // stamp against the expiry's LastExpirySequence, so an ingestion path
        // that adds a value WITHOUT this gate — the UI add-value request
        // (UpdateSensorValue) builds its own value and must route through it
        // like any other add — reads it as never-new-data and silently
        // cancels its recovery Ok. The stamp is taken per VALUE by
        // Interlocked.Increment, so stamps are strictly
        // ordered in PROGRAM ORDER (see _dispatchSequence): within one batched
        // AddSensorValuesRequest item, a stale value's add stamps BEFORE the
        // expiry it triggers and a fresh value resolving the sensor in the
        // SAME item stamps AFTER it — the same-batch expiry+resolve reads
        // GENUINE, deterministically, matching the pre-#1452 wall-clock form
        // (AddNewSensorValues converts values INSIDE the item, so v2's
        // ReceivingTime postdated v1's expiry; a shared Volatile.Read stamp
        // instead made the outcome depend on unrelated queues' traffic).
        // Items on other queues interleave increments that only widen gaps,
        // never reorder same-queue stamps. Deliberately NOT used by
        // TryUpdateLastValue (ChangeLast): it replaces the last value and
        // keeps the old value's timestamps — not new data under either
        // witness — nor by the expiry marker's add in SetExpiredSnapshot:
        // that add IS the expiry, not a delivery.
        private bool TryAddValueWithDeliveryStamp(BaseSensorModel sensor, BaseValue value, out AddValueResult result)
        {
            value.DeliverySequence = Interlocked.Increment(ref _dispatchSequence);

            return sensor.TryAddValue(value, out result);
        }

        // Shared persistence for one accepted value-add (#1441). Callers capture the
        // cached newest value's time BEFORE the add so a same-timestamp pair is
        // detected: the database key is (sensorId, ticks) — a compatibility-frozen
        // format — so within one tick only the LAST WRITTEN value keeps its row; that
        // supersede is counted and logged instead of passing silently (Rule #8).
        private void PersistAddedValue(BaseSensorModel sensor, string path, Guid sensorId, BaseValue incomingValue, in AddValueResult result, DateTime? previousLastTime)
        {
            if (result.Kind == AddValueKind.OutOfOrder)
            {
                // `in` parameters cannot be captured by the deferred message
                // builders below — the value is a reference type, copy it once.
                var lateValue = result.OutOfOrderValue;

                // #1441: accepted data that cannot enter the bounded ordered cache —
                // persist the validated value directly so history keeps it. Nothing
                // else is written: the cache's newest value and its row are untouched
                // by an older sibling. For NON-aggregate sensors an out-of-order
                // write at a tick that already has a row also overwrites that row
                // (last written wins) but does not touch the supersede counter —
                // detecting it would need a read-before-write on the hot path; see
                // the wire-contract invariant. Aggregate sensors DO the read below
                // (round-7): there one row can stand for a whole run of values.
                //
                // Retention floor (#1441 round-3): the later of the KeepHistory
                // window (when configured — values older than it are purged by
                // the retention pass anyway) and the last history clear, explicit
                // or automatic retention pass (HistoryClearedTo is stamped by
                // both). Deliberately NOT Storage.From: the history load seeds it
                // with the oldest stored row, so using it would drop legitimate
                // backfill depending on the server's restart history. Without
                // any floor, a skewed or hostile clock could force open one
                // weekly LevelDB per distinct past week.
                // KNOWN LIMIT (#1441 round-5, deliberate): the floor is bounded
                // only by KeepHistory and clears. With Forever
                // retention — KeepHistory None, never cleared — it is
                // DateTime.MinValue, so such sensors accept arbitrary past
                // timestamps and the weekly-database protection does NOT apply
                // to them.
                //
                // Round-6: KeepHistory inherited from a folder reaches here as a
                // FromFolder policy carrying the FOLDER model's ticks — Forever
                // as long.MaxValue — or, for a calendar preset, the preset itself
                // (FolderPreset, #1864: UseTicks is false, and the floor shifts by
                // the calendar as for the preset set on the node). A calendar
                // preset stored before #1864 and not yet resolved at start is
                // FromFolder with 0 ticks. The retention pass treats both as
                // "never expires" (no cutoff for either), and the floor must
                // agree: shifting long.MaxValue throws and would abort the whole
                // batch loop, and shifting 0 floors at UtcNow and would refuse
                // every out-of-order value. Any ticks window too large to
                // represent below DateTime.MinValue is the same no-floor case.
                // The retention pass and this floor take one cutoff
                // (TimeIntervalModel.RetentionCutoff), so they cannot drift.
                var floor = HistoryFloor(sensor, DateTime.UtcNow);

                if (lateValue.Time < floor)
                {
                    CountAndWarnRateLimited(ref sensor.OutOfRetentionValues,
                        () => $"Out-of-order value older than the sensor's history floor, not stored (sensor '{path}', time {lateValue.Time:O}, floor {floor:O})");
                    return;
                }

                // #1441 round-7 (review P2): with AggregateValues on, one row can
                // stand for a whole run of equal values (DB key = the span's first
                // tick, LastUpdateTime = the last one). A late re-send AT the span's
                // key would replace the stored run with a count-1 value — losing
                // coverage that is already in history (pre-#1441 the re-send was
                // dropped and the row survived); a distinct-content value INSIDE the
                // span would add a row overlapping it. Probe first — the same
                // IsBorderedValue read the clear path uses — and skip the write when
                // the tick lands on or inside an existing span. Cold path only
                // (aggregate sensors' out-of-order writes); the non-aggregate
                // last-written-wins rule two comments up is unchanged.
                if (sensor.AggregateValues && IsBorderedValue(sensor, lateValue.Time.Ticks, out var aggregateSpan))
                {
                    CountAndWarnRateLimited(ref sensor.AggregateSpanOverlapsSkipped,
                        () => $"Out-of-order value not stored: its tick lands on an aggregated span row it would replace or overlap (sensor '{path}', time {lateValue.Time:O}, span {aggregateSpan.Time:O}..{aggregateSpan.LastUpdateTime:O})");
                    return;
                }

                SaveSensorValueToDb(lateValue, sensorId);

                // The row just written is the oldest one whenever it precedes
                // Storage.From (From is MinValue until a restart seeds it with
                // the oldest row, or a clear raises it): ClearSensorHistory and
                // the retention pass both delete starting AT From, so a From
                // above the new oldest row would leave it unremovable until a
                // restart (#1441 round-5). Min-only — a value at/above From
                // leaves it alone, and MinValue itself never widens.
                sensor.WidenFrom(lateValue.Time);

                CountAndWarnRateLimited(ref sensor.OutOfOrderValuesStored,
                    () => $"Out-of-order value stored directly (sensor '{path}', time {lateValue.Time:O}, cached newest {sensor.LastValue?.Time:O})");
                return;
            }

            if (sensor.LastDbValue != null)
            {
                SaveSensorValueToDb(sensor.LastDbValue, sensorId);

                // Cached real instant values only: an Aggregated fold rewrites the
                // merged row (no separate row existed to supersede), a timeout marker
                // never changes the cached newest value (its before/after comparison
                // would trivially match), and for bar sensors LastValue is the
                // in-progress partial, which is never written to the database at all.
                if (sensor is not IBarSensor &&
                    result.Kind == AddValueKind.Cached && !incomingValue.IsTimeout &&
                    previousLastTime?.Ticks == sensor.LastValue?.Time.Ticks)
                {
                    // Two values on one timestamp: the row written a moment ago for the
                    // same tick has just been superseded — only the last of them stays
                    // in the database.
                    CountAndWarnRateLimited(ref sensor.SameTickValuesSuperseded,
                        () => $"Same-timestamp value supersedes the previous one in the database (sensor '{path}', time {sensor.LastValue?.Time:O})");
                }
            }
        }

        // Flood-safe shape for the #1441 per-sensor diagnostics: the counted shapes
        // are steady state (a shuffled 10k-value backfill, a collector retry loop),
        // so a per-value Warn would turn the log into a self-inflicted flood. Every
        // occurrence is counted; the Warn fires on the FIRST occurrence and then on
        // every 1000th, carrying the running total so the sequence reads as a
        // periodic summary (a 10k backfill = 11 lines). The message is a deferred
        // builder (round-7): with two DateTime:O formats per line, building it for
        // every counted value would put an allocation and two date formats per value
        // on the ingest hot path just to throw 999 of every 1000 away.
        private void CountAndWarnRateLimited(ref long counter, Func<string> message)
        {
            var total = Interlocked.Increment(ref counter);

            if (IsWarnDue(total))
                _logger.Warn($"{message()} (total {total})");
        }

        // The first occurrence, then every 1000th.
        private static bool IsWarnDue(long total) => total == 1L || total % 1000L == 0L;

        // A registration refused for what it is (#2009) is a mistake of the sender, not a fault of the server: the
        // sender is answered with the refusal, and the log gets a Warn per product and path, on the first occurrence
        // and then on every 1000th, as for a value of another type. It used to be an Error line per attempt, which
        // put a script or a client repeating the call into the error log with no limit. The counters are per
        // (product, path), so that the same wrong path in two products is counted and said apart, and bounded
        // without forgetting anyone: past MaxRefusedRegistrations counted pairs no new pair is counted — the cap is
        // approximate, the check below is not one step with the add, so parallel product queues can count a few
        // pairs past it; harmless, the bound is about memory and line count, not exactness — and its refusals join
        // one shared counter, rate-limited the same way, every line carrying the refusal that reached it as a
        // sample. A full reset at the cap instead would make every refusal of a rotating crowd of paths a first
        // occurrence again, the very flood this is here to stop. A pair's entry stays while its path keeps being
        // refused (every refusal refreshes it) and expires RefusedRegistrationExpiry after the last one: the cap
        // then measures current offenders, so a burst of unique wrong paths, or the pairs of a product since
        // removed, cannot fill it for the rest of the process's life.
        private void WarnRefusedRegistration(Guid productId, string path, string refusal)
        {
            var key = (productId, path);

            if (!_refusedRegistrations.ContainsKey(key) && _refusedRegistrations.Count >= MaxRefusedRegistrations && !TrySweepExpiredRefusedRegistrations())
            {
                CountAndWarnRateLimited(ref _refusedRegistrationOverflow,
                    () => $"More than {MaxRefusedRegistrations} distinct (product, path) pairs are being refused registrations: " +
                          $"the pairs past that cap are counted together here, each refusal still answered to its sender. " +
                          $"Sample: {refusal} (product '{DescribeProduct(productId)}')");

                return;
            }

            var now = Environment.TickCount64;

            var state = _refusedRegistrations.AddOrUpdate(key,
                _ => new RefusedRegistrationState(Total: 1L, LastSeenTick: now),
                (_, current) => IsExpiredRefusedRegistration(current.LastSeenTick, now)
                    ? new RefusedRegistrationState(Total: 1L, LastSeenTick: now)
                    : new RefusedRegistrationState(Total: current.Total + 1L, LastSeenTick: now));

            if (IsWarnDue(state.Total))
                _logger.Warn($"{refusal} (product '{DescribeProduct(productId)}') (total {state.Total})");
        }

        // One (product, path) pair's refused registrations: the running total behind the rate-limited Warn,
        // and the tick of the pair's last refusal, for the expiry window.
        private readonly record struct RefusedRegistrationState(long Total, long LastSeenTick);

        // A pair's entry has expired: its path has not been refused for the window, so it is no current
        // offender — the slot is free (the sweep) and a returning refusal is a first occurrence again.
        private static bool IsExpiredRefusedRegistration(long lastSeenTick, long now) =>
            now - lastSeenTick >= (long)RefusedRegistrationExpiry.TotalMilliseconds;

        // Frees the slots of the pairs not refused for the expiry window, so a cap reached by yesterday's
        // offenders does not hide today's: called only once the cap is reached, O(bound) there, never on the
        // path below the cap. True when the dictionary is below the cap afterwards, so the caller counts
        // the new pair instead of joining the shared overflow counter.
        private bool TrySweepExpiredRefusedRegistrations()
        {
            var now = Environment.TickCount64;

            foreach (var pair in _refusedRegistrations)
                if (IsExpiredRefusedRegistration(pair.Value.LastSeenTick, now))
                    _refusedRegistrations.TryRemove(pair.Key, out _);

            return _refusedRegistrations.Count < MaxRefusedRegistrations;
        }

        // Test seam for the expiry window (round 2 of #2009): shifts every pair's last-seen stamp into the
        // PAST, so a test expires entries deterministically instead of Thread.Sleep-ing out the window.
        // Internal; no production callers.
        internal void BackdateRefusedRegistrations(long byMilliseconds)
        {
            foreach (var pair in _refusedRegistrations)
                _refusedRegistrations[pair.Key] = pair.Value with { LastSeenTick = pair.Value.LastSeenTick - byMilliseconds };
        }

        // The product a refusal's path is relative to, for its Warn line: the name when the tree still
        // holds the product, the id when it does not (a removal between the dispatch and the refusal).
        private string DescribeProduct(Guid productId) =>
            TryGetProduct(productId, out var product) ? product.DisplayName : productId.ToString();

        private bool TryAddNewSensorValue(AddSensorValueRequest request, out string error)
        {
            error = null;

            if(!TryGetSensorFromCache(request.ProductId, request.Path, out BaseSensorModel sensor))
            {
                switch (ResolveAlias(request.ProductId, request.Path, request.BaseValue.Type, out sensor))
                {
                    case AliasResolution.Forwarded:
                        // The moved sensor lives in another product: its own
                        // queue adds the value (ADR-0018).
                        Dispatch(sensor.Root, new AliasValueRequest(sensor.Id, sensor.Root.Id, request.BaseValue, Hops: 0));
                        return true;

                    case AliasResolution.None:
                        if (!TryAddSensor(request, request.BaseValue.Type, request.ProductId, DefaultAlertsOptions.None, out sensor, out error))
                            return false;
                        break;
                }
            }

            // Checked once the sensor is found or made, so every path to it is covered: the creation
            // looks the path up again under the tree's structure lock and can find there a sensor of
            // another type than the value.
            if (sensor.Type != request.BaseValue.Type)
            {
                error = RefuseValueOfAnotherType(sensor, request.Path, request.BaseValue.Type);
                request.Refusal = error;

                return false;
            }

            AddValueToSensor(sensor, request.Path, request.BaseValue);

            return true;
        }

        // A value of another type than its sensor (#1991) is refused before the add: the sensor is
        // not put into Error by a value it does not store, and nothing of the value reaches its
        // history or its counters. The returned text is the sender's answer, the error of a single
        // add and the entry of a batch response. The server's log gets one Warn per sensor on the
        // first occurrence and then on every 1000th. Unlike a singleton rejection (#1441), which is
        // steady state and stays silent, this is logged: it is a mistake of the sender, and one it
        // makes on every cycle until the sensor's type is put right.
        private string RefuseValueOfAnotherType(BaseSensorModel sensor, string path, SensorType valueType)
        {
            var sensorType = sensor.Type;

            CountAndWarnRateLimited(ref sensor.WrongTypeValuesRefused,
                () => $"A value of another type than the sensor's is refused (sensor '{path}', sensor type {sensorType}, value type {valueType})");

            return $"sensor \"{path}\" is {sensorType}, a value of type {valueType} is refused";
        }

        // The add half of TryAddNewSensorValue, shared with values that reach a
        // moved sensor through an alias of another product (AliasValueRequest).
        // False when the sensor did not take the value (blocked, or rejected);
        // only the server's own values (#1847) ask.
        private bool AddValueToSensor(BaseSensorModel sensor, string path, BaseValue value)
        {
            if (sensor.State == SensorState.Blocked)
                return false;

            // A value the sensor already holds, time and content (#1925): delivery is at-least-once (ADR-0017), and a
            // frame the server stored may come again, e.g. when a stop cut off its ack. Taken as delivered, it changes
            // nothing: no row, no alert, no EMA, no aggregate count, no out-of-order or same-tick count.
            if (IsRepeatOfStoredValue(sensor, value))
                return true;

            var added = true;

            // The previous cached newest, captured before the add: a value that
            // lands on the SAME tick as it keeps only the last row in the
            // database (the write key is (sensorId, ticks)) — that supersede is
            // counted and logged instead of passing silently (#1441).
            var previousLastTime = sensor.LastValue?.Time;

            if (TryAddValueWithDeliveryStamp(sensor, value, out var result))
                PersistAddedValue(sensor, path, sensor.Id, value, result, previousLastTime);
            else if (!value.IsTimeout)
            {
                // #1441: a value rejected here used to vanish with a clean 200 and
                // no trace. The real rejector is the singleton gate — steady state
                // when several app instances feed one singleton sensor (N-1
                // rejections per second, forever). A value of another type than the
                // sensor's, which failed the type check inside TryValidate as well,
                // is refused before the add since #1991. Count a rejection (Rule #8)
                // but deliberately log NOTHING, not even Debug: the singleton shape
                // is steady state and a per-value line would flood the log — the
                // counter is the surface. The batch response stays empty: a
                // rejected value is a sensor-level event, not a transport error,
                // and clients treat response entries as such.
                Interlocked.Increment(ref sensor.RejectedValues);
                added = false;
            }

            SensorUpdateViewAndNotify(sensor);

            return added;
        }


        // The newest value is compared in memory, and only when the tick matches. A value older than it costs one read
        // of the row at or before its tick: the path of an out-of-order value, which writes that row directly anyway.
        // An aggregated row stands for a run of equal values from its time to its last update (whether AggregateValues
        // is still on or not): a value equal to the run within that span is one the run already holds (folding it
        // again would add to the count and move the last update back). Any other row spans its own tick only. Another value, status or comment on a stored tick is not a repeat and replaces the
        // row as before.
        private bool IsRepeatOfStoredValue(BaseSensorModel sensor, BaseValue value)
        {
            if (value is null || value.IsTimeout || value is FileValue || sensor is TableSensorModel)
                return false;

            var newest = sensor.LastValue;

            if (newest is null || newest.IsTimeout)
                return false;

            var ticks = value.Time.Ticks;

            if (Holds(newest, ticks))
                return newest.HasSameContent(value);

            if (ticks > newest.Time.Ticks)
                return false;

            BaseValue stored;

            try
            {
                var bytes = _database.GetLatestValue(sensor.Id, ticks);

                if (bytes is null)
                    return false;

                stored = sensor.Convert(bytes);
            }
            catch (SealedChunkReadException)
            {
                // Not readable: the value goes on as a new one, as it did before (#1803 counts the chunk where it is found).
                return false;
            }

            return Holds(stored, ticks) && stored.HasSameContent(value);

            static bool Holds(BaseValue row, long ticks) => row.Time.Ticks <= ticks && ticks <= row.LastUpdateTime.Ticks;
        }

        private void SaveSensorValueToDb(BaseValue value, Guid sensorId, bool ignoreSnapshot = false)
        {
            _database.AddSensorValue(sensorId, value);
        }

        private void NotifyAboutProductChange(ProductModel product)
        {
            ChangeProductEvent?.Invoke(product, ActionType.Update);

            foreach (var (_, sensor) in product.Sensors)
                SensorUpdateView(sensor);

            foreach (var (_, subProduct) in product.SubProducts)
                NotifyAboutProductChange(subProduct);
        }

        private void Initialize()
        {
            _logger.Info($"{nameof(TreeValuesCache)} is initializing");

            var productEntities = RequestProducts();
            ApplyProducts(productEntities);
            CleanupProductOwnedPolicies(productEntities);

            var sensorEntities = RequestSensors();
            var policyDictionary = RequestPolicies();
            HealPolicyDictionary(sensorEntities, policyDictionary);
            ApplySensors(sensorEntities, policyDictionary);

            _logger.Info($"{nameof(IDatabaseCore.GetAccessKeys)} is requesting");
            var accessKeysEntities = _database.GetAccessKeys();
            _logger.Info($"{nameof(IDatabaseCore.GetAccessKeys)} requested");

            _logger.Info($"{nameof(accessKeysEntities)} are applying");
            ApplyAccessKeys([.. accessKeysEntities]);
            _logger.Info($"{nameof(accessKeysEntities)} applied");

            _logger.Info($"{nameof(IDatabaseCore.GetAllAlertTemplates)} is requesting");
            var alertTemlatesEntities = _database.GetAllAlertTemplates();
            _logger.Info($"{nameof(IDatabaseCore.GetAllAlertTemplates)} requested");

            _logger.Info($"{nameof(alertTemlatesEntities)} are applying");
            // GetAllAlertTemplates expands from the "AlertTemplates" index, which historically could
            // contain duplicate GUIDs. Do NOT delete templates seen more than once here — that wiped
            // every template on restart once the index had grown duplicates (see #1312). Use TryAdd so
            // the in-memory cache keeps the first occurrence per GUID; any pre-existing duplicates in
            // the LevelDB index are reported below but require manual cleanup.
            foreach (var template in alertTemlatesEntities)
            {
                var model = new AlertTemplateModel(template);
                _alertTemplates.TryAdd(model.Id, model);
            }
            if (alertTemlatesEntities.Count != _alertTemplates.Count)
                _logger.Warn($"AlertTemplates index contained duplicates: {alertTemlatesEntities.Count} entries for {_alertTemplates.Count} unique templates. Manual cleanup of the LevelDB \"AlertTemplates\" key is required to remove them.");
            _logger.Info($"{nameof(alertTemlatesEntities)} applied");

            _logger.Info($"{nameof(TreeValuesCache)} initialized");


            //TimeoutValueAfterRestartFix();
        }

        //private void TimeoutValueAfterRestartFix()
        //{
        //    foreach (var sensor in _sensorsById.Values)
        //    {
        //        if (_snapshot.Sensors.TryGetValue(sensor.Id, out var state) && state.IsExpired)
        //        {
        //            var lastValue = sensor.Convert(_database.GetLatestValue(sensor.Id, DateTime.UtcNow.Ticks));
        //            if ((!lastValue?.IsTimeout ?? false) && sensor.LastValue is not null)
        //            {
        //                var timeoutValue = sensor.GetTimeoutValue();

        //                SaveSensorValueToDb(timeoutValue, sensor.Id);
        //            }
        //        }
        //    }
        //}

        private List<ProductEntity> RequestProducts()
        {
            _logger.Info($"{nameof(IDatabaseCore.GetAllProducts)} is requesting");
            var productEntities = _database.GetAllProducts();
            _logger.Info($"{nameof(IDatabaseCore.GetAllProducts)} requested");

            return productEntities;
        }

        private List<SensorEntity> RequestSensors()
        {
            _logger.Info($"{nameof(IDatabaseCore.GetAllSensors)} is requesting");
            var sensorEntities = _database.GetAllSensors();
            _logger.Info($"{nameof(IDatabaseCore.GetAllSensors)} requested");
            
            return sensorEntities;
        }

        private Dictionary<string, PolicyEntity> RequestPolicies()
        {
            _logger.Info($"{nameof(IDatabaseCore.GetAllPolicies)} is requesting");
            var policyEntities = _database.GetAllPolicies();
            _logger.Info($"{nameof(IDatabaseCore.GetAllPolicies)} requested");

            var result = new Dictionary<string, PolicyEntity>();

            foreach (var policyEntity in policyEntities)
            {
                var key = new Guid(policyEntity.Id).ToString();
                if (!result.ContainsKey(key))
                    result.Add(key, policyEntity);
                else
                    _logger.Error($"Duplicate policy id found {key}");
            }

            return result;
        }

        // The boot path's self-heal over the policy-id index (#1407): rows
        // whose index entry was lost to the (now locked) concurrent-index race
        // are pulled back by the sensor entities' own references. Healing is
        // read-only for the database — the index is left as-is and every boot
        // heals again (two lookups per orphan), so no boot-path writes and no
        // new persistence-ordering concerns.
        private void HealPolicyDictionary(
            List<SensorEntity> sensorEntities,
            Dictionary<string, PolicyEntity> policies)
        {
            // The fetch distinguishes "absent" from "unreadable": a read
            // failure throws here and lands in the Unread bucket instead of
            // being misreported as a true orphan on the diagnosis path.
            var (healed, unresolved, unread) = PolicyIndexHealer.Heal(sensorEntities, policies, FetchPolicyRowOrThrow);

            if (healed > 0)
                _logger.Info($"Policy index self-heal: {healed} orphaned policy row(s) recovered from sensor references (#1407)");

            if (unread.Count > 0)
                _logger.Error($"Policy index self-heal could not READ {unread.Count} referenced policy row(s) (first {Math.Min(unread.Count, MaxLoggedOrphanIds)}: {string.Join(", ", unread.Take(MaxLoggedOrphanIds))}) — not treated as orphans, retried on the next boot");

            // A reference that resolves to NO row anywhere is a true orphan —
            // the load skips it as before, but no longer invisibly: this Warn
            // is the difference between "alert vanished without a trace" and
            // a diagnosable line in the boot log. The list is capped because
            // the first boot after this change plausibly sees many stale
            // references at once.
            if (unresolved.Count > 0)
                _logger.Warn($"Sensor entities reference {unresolved.Count} policy id(s) with no stored row (first {Math.Min(unresolved.Count, MaxLoggedOrphanIds)}: {string.Join(", ", unresolved.Take(MaxLoggedOrphanIds))})");
        }

        // The healer buckets a throwing fetch as Unread (not an orphan
        // verdict); this wrapper keeps the underlying IO cause — which the
        // pure healer does not log — in the boot log next to the id.
        private PolicyEntity FetchPolicyRowOrThrow(Guid id)
        {
            try
            {
                return _database.TryGetPolicy(id, out var row)
                    ? row
                    : null;
            }
            catch (Exception e)
            {
                _logger.Error(e, $"Failed to read policy row {id}");
                throw;
            }
        }

        private void ApplyProducts(List<ProductEntity> productEntities)
        {
            _logger.Info($"{nameof(productEntities)} are applying");

            foreach (var productEntity in productEntities)
            {
                var product = new ProductModel(productEntity);

                AddBaseNodeSubscription(product);
                _tree.TryAdd(product.Id, product);
            }

            _logger.Info($"{nameof(productEntities)} applied [{_tree.Count}]");

            _logger.Info("Links between products are building");

            foreach (var productEntity in productEntities)
            {
                if (!string.IsNullOrEmpty(productEntity.ParentProductId))
                {
                    var parentId = Guid.Parse(productEntity.ParentProductId);
                    var productId = Guid.Parse(productEntity.Id);

                    if (TryGetProduct(parentId, out var parent) && TryGetProduct(productId, out var product))
                    {
                        parent.AddSubProduct(product);
                    }
                    else
                    {
                        _logger.Info($"Removing node id={productId}, parentId={parentId}," +
                                     $" parentExists={_tree.ContainsKey(productId)}," +
                                     $" REMOVE WILL BE APPLIED");

                        _database.RemoveProduct(productId.ToString());
                        _tree.Remove(productId, out var deletedProduct);

                        ChangeProductEvent?.Invoke(deletedProduct, ActionType.Delete);
                    }
                }
            }

            _logger.Info("Links between products are built");

            var rootProducts = _tree.Values.Where(x => x.IsRoot).ToList();
            lock (_productsByNameLock)
            {
                foreach (var product in rootProducts)
                    _productsByName.TryAdd(product.DisplayName, product);
            }

            _logger.Info($"Produts cache by name initialized [{_productsByName.Count}]");
        }

        private void CleanupProductOwnedPolicies(List<ProductEntity> productEntities)
        {
            _logger.Info("Product-owned policy cleanup is running (node-level alert removal)");

            // Tolerate duplicate policy ids (same as RequestPolicies) — ToDictionary would
            // throw and abort startup on a database that previously started fine.
            var policiesById = new Dictionary<Guid, PolicyEntity>();
            foreach (var policy in _database.GetAllPolicies())
            {
                if (policy.Id is null)
                    continue;

                var key = new Guid(policy.Id);
                if (!policiesById.TryAdd(key, policy))
                    _logger.Error($"Duplicate policy id found {key}");
            }

            var removedPolicies = 0;
            var updatedProducts = 0;

            foreach (var entity in productEntities)
            {
                // ApplyProducts (run just before this) removes orphans whose parent is
                // missing. Skip them: UpdateProduct below would re-write the blob and
                // resurrect a dangling entry that is no longer in the product list.
                if (!Guid.TryParse(entity.Id, out var entityId) || !_tree.ContainsKey(entityId))
                    continue;

                if (entity.Policies is null or { Count: 0 })
                    continue;

                var survivingIds = new List<string>();
                var changed = false;

                foreach (var policyIdStr in entity.Policies)
                {
                    if (!Guid.TryParse(policyIdStr, out var policyGuid))
                    {
                        survivingIds.Add(policyIdStr);
                        continue;
                    }

                    if (!policiesById.TryGetValue(policyGuid, out var policy))
                    {
                        changed = true;
                        continue;
                    }

                    if (policy.TemplateId is null)
                    {
                        _database.RemovePolicy(policyGuid);
                        removedPolicies++;
                        changed = true;
                    }
                    else
                    {
                        survivingIds.Add(policyIdStr);
                    }
                }

                if (changed)
                {
                    _database.UpdateProduct(entity with { Policies = survivingIds });
                    updatedProducts++;
                }
            }

            _logger.Info($"Product-owned policy cleanup complete: removed {removedPolicies} user-added policies across {updatedProducts} products");
        }

        private void ApplySensors(List<SensorEntity> sensorEntities, Dictionary<string, PolicyEntity> policies)
        {
            _logger.Info("Sensors are applying");
            foreach (var entity in sensorEntities)
            {
                try
                {
                    var sensor = SensorModelFactory.Build(entity, _database, _alertScheduleProvider);
                    sensor.Policies.ApplyPolicies(entity.Policies, policies);

                    var productId = Guid.Parse(entity.ProductId);
                    if (TryGetProduct(productId, out var parent))
                    {
                        parent.AddSensor(sensor);

                        var product = parent.Root;

                        AddSensorToCache(product, sensor);

                        SubscribeSensorToPolicyUpdate(sensor);
                        SensorUpdateView(sensor);
                    }
                    else
                    {
                        _logger.Info($"Removing sensor id={sensor.Id}, parentId={productId}," +
                                     $" Name = {sensor.DisplayName}," +
                                     $" parentExists={_tree.ContainsKey(productId)}," +
                                     $" REMOVE WILL BE APPLIED");

                        // Its stored table rows (#1850 part 4d): its root product is not known, the merge job finds the
                        // product that holds a placement of it.
                        if (sensor is TableSensorModel)
                            MarkTableRemoval([(Guid.Empty, sensor.Id)], []);

                        _database.RemoveSensorWithMetadata(Guid.Parse(entity.Id));

                        if (sensor is TableSensorModel)
                            ConfirmTableRemoval([sensor.Id], []);

                        ChangeSensorEvent?.Invoke(sensor, ActionType.Delete);
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error($"Applying sensor {entity.Id} error: {ex.Message}");
                }
            }

            _logger.Info("Sensors are applied");

            IndexAliasesOnStartup();

            MigrateDatabseV2();

            _fillSensorsDataTask = Task.Run(() => FillSensorsData(_cts.Token));
            _fillSensorsDataTask.Forget(_logger);

            //_logger.Info($"{nameof(FillSensorsData)} is started");
            //FillSensorsData();
            //_logger.Info($"{nameof(FillSensorsData)} is finished");

            //_logger.Info($"Set initial sensor state is started");
            //foreach (var sensor in _sensorsById.Values)
            //    sensor.Policies.TimeToLive.InitLastTtlTime(sensor.CheckTimeout());
            //_logger.Info($"Set initial sensor state is finished");
        }


        public IEnumerable<(byte[], byte[])> GetAll()
        {
            return _database.GetAll();
        }

        private void MigrateDatabseV2()
        {
            var success = 0;
            var failed = 0;

            foreach ((byte[] key, byte[] value) in _database.MigrateDatabaseV2())
            {
                var keyArr = Encoding.UTF8.GetString(key).Split("_");
                var sensorId = Guid.Parse(keyArr[0]);

                BaseValue val;
                var sensor = GetSensor(sensorId);
                if (sensor != null)
                {
                    var policy = sensor.Settings.KeepHistory.Value;

                    try
                    {
                        val = sensor.ConvertFromJson(Encoding.UTF8.GetString(value));
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, $"Failed to deserialize sensor value during V2 migration. SensorId = {sensorId}");
                        failed++;
                        continue;
                    }

                    if (!policy.TimeIsUp(val.Time))
                    {
                        _database.AddSensorValue(sensorId, val);
                    }

                    success++;
                }
            }

            if (failed > 0)
                _logger.Warn($"V2 migration completed with errors: {success} records migrated, {failed} records skipped due to deserialization errors.");
            else
                _logger.Info($"V2 migration completed successfully: {success} records migrated.");
        }

        private void ApplyAccessKeys(List<AccessKeyEntity> entities)
        {
            foreach (var keyEntity in entities)
                TryAddKeyToTree(new AccessKeyModel(keyEntity));

            foreach (var product in _tree.Values)
            {
                if (product.AccessKeys.IsEmpty)
                    AddAccessKey(AccessKeyModel.BuildDefault(product));
            }
        }

        // A new node takes the author of the parent's first key; a parent without any key (all removed) gives no author
        // (#1847) instead of failing the creation. Every new node gets the default key, as every node does at a start
        // (ApplyAccessKeys).
        private ProductModel AddNonExistingProductsAndGetParentProduct(ProductModel parentProduct, BaseUpdateRequest request)
        {
            var pathParts = request.PathParts;
            var authorId = parentProduct.AccessKeys.Values.FirstOrDefault()?.AuthorId;

            for (int i = 0; i < pathParts.Length - 1; ++i)
            {
                var subProductName = pathParts[i];
                var subProduct = parentProduct.SubProducts
                    .FirstOrDefault(p => p.Value.DisplayName == subProductName).Value;
                if (subProduct == null)
                {
                    subProduct = new ProductModel(subProductName, authorId);

                    parentProduct.AddSubProduct(subProduct);
                    if (!subProduct.Settings.TTL.IsSet)
                        foreach (var parentTtl in parentProduct.Policies.TTLPolicies)
                        {
                            var childTtl = new TTLPolicy();
                            childTtl.ApplyParent(parentTtl);
                            subProduct.Policies.AddTTLPolicy(childTtl);
                        }

                    AddProduct(subProduct);
                    UpdateProduct(parentProduct);
                }

                parentProduct = subProduct;
            }

            return parentProduct;
        }

        private ProductModel AddProduct(ProductModel product)
        {
            if (_tree.TryAdd(product.Id, product))
            {
                if (product.IsRoot)
                {
                    // The periods of a new root product. Stored with it, so a
                    // later change of these defaults never touches an existing
                    // product.
                    var update = new ProductUpdate
                    {
                        Id = product.Id,
                        TTL = new TimeIntervalModel(TimeInterval.None),
                        KeepHistory = new TimeIntervalModel(DefaultRetention),
                        SelfDestroy = new TimeIntervalModel(DefaultRetention),

                        DefaultChats = new PolicyDestinationSettings(DefaultChatsMode.FromParent),
                    };

                    product.Update(update);

                    lock (_productsByNameLock)
                        _productsByName.TryAdd(product.DisplayName, product);
                }

                AddBaseNodeSubscription(product);
                _database.AddProduct(product.ToEntity());

                ChangeProductEvent?.Invoke(product, ActionType.Add);

                foreach (var (_, key) in product.AccessKeys)
                    AddAccessKey(key);

                if (product.AccessKeys.IsEmpty)
                    AddAccessKey(AccessKeyModel.BuildDefault(product));
            }

            return product;
        }

        // Sensor creation, sensor move and node/product removal are the
        // writers of the tree's structure across product queues: all take
        // _treeStructureLock (removal nests _productsByNameLock and the journal
        // purge inside it — never take the tree lock under those). Creation
        // re-checks the index under it so a cross-product move that just
        // published a sensor at this path is reused, not duplicated (ADR-0018).
        private bool TryAddSensor(BaseUpdateRequest request, SensorType type, Guid productId, DefaultAlertsOptions options, out BaseSensorModel sensor, out string error) =>
            TryAddSensor(request, type, productId, options, checkStore: false, out sensor, out error, out _);

        // storeFailed (#1756): true when the sensor was not created because the write of
        // its row to the store failed. Only the registration path asks.
        //
        // checkStore: true on the registration path only, see TryUpdateSensor. False for
        // the sensor a first value creates: its row is written with the void method, so a
        // write the storage engine fails on without throwing leaves the sensor in memory,
        // as it always did.
        private bool TryAddSensor(BaseUpdateRequest request, SensorType type, Guid productId, DefaultAlertsOptions options, bool checkStore, out BaseSensorModel sensor, out string error, out bool storeFailed)
        {
            storeFailed = false;

            // A table sensor reads the block store's next sequence under the lock below; the store is opened here, before
            // it. A store that cannot open is a fault of the store, which a repeat can cure.
            if (type is SensorType.Table)
            {
                try
                {
                    OpenTableBlockStore?.Invoke();
                }
                catch (HSMDatabase.AccessManager.TableBlocks.TableBlockStoreException ex)
                {
                    sensor = null;
                    error = $"Table sensor '{request.Path}' was not created: {ex.Message}";
                    storeFailed = true;
                    return false;
                }
            }

            lock (_treeStructureLock)
            {
                if (TryGetSensorFromCache(productId, request.Path, out sensor))
                {
                    error = string.Empty;
                    return true;
                }

                _logger.Info($"Creating new sensor: ProductId = {productId}, Name = {request.SensorName}, Path = {request.Path}, CurrentNumber of sensors in cache = {_sensorsById.Count}");

                return TryAddSensorUnderLock(request, type, productId, options, checkStore, out sensor, out error, out storeFailed);
            }
        }

        // server (#1847): a sensor the server creates for itself in a user's product (a feed sensor), with its description
        // and unit; null for every other creation.
        private bool TryAddSensorUnderLock(BaseUpdateRequest request, SensorType type, Guid productId, DefaultAlertsOptions options, bool checkStore, out BaseSensorModel sensor, out string error, out bool storeFailed,
            ServerSensorValue server = null)
        {
            sensor = null;
            error = string.Empty;
            storeFailed = false;
            var persisted = false;
            var storing = false;
            try
            {

                if (!TryGetProduct(productId, out var product))
                {
                    error = $"Can't find product {productId}.";
                    return false;
                }

                // A table sensor (#1844) is created with its schema and the first block
                // sequence its rows may come from: the sequence the next reserved block will
                // get, read before the sensor can be seen (see TableBlockService, "a sensor
                // created during a put"). Reading it opens the block store; a store that
                // cannot open is a fault of the store, which a repeat can cure.
                TableSensorEntity table = null;
                if (type is SensorType.Table)
                {
                    if (request is not SensorAddOrUpdateRequest { Schema: { } schema })
                    {
                        error = $"Table sensor '{request.Path}': a table sensor needs a schema.";
                        return false;
                    }

                    storing = true;
                    table = TableSensorModel.ToEntity(schema, TableBlockSequence());
                    storing = false;
                }

                var parentProduct = AddNonExistingProductsAndGetParentProduct(product, request);

                var sensorName = request.SensorName;

                SensorEntity entity = new()
                {
                    Id = Guid.NewGuid().ToString(),
                    DisplayName = request.SensorName,
                    Type = (byte) type,
                    DisplayUnit = 0,
                    CreationDate = DateTime.UtcNow.Ticks,
                    Table = table,
                    Description = server?.Description,
                    OriginalUnit = (int?)server?.Unit,
                };

                sensor = SensorModelFactory.Build(entity, _database, _alertScheduleProvider);
                parentProduct.AddSensor(sensor);

                // A table sensor has no alerts: it does not inherit the parent's TTL policies.
                if (!sensor.Settings.TTL.IsSet && type is not SensorType.Table)
                    foreach (var parentTtl in parentProduct.Policies.TTLPolicies)
                    {
                        var childTtl = new TTLPolicy();
                        childTtl.ApplyParent(parentTtl, options.HasFlag(DefaultAlertsOptions.DisableTtl));
                        sensor.Policies.AddTTLPolicy(childTtl);
                    }

                SubscribeSensorToPolicyUpdate(sensor);

                //sensor.Policies.AddDefault(options);

                // A File sensor created by a registration for large files (#1886) gets "new data has been received". Only
                // at creation: a sensor that exists already gets nothing from a later registration with the flag.
                // Journaled below, once the sensor is stored: a creation that fails leaves no record of its alert.
                var largeFileAlert = type is SensorType.File && options.HasFlag(DefaultAlertsOptions.LargeFiles)
                    ? sensor.Policies.AddLargeFileAlert()
                    : null;

                // A sensor the server posts itself (#2041) gets its default alert the same way: at creation only, journaled
                // below once the sensor is stored.
                var serverAlert = server?.Defaults?.AlertTemplate is { Length: > 0 } serverTemplate
                    ? sensor.Policies.AddServerDefaultAlert(serverTemplate)
                    : null;

                // Persist first so a DB failure can't leave an orphan in the in-memory
                // caches. Any later failure (ChangeSensorEvent, ApplyTemplateToSensor,
                // UpdateProduct, journal) must roll the row back too — tracked by
                // `persisted` in the catch below.
                var row = sensor.ToEntity();

                storing = true;

                // A reported failure is thrown here, so that the sensor is rolled back
                // below exactly as when the store itself throws.
                if (checkStore)
                    ThrowIfNotWritten(_database.AddSensorChecked(row));
                else
                    _database.AddSensor(row);

                storing = false;
                persisted = true;

                AddSensor(sensor, product);
                UpdateProduct(parentProduct);

                _journalService.AddRecord(new JournalRecordModel(sensor.Id, server is null ? InitiatorInfo.System : InitiatorInfo.AsSystemInfo(server.Initiator))
                {
                    PropertyName = "sensor",
                    NewValue = sensor.FullPath,
                    Kind = JournalKinds.TreeCrud,
                    ProductId = sensor.Root?.Id.ToString(),
                });

                if (largeFileAlert is not null)
                    sensor.Policies.JournalAddedPolicy(largeFileAlert, server is null ? InitiatorInfo.System : InitiatorInfo.AsSystemInfo(server.Initiator));

                if (serverAlert is not null)
                    sensor.Policies.JournalAddedPolicy(serverAlert, InitiatorInfo.AsSystemInfo(server.Initiator));

                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("An error was occurred by creating sensor", ex);

                // The one failure of a creation that is known to be able to pass on a
                // repeat (#1756): the sensor is rolled back below either way.
                storeFailed = storing;

                if (sensor is not null)
                {
                    // If the failure happened after _database.AddSensor returned, the row
                    // is already in the DB. Remove it so the cache and DB stay consistent —
                    // otherwise the orphan row would be reloaded on the next restart while
                    // the in-memory cache says the sensor doesn't exist. Wrap the rollback
                    // delete so a failure here doesn't mask the original exception.
                    if (persisted)
                    {
                        try
                        {
                            _database.RemoveSensorWithMetadata(sensor.Id);
                        }
                        catch (Exception rollbackEx)
                        {
                            _logger.Error($"Failed to remove persisted sensor row {sensor.Id} during rollback", rollbackEx);
                        }
                    }

                    RemoveSensorFromCache(sensor);
                    RemoveSensorPolicies(sensor);
                    sensor.Parent?.RemoveSensor(sensor.Id);

                    // ChangeSensorEvent(Add) may have fired inside AddSensor before the
                    // failure. Mirror RemoveSensor and fire the matching Delete so any
                    // subscriber that retained a reference can clean it up rather than
                    // holding a dangling pointer to a sensor that no longer exists.
                    // Wrapped because event handlers can throw and we don't want that to
                    // mask the original exception.
                    try
                    {
                        ChangeSensorEvent?.Invoke(sensor, ActionType.Delete);
                    }
                    catch (Exception rollbackEx)
                    {
                        _logger.Error($"Failed to invoke ChangeSensorEvent.Delete for sensor {sensor.Id} during rollback", rollbackEx);
                    }

                    sensor = null;
                }

                error = "Can't create sensor";
                return false;
            }
        }

        private void AddSensor(BaseSensorModel sensor, ProductModel productModel)
        {
            // Pre-condition: the sensor row is already persisted by the caller.
            // Updates the in-memory caches and fires notifications/template application;
            // any exception propagates back so the caller can roll the row back.
            AddSensorToCache(productModel, sensor);

            ChangeSensorEvent?.Invoke(sensor, ActionType.Add);

            // OrderBy on the dispatch loop: _alertTemplates is a ConcurrentDictionary, whose
            // .Values enumeration order is not insertion-stable, and ApplyTemplateToSensor
            // dispatches per-template onto the per-sensor queue. Without ordering, two
            // templates matching the same sensor could land in arbitrary order in
            // sensor.Policies.TTLPolicies, which surfaces as non-deterministic list state for
            // callers that read the policies list by index.
            foreach (var template in _alertTemplates.Values.OrderBy(t => t.Id))
            {
                if (template.IsMatch(sensor))
                    ApplyTemplateToSensor(new ApplyTemplateRequest(sensor.Id, template));
            }
        }

        private bool TryAddKeyToTree(AccessKeyModel key)
        {
            bool isSuccess = _keys.TryAdd(key.Id, key);

            if (isSuccess && TryGetProduct(key.ProductId, out var product))
            {
                if (_snapshot.Keys.TryGetValue(key.Id, out var snapKey))
                    key.UpdateUsageInfo(snapKey.IP, snapKey.LastUseTime);

                isSuccess &= product.AccessKeys.TryAdd(key.Id, key);
                ChangeProductEvent?.Invoke(product, ActionType.Update);
            }

            return isSuccess;
        }

        private bool TryGetProductByKeyInternal(Guid accessKey, out ProductModel product, out string message)
        {
            product = null;

            if (!_keys.TryGetValue(accessKey, out var keyModel))
            {
                message = $"Access key {accessKey} not found";
                return false;
            }

            if (keyModel.IsMaster)
            {
                message = ErrorMasterKey;
                return false;
            }

            var hasProduct = _tree.TryGetValue(keyModel.ProductId, out product);
            message = hasProduct ? string.Empty : ErrorKeyNotFound;

            return hasProduct;
        }

        private static bool TryGetSensor(string[] parts, ProductModel product,
            AccessKeyModel accessKey, out BaseSensorModel sensor, out string message)
        {
            message = string.Empty;
            sensor = null;

            for (int i = 0; i < parts.Length; i++)
            {
                var expectedName = parts[i];

                if (i != parts.Length - 1)
                {
                    product = product?.SubProducts.FirstOrDefault(sp => sp.Value.DisplayName == expectedName).Value;

                    if (product == null &&
                        !TryCheckAccessKeyPermissions(accessKey,
                            KeyPermissions.CanAddNodes | KeyPermissions.CanAddSensors, out message))
                        return false;
                }
                else
                {
                    sensor = product?.Sensors.FirstOrDefault(s => s.Value.DisplayName == expectedName).Value;

                    if (sensor == null &&
                        !TryCheckAccessKeyPermissions(accessKey, KeyPermissions.CanAddSensors, out message))
                        return false;
                }
            }

            return true;
        }

        private static bool TryCheckAccessKeyPermissions(AccessKeyModel accessKey, KeyPermissions permissions,
            out string message)
        {
            if (accessKey == null)
            {
                message = NotExistingSensor;
                return false;
            }

            return accessKey.IsHasPermissions(permissions, out message);
        }

        private AccessKeyModel GetAccessKeyModel(Guid key)
        {
            return _keys.TryGetValue(key, out var keyModel) ? keyModel : AccessKeyModel.InvalidKey;
        }

        private void FillSensorsData(CancellationToken token)
        {
            foreach (var sensor in GetSensors())
            {
                if (token.IsCancellationRequested)
                    return;

                sensor.Initialize();
            }
        }

        //private void FillSensorsData()
        //{
        //    var results = _database.GetLastAndFirstValues(_sensorsById.Keys);

        //    foreach (var (sensorId, (firstValueBytes, lastValueBytes)) in results)
        //    {
        //        if (TryGetSensorById(sensorId, out var sensor))
        //        {
        //            if (lastValueBytes is not null)
        //            {
        //                var lastValue = sensor.AddDbValue(lastValueBytes);

        //                sensor.HistoryPeriod.Update(lastValue.Time);
        //            }

        //            if (firstValueBytes is not null)
        //            {
        //                var firstValue = sensor.Convert(firstValueBytes);
        //                sensor.HistoryPeriod.Update(firstValue.Time);
        //            }

        //            _logger.Info($"{sensor.Id} {sensor.FullPath} initialized history from {sensor.HistoryPeriod.From} to {sensor.HistoryPeriod.To}, timeout = {sensor.IsExpired}");

        //            //SendNotification(sensor.Id, sensor.Notifications.LeftOnlyScheduled());

        //            //if (!_snapshot.IsFinal && sensor.LastValue is not null)
        //            //    _snapshot.Sensors[sensorId].SetLastUpdate(sensor.LastValue.ReceivingTime, sensor.CheckTimeout());
        //        }
        //    }
        //}

        private async Task UpdateCacheState()
        {
            _logger.Info("Update cache state");

            _confirmationManager.FlushMessages();

            _scheduleManager.FlushMessages();

            await Parallel.ForEachAsync(GetProducts(), new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
            }, async (product, ct) =>
            {
                var request = new ExpireSensorsRequest(product.Id);

                await ProcessRequestAsync(product.Id, request, ct);
            });


            foreach (var sensor in _sensorsById.Values)
            {
                if (sensor.EndOfMuting <= DateTime.UtcNow)
                    await UpdateMutedSensorStateAsync(sensor.Id, InitiatorInfo.System);
            }

            foreach (var key in _keys.Values)
                if (key.IsExpired && key.State < KeyState.Expired)
                    UpdateAccessKeyState(key.Id, KeyState.Expired);
        }

        public async Task ClearEmptyNodesAsync(ProductModel product, CancellationToken token = default)
        {
            foreach (var (_, node) in product.SubProducts)
                await ClearEmptyNodesAsync(node, token);

            if (!product.IsRoot && product.IsEmpty && product.Settings.SelfDestroy.Value.GetShiftedTime(product.CreationDate) < DateTime.UtcNow)
            {
                await RemoveProductAsync(product.Id, InitiatorInfo.AsSystemForce("Old empty node"), token);
            }
        }


        private void CheckSensorsTimeout(ExpireSensorsRequest request)
        {
            var product = GetProduct(request.ProductId);

            if (product == null)
                return;

            foreach (var sensor in product.GetAllSensors())
                RunSensorTimeoutStep(sensor);
        }

        // The maintenance sweep's per-sensor step: the transition half
        // (CheckTimeout -> SensorExpired -> SetExpiredSnapshot, which sends on
        // the transition) plus the resend half for values still timed out
        // while the sensor is already expired. Internal, not private, so the
        // tests exercise the shipped step instead of a hand-copy of it.
        internal void RunSensorTimeoutStep(BaseSensorModel sensor)
        {
            _ = sensor.CheckTimeout();

            // One read of Storage for the whole pass: HasData and LastValue are
            // independent reads, and a retention purge between them would NRE
            // the sweep.
            var last = sensor.LastValue;
            if (last is null)
                return;

            // The sweep's single instant for the resend half too (#1404): the
            // window predicate and the repeat-interval comparison inside the
            // resend decision read the SAME timestamp instead of two fresh
            // UtcNows.
            var evaluationTime = DateTime.UtcNow;

            // The resend state machine, explicit per policy (#1405): healthy ->
            // nothing; timed out and OUT-OF-WINDOW -> CANCELLED here — the write
            // the old Try*-predicate hid, now at the call site where a second
            // caller would see it; timed out and in-window -> the PURE ShouldResend
            // decision (never-sent bypass, then the repeat cadence). Each
            // predicate is evaluated exactly once per policy per tick.
            foreach (var ttl in sensor.Policies.TTLPolicies)
            {
                if (!ttl.HasTimeout(last.LastUpdateTime))
                    continue;

                if (ttl.IsOutsideSchedule(_alertScheduleProvider, evaluationTime))
                {
                    // Outside the window the repeat is CANCELLED, not paused
                    // (#1405): the state reset makes the next in-window
                    // evaluation deliver at once (fresh), instead of resuming
                    // yesterday's cadence.
                    ttl.CancelNotification();
                    continue;
                }

                if (ttl.ShouldResend(evaluationTime))
                    SendNotification(sensor.Id, ttl.GetNotification(true));
            }
        }

        // May run while the sensor holds its initialization lock (#1296), so nothing below — the
        // notification path included — may block. The schedule gate below takes the AlertSchedule-
        // Provider's process-wide lock ONCE per TTL policy per transition (the per-policy window
        // and staleness decisions are materialized in one pass before both consumers, so the
        // sensor-global cause and the per-policy gate cannot observe different schedule
        // definitions for the same instant): contention only, not a new blocking class —
        // SensorTimeout already takes the same lock earlier on this stack (but SaveSchedule/
        // DeleteSchedule hold it across a LevelDB write, so the window is not nominal).
        // Reasoning: aicontext/features/server/overview.md.
        private void SetExpiredSnapshot(BaseSensorModel sensor, ExpiryEvaluation evaluation)
        {
            var (timeout, evaluationTime, evaluatedValue) = evaluation;

            if (sensor.IsExpired != timeout)
            {
                sensor.IsExpired = timeout;

                if (timeout && sensor.HasData)
                {
                    // The expiry instant, recorded on the transition ITSELF —
                    // the witness the resolution discriminator below compares
                    // against. It must be recorded even when the marker write
                    // underneath is suppressed: the marker guard compares a
                    // server stamp (LastTimeout.ReceivingTime) against the
                    // CLIENT-stamped sensor.LastUpdate, so a lagging clock
                    // (batched/bar sends, Time minutes behind ReceivingTime)
                    // suppresses the rewrite and leaves the marker naming an
                    // EARLIER expiry — a discriminator keyed on the marker
                    // would then read a post-marker value as "new data" and
                    // re-open the false "recovered" Ok that #1404 closed.
                    // evaluationTime, not GetTimeoutValue's own UtcNow: one
                    // instant shared with the window decisions below.
                    sensor.LastExpiryAt = evaluationTime;
                    // The ORDER witness, stamped at the same transition (#1452):
                    // a fresh dispatch sequence taken by Interlocked.Increment —
                    // the same monotone scale the delivery gate
                    // (TryAddValueWithDeliveryStamp) stamps each value on — so
                    // both stamps are strictly ordered in PROGRAM ORDER: a
                    // value added before this expiry (the triggering stale one
                    // included) stamps lower, a value added after it — the
                    // resolving value, even in the SAME batched item — stamps
                    // higher.
                    sensor.LastExpirySequence = Interlocked.Increment(ref _dispatchSequence);

                    var value = sensor.GetTimeoutValue();

                    if ((sensor.LastTimeout is null || sensor.LastTimeout.ReceivingTime < sensor.LastUpdate) &&
                        sensor.TryAddValue(value))
                    {
                        SaveSensorValueToDb(value, sensor.Id);

                        // The marker is a row the cache never holds, so the empty-cache rule of ValuesStorage.AddValueBase
                        // does not reach it: it may be the first row after a clear left From above it (#2151).
                        sensor.WidenFrom(value.Time);
                    }
                }

                var ttlSnapshot = sensor.Policies.TTLPolicies;

                // WHY the sensor resolved, decided ONCE before the loop: the
                // cause is sensor-global. The discriminator is whether NEW
                // DATA ARRIVED SINCE THE SENSOR EXPIRED, witnessed
                // server-side on QUEUE ORDER (#1452): the expiry stamps
                // LastExpirySequence above with a fresh dispatch sequence,
                // every queue-delivered value is stamped with its own by the
                // one stamping gate (TryAddValueWithDeliveryStamp; the sweep
                // and the value travel the SAME single-reader product
                // queue), and both stamps are monotone increments of one
                // counter taken in PROGRAM ORDER, so "this value was
                // delivered after the expiry decision" is exact: a stale
                // value whose add performs the expiry stamps BEFORE the
                // expiry, and a fresh value resolving the sensor — in a
                // later item or in the SAME batched AddSensorValuesRequest
                // item — stamps AFTER it and reads GENUINE, deterministically
                // (v2 really is fresher, and the pre-#1452 wall-clock form
                // read the same-batch case genuine too:
                // AddNewSensorValues converts values INSIDE the item, so
                // v2's ReceivingTime postdated the expiry). The pre-#1452
                // form compared wall-clock
                // instants — value.ReceivingTime > LastExpiryAt — which set
                // two stamps of DIFFERENT pipeline stages against each
                // other: ReceivingTime is taken when the API thread converts
                // the value (before enqueue), LastExpiryAt when the sweep
                // item RUNS (at dequeue), so a value enqueued BEHIND the
                // sweep still carried an earlier ReceivingTime and its
                // genuine recovery Ok was cancelled — a window of one sweep
                // iteration plus queue backlog, centred exactly on the TTL
                // boundary. Queue order still witnesses nothing about the
                // CLIENT clock, so the skew immunity of the original
                // rationale stands (batched/bar sends minutes "behind" the
                // wall clock cannot flip the comparison either way), and
                // values that never rode a queue (deserialized history
                // rows, DeliverySequence 0) never read as newer — the
                // cold-load seed of LastExpiryAt expressed that suppression
                // in wall-clock terms. LastExpiryAt itself stays as the
                // "did an expiry with a judgeable value ever happen"
                // witness (the null gate below) and keeps the marker-row
                // seeding honest.
                //
                // With NO new data a resolution can only be window-caused
                // (a scheduled policy dropping out of its window is what
                // flipped anyTimeout) — the sensor did NOT recover, so NO
                // policy may claim recovery for it: a schedule-less sibling
                // is never out-of-window and would otherwise send a false
                // "recovered" Ok at every session close. The silent arm is
                // further scoped to sensors that own at least one SCHEDULED
                // TTL policy: a sensor with no schedule at all cannot have
                // been resolved by a window, so its non-data resolutions
                // (TTL edited longer, alert disabled) keep their resolution
                // Ok. With new data it is a GENUINE recovery — every policy
                // is then gated only by its own arm below, and the Ok flows
                // out-of-window included. No recorded expiry instant
                // (expired with an empty cache) reads as genuine: the value
                // in force at expiry is not observable then, and a false
                // recovery Ok beats a lost one.
                var newDataArrived = evaluatedValue is not null &&
                                     (sensor.LastExpiryAt is null ||
                                      evaluatedValue.DeliverySequence > sensor.LastExpirySequence);
                var windowCaused = !timeout && !newDataArrived &&
                                   ttlSnapshot.Any(t => t.ScheduleId.HasValue);

                // The per-policy window/staleness decisions, materialized
                // ONCE before both consumers — the sensor-global cause above
                // and the per-policy gate below — so a SaveSchedule landing
                // between two evaluations cannot make them read different
                // schedule definitions for the same instant, and the
                // provider's process-wide lock is taken once per policy per
                // transition.
                var outside = new bool[ttlSnapshot.Count];
                var stale = new bool[ttlSnapshot.Count];

                for (var i = 0; i < ttlSnapshot.Count; i++)
                {
                    outside[i] = ttlSnapshot[i].IsOutsideSchedule(_alertScheduleProvider, evaluationTime);
                    stale[i] = ttlSnapshot[i].IsStale(evaluatedValue?.LastUpdateTime);
                }

                for (var i = 0; i < ttlSnapshot.Count; i++)
                {
                    // The transition's schedule gate, evaluated at the SAME
                    // instant as the expiry decision that raised it (#1404).
                    // Out-of-window on the fire arm, or still stale on the
                    // policy's OWN terms on the recovery arm -> CANCEL
                    // silently and fire FRESH at the next window open; a
                    // GENUINE recovery (new data, this policy's TTL no
                    // longer up) still sends the Ok out-of-window. Rules and
                    // edge cases: aicontext/features/server/alerts/feature.md.
                    if (windowCaused || (outside[i] && (timeout || stale[i])))
                    {
                        ttlSnapshot[i].CancelNotification();
                        continue;
                    }

                    SendNotification(sensor.Id, ttlSnapshot[i].GetNotification(timeout));
                }
            }

            SensorUpdateView(sensor);
        }



        private async Task<TaskResult> ProcessRequestAsync(Guid productId, IUpdateRequest request, CancellationToken token = default)
        {
            try
            {
                var value = _cache.GetOrAdd(productId, () =>
                            {
                                var product = GetProduct(productId);
                                return new CachedValue(product, this);
                            });

                return await value.Queue.ProcessRequestAsync(request, token);
            }
            catch (Exception ex)
            {
                var msg = $"An error was occurred while processing request: {request}";
                // Exception-first overload: NLog binds Error(string, Exception)
                // to the structured-template method and silently drops the
                // exception — the stack trace behind a failed detach (and
                // every other queue failure routed here) must survive.
                _logger.Error(ex, msg);
                return TaskResult.FromError(msg);
            }
        }


        private void AddSensorToCache(ProductModel product, BaseSensorModel sensor)
        {
            _cache.AddOrUpdate(product.Id,
                    key => 
                    { 
                        var value = new CachedValue(product, this);
                        value.Sensors.TryAdd(sensor.Path, sensor);
                        return value;
                    },
                    (key, existingValue) => 
                    {
                        existingValue.Sensors.TryAdd(sensor.Path, sensor);
                        return existingValue;
                    }
                    );

            _sensorsById.TryAdd(sensor.Id, sensor);
        }

        public bool TryGetSensorFromCache(Guid productId, string path, out BaseSensorModel model)
        {
            model = null;

            if (!_cache.TryGetValue(productId, out CachedValue cachedValue))
                return false;

            return cachedValue.Sensors.TryGetValue(path, out model);
        }

        private void RemoveSensorFromCache(BaseSensorModel sensor)
        {
            // Remove only THIS sensor's entry: during a merge (#1720) the path
            // already belongs to the moved sensor that absorbs this one.
            if (_cache.TryGetValue(sensor.Root.Id, out var value))
            {
                value.Sensors.TryRemove(new KeyValuePair<string, BaseSensorModel>(sensor.Path, sensor));
            }

            _sensorsById.TryRemove(sensor.Id, out _);
        }

        private void RemoveProductFromCache(ProductModel product)
        {
            _cache.TryRemove(product.Id, out var value);
        }

        public List<BaseSensorModel> GetSensorsByAlertSchedule(Guid id)
        {
            var result = new List<BaseSensorModel>();

            foreach (var sensor in _sensorsById.Values)
            {
                if (sensor.Policies.TTLPolicies.Any(t => t.ScheduleId == id))
                {
                    result.Add(sensor);
                    continue;
                }

                if (sensor.Policies.Any(policy => policy.ScheduleId == id))
                    result.Add(sensor);
            }

            return result;
        }

        public Dictionary<Guid, List<BaseSensorModel>> GetSensorsByAlertSchedules(IReadOnlyCollection<Guid> ids)
        {
            var result = new Dictionary<Guid, List<BaseSensorModel>>(ids.Count);

            foreach (var id in ids)
                result[id] = [];

            if (result.Count == 0)
                return result;

            // One pass over the sensor table for the whole id set: the singular form
            // scans every sensor per call, so a page of schedules would pay a full
            // scan per item. A sensor referencing the same schedule from both a TTL
            // and a regular policy is added once (the set deduplicates), matching the
            // singular form's add-and-continue.
            var matched = new HashSet<Guid>();

            foreach (var sensor in _sensorsById.Values)
            {
                matched.Clear();

                foreach (var ttl in sensor.Policies.TTLPolicies)
                {
                    if (ttl.ScheduleId is { } ttlId && result.ContainsKey(ttlId))
                        matched.Add(ttlId);
                }

                foreach (var policy in sensor.Policies)
                {
                    if (policy.ScheduleId is { } policyId && result.ContainsKey(policyId))
                        matched.Add(policyId);
                }

                foreach (var id in matched)
                    result[id].Add(sensor);
            }

            return result;
        }

    }
}