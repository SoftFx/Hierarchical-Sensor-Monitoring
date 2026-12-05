using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HSMCommon.Model;
using HSMCommon.TaskResult;
using HSMSensorDataObjects.HistoryRequests;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Managers;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Policies;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.StatisticInfo;
using HSMServer.Core.TableOfChanges;


namespace HSMServer.Core.Cache
{
    public enum ActionType
    {
        Add,
        Update,
        Delete,
    }


    public interface ITreeValuesCache
    {
        event Action<ProductModel, ActionType> ChangeProductEvent;
        event Action<BaseSensorModel, ActionType> ChangeSensorEvent;
        /// <summary>A sensor moved (#1718); the Guid is its old parent node id.</summary>
        event Action<BaseSensorModel, Guid> SensorMovedEvent;
        /// <summary>
        /// A root product took a new name (the full path of every sensor under it starts with
        /// it) or a new folder: what path templates match for its sensors changed. The list
        /// is the sensors of the product as the update saw them.
        /// </summary>
        event Action<ProductModel, IReadOnlyList<BaseSensorModel>> RootProductNameOrFolderChangedEvent;
        event Action<AccessKeyModel, ActionType> ChangeAccessKeyEvent;
        event Action<string, int, int> RequestProcessed;

        event Action<AlertMessage> NewAlertMessageEvent;
        event Action<FolderEventArgs> FillFolderChats;

        int SensorsCount { get; }


        List<BaseSensorModel> GetSensors();
        List<BaseSensorModel> GetSensors(string wildcard, SensorType? type, Guid? folderId);
        List<AccessKeyModel> GetAccessKeys();

        Task<ProductModel> AddProductAsync(string productName, Guid authorId, InitiatorInfo initiator = null, CancellationToken token = default);
        Task<TaskResult> UpdateProductAsync(ProductUpdate product, CancellationToken token = default);
        Task RemoveProductAsync(Guid id, InitiatorInfo initiator = null, CancellationToken token = default);
        TaskResult UpdateDisabledSensorGroups(Guid productId, IEnumerable<string> disabled);
        ProductModel GetProduct(Guid id);
        ProductModel GetProductByName(string name);
        bool TryGetProductByName(string name, out ProductModel product);

        /// <summary>
        /// The product that holds a name in the one namespace of root product names and log names (#2037), or null. A
        /// name belongs to one product: its current name, a former name, or a log name an administrator attached.
        /// </summary>
        Guid? GetNameHolder(string name);

        /// <summary>
        /// Claims a log name for a root product, atomically with the product-name index: false (and the holder) when
        /// another product holds the name. Claiming a name the product already holds succeeds.
        /// </summary>
        bool TryClaimLogName(string name, Guid productId, out Guid holder);

        /// <summary>Releases a log name the product holds; nothing happens when another product holds it.</summary>
        void ReleaseLogName(string name, Guid productId);

        IReadOnlyDictionary<string, Guid> GetLogNameClaims();
        bool TryGetProductNameById(Guid id, out string name);
        List<ProductModel> GetProducts();
        List<ProductModel> GetAllNodes();

        //bool TryCheckKeyWritePermissions(BaseUpdateRequest request, out string message);
        //bool TryCheckKeyReadPermissions(BaseUpdateRequest request, out string message);
        //bool TryCheckSensorUpdateKeyPermission(BaseUpdateRequest request, out Guid sensorId, out string message);

        AccessKeyModel AddAccessKey(AccessKeyModel key);
        AccessKeyModel RemoveAccessKey(Guid id);
        
        AccessKeyModel UpdateAccessKey(AccessKeyUpdate key);
        AccessKeyModel UpdateAccessKeyState(Guid id, KeyState state);
        AccessKeyModel GetAccessKey(Guid id);
        List<AccessKeyModel> GetMasterKeys();
        
        bool TryGetKey(Guid id, out AccessKeyModel key, out string message);
        bool TryGetRootProduct(Guid id, out ProductModel product, out string message);
        bool TryGetProduct(Guid productId, out ProductModel product);
        bool TryGetProduct(string productId, out ProductModel product);

        void SetLastKeyUsage(Guid key, string ip);


        Task<TaskResult> AddSensorValueAsync(Guid accessKey, Guid productId, SensorValueBase value, CancellationToken token = default);
        Task<Dictionary<string, string>> AddSensorValuesAsync(Guid key, Guid productId, IEnumerable<SensorValueBase> values, CancellationToken token = default);

        Task<TaskResult> AddOrUpdateSensorAsync(SensorAddOrUpdateRequest request, CancellationToken token = default);
        //Task<TaskResult> UpdateSensor(SensorUpdate updatedSensor, out string error);

        Task<TaskResult> UpdateSensorAsync(SensorUpdate updatedSensor);

        bool TryGetSensorByPath(Guid productId, string path, out BaseSensorModel sensor);
        Task<TaskResult> UpdateSensorValueAsync(UpdateSensorValueRequestModel request, CancellationToken token = default);
        Task RemoveSensorAsync(Guid sensorId, InitiatorInfo initiator = null, Guid? parentId = null, CancellationToken token = default);

        /// <summary>
        /// Move a sensor to <paramref name="destinationPath"/> (relative to the root
        /// product <paramref name="destinationProductId"/>), keeping its id, history,
        /// settings and policies; the old path becomes an alias (#1718, ADR-0018).
        /// </summary>
        Task<SensorMoveResult> MoveSensorAsync(Guid sensorId, Guid destinationProductId, string destinationPath,
            SensorMoveConflict onConflict = SensorMoveConflict.Fail, InitiatorInfo initiator = null, CancellationToken token = default);

        /// <summary>
        /// Predict a move without changing anything (#1721 dry run): outcome, the
        /// destination nodes it would create, alert templates it would detach or
        /// apply, effective settings that would change.
        /// </summary>
        SensorMovePreview PreviewMove(Guid sensorId, Guid destinationProductId, string destinationPath,
            SensorMoveConflict onConflict = SensorMoveConflict.Fail);

        /// <summary>
        /// A collector registration's previous paths (#1724): move the sensors registered under
        /// them (full product-relative paths) to <paramref name="path"/>, merging into a sensor
        /// already there. The access key's product only; refusals are logged and the result is always Ok.
        /// </summary>
        Task<TaskResult> ApplyPreviousPathsAsync(Guid key, Guid productId, string path, IReadOnlyList<string> previousPaths,
            SensorType? type, InitiatorInfo initiator, CancellationToken token = default);

        /// <summary>
        /// The previous paths of every registration of one batch, applied together: a move away
        /// from a path runs before a move onto it, and a path the batch registers again does not
        /// stay an alias of the sensor that left it. Pass ALL registrations of the batch, also
        /// those without previous paths. Refusals are logged and the result is always Ok.
        /// </summary>
        Task<TaskResult> ApplyPreviousPathsAsync(Guid key, Guid productId, IReadOnlyList<PreviousPathsRegistration> registrations,
            InitiatorInfo initiator, CancellationToken token = default);

        /// <summary>Remove one alias of a moved sensor; false when the sensor or the alias does not exist.</summary>
        Task<bool> RemoveSensorAliasAsync(Guid sensorId, Guid productId, string path,
            InitiatorInfo initiator = null, CancellationToken token = default);
        Task UpdateMutedSensorStateAsync(Guid sensorId, InitiatorInfo initiator, DateTime? endOfMuting = null);
        /// <summary>Clears a sensor's history; an error for a table sensor, whose rows are not values (#1844).</summary>
        Task<TaskResult> ClearSensorHistoryAsync(ClearHistoryRequest request, CancellationToken token = default);
        Task CheckSensorsHistoryAsync(CancellationToken token = default);
        Task ClearNodeHistoryAsync(ClearHistoryRequest request, CancellationToken token = default);

        BaseSensorModel GetSensor(Guid sensorId);
        IEnumerable<BaseSensorModel> GetSensorsByFolder(HashSet<Guid> folderIds = null);


        IAsyncEnumerable<List<BaseValue>> GetSensorValues(HistoryRequestModel request);
        IAsyncEnumerable<List<BaseValue>> GetSensorValuesPage(Guid sensorId, DateTime from, DateTime to, int count, RequestOptions requestOptions = default);

        // True while another caller holds the per-sensor file-history lock for
        // this sensor: a file-sensor history read issued now answers an empty
        // stream. Consumers that must distinguish "busy" from "no values"
        // (the management API history endpoint) consult this before and after
        // their read (#1387).
        bool IsFileHistoryReadInProgress(Guid sensorId);

        SensorHistoryInfo GetSensorHistoryInfo(Guid sensorId);
        NodeHistoryInfo GetNodeHistoryInfo(Guid nodeId);

        //void UpdateCacheState();

        Task ClearEmptyNodesAsync(ProductModel product, CancellationToken token = default);

        Task SaveLastStateToDbAsync(CancellationToken token = default);

        Task RemoveChatsFromPoliciesAsync(Guid folderId, List<Guid> chats, InitiatorInfo initiator);

        // #1409: null out ScheduleId on every policy that references the given
        // schedule, so a deleted schedule leaves schedule-less policies instead
        // of dangling ids (fail-open + a repeated missing-id error log). The
        // token stops the dispatch of further detach work (already-queued
        // chunks still complete). The result reports COMPLETION and the method
        // never throws: Ok only when every referenced entity was detached —
        // the caller must NOT delete the schedule otherwise (a deleted
        // schedule makes the surviving dangling ids permanent; a live one
        // lets a Remove retry re-run the idempotent detach).
        Task<TaskResult> DetachAlertScheduleFromPoliciesAsync(Guid scheduleId, CancellationToken token = default);

        List<AlertTemplateModel> GetAlertTemplateModels();

        // Success/Error keep the #1394 contract (false + products-naming error
        // is the partial-apply/DB-failure channel the 409 renders). Warnings
        // (#1401) carry the per-policy VALIDATION rejections of an apply that
        // PERSISTED — one entry per rejected policy; they never flip Success.
        // The optional initiator (#1610): the write's AlertTemplate-type
        // initiator stamped with the request's undo group — the fan-out
        // policy records copy the group link. Null keeps the canonical
        // unstamped initiator.
        Task<(bool Success, string Error, List<TemplateApplyWarning> Warnings)> AddAlertTemplateAsync(AlertTemplateModel model, InitiatorInfo initiator = null, CancellationToken token = default);

        AlertTemplateModel GetAlertTemplate(Guid id);

        Task<(bool Success, string Error)> RemoveAlertTemplateAsync(Guid id, InitiatorInfo initiator = null, CancellationToken token = default);

        Task RunSensorsSelfDestroyAsync(CancellationToken token = default);

        Task RunProductsSelfDestroyAsync(CancellationToken token = default);

        List<BaseSensorModel> GetSensorsByAlertSchedule(Guid id);

        // Batch form of GetSensorsByAlertSchedule for page-sized id sets: one pass
        // over the sensor table instead of one full scan per id. Schedules absent
        // from the result map simply have no sensors.
        Dictionary<Guid, List<BaseSensorModel>> GetSensorsByAlertSchedules(IReadOnlyCollection<Guid> ids);
    }
}