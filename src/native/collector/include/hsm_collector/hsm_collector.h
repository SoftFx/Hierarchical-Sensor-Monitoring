#pragma once

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

/* The native collector's OWN version (semver) — INDEPENDENT of the managed C# collector, the host
   application (e.g. the agent), and the server; each is a distinct product with its own version.
   Bump per src/native/collector/CLAUDE.md: MAJOR for a breaking ABI change; MINOR for additive ABI
   growth (a new exported hsm_* function / appended struct field); PATCH for a backward-compatible
   behavior/logic change that does not touch the ABI (e.g. a logging change). hsm_collector_version()
   returns the packed value at runtime; HSM_COLLECTOR_VERSION_STRING is the "MAJOR.MINOR.PATCH" form
   reported as the ".module/Collector version" sensor. */
#define HSM_COLLECTOR_VERSION_MAJOR 0
#define HSM_COLLECTOR_VERSION_MINOR 21
#define HSM_COLLECTOR_VERSION_PATCH 0
#define HSM_COLLECTOR_VERSION \
    ((HSM_COLLECTOR_VERSION_MAJOR * 10000) + (HSM_COLLECTOR_VERSION_MINOR * 100) + HSM_COLLECTOR_VERSION_PATCH)

#define HSM_COLLECTOR_VERSION_STRINGIFY_(x) #x
#define HSM_COLLECTOR_VERSION_STRINGIFY(x) HSM_COLLECTOR_VERSION_STRINGIFY_(x)
#define HSM_COLLECTOR_VERSION_STRING                             \
    HSM_COLLECTOR_VERSION_STRINGIFY(HSM_COLLECTOR_VERSION_MAJOR) \
    "." HSM_COLLECTOR_VERSION_STRINGIFY(HSM_COLLECTOR_VERSION_MINOR) "." HSM_COLLECTOR_VERSION_STRINGIFY(HSM_COLLECTOR_VERSION_PATCH)

typedef struct hsm_collector_t hsm_collector_t;
typedef struct hsm_sensor_t hsm_sensor_t;

/* Fixed underlying type so ANY int value is a valid object representation. The C ABI
   receives untrusted integers for enum-typed parameters (e.g. a caller passing a bad
   sensor status) and validates them at runtime; without a fixed type, merely loading an
   out-of-range value would be UB (caught by -fsanitize=enum). C++ and C23 support the
   syntax; older C is int-compatible already, so it falls back to a plain enum. */
#if defined(__cplusplus) || (defined(__STDC_VERSION__) && __STDC_VERSION__ >= 202311L)
#define HSM_ENUM_INT32 : int32_t
#else
#define HSM_ENUM_INT32
#endif

typedef enum hsm_result_t HSM_ENUM_INT32
{
    HSM_RESULT_OK = 0,
    HSM_RESULT_INVALID_ARGUMENT = 1,
    HSM_RESULT_INVALID_STATE = 2,
    HSM_RESULT_NOT_FOUND = 3,
    HSM_RESULT_LIMIT_EXCEEDED = 4,
    HSM_RESULT_INTERNAL_ERROR = 255
} hsm_result_t;

/* Collector lifecycle status. Mirrors the managed CollectorStatus state machine
   (overview.md "Lifecycle"): Stopped -> Starting -> Running -> Stopping ->
   Stopped, and Any-except-Disposed -> Disposed (terminal). */
typedef enum hsm_collector_status_t HSM_ENUM_INT32
{
    HSM_COLLECTOR_STATUS_STOPPED = 0,
    HSM_COLLECTOR_STATUS_STARTING = 1,
    HSM_COLLECTOR_STATUS_RUNNING = 2,
    HSM_COLLECTOR_STATUS_STOPPING = 3,
    HSM_COLLECTOR_STATUS_DISPOSED = 4
} hsm_collector_status_t;

typedef enum hsm_sensor_status_t HSM_ENUM_INT32
{
    HSM_SENSOR_STATUS_OFF_TIME = 0,
    HSM_SENSOR_STATUS_OK = 1,
    HSM_SENSOR_STATUS_WARNING = 2,
    HSM_SENSOR_STATUS_ERROR = 3
} hsm_sensor_status_t;

typedef enum hsm_sensor_type_t HSM_ENUM_INT32
{
    HSM_SENSOR_TYPE_BOOLEAN = 0,
    HSM_SENSOR_TYPE_INT = 1,
    HSM_SENSOR_TYPE_DOUBLE = 2,
    HSM_SENSOR_TYPE_STRING = 3,
    HSM_SENSOR_TYPE_INT_BAR = 4,
    HSM_SENSOR_TYPE_DOUBLE_BAR = 5,
    HSM_SENSOR_TYPE_FILE = 6,
    HSM_SENSOR_TYPE_TIMESPAN = 7,
    HSM_SENSOR_TYPE_VERSION = 8,
    HSM_SENSOR_TYPE_RATE = 9,
    HSM_SENSOR_TYPE_ENUM = 10
} hsm_sensor_type_t;

/* ---- Alert DSL (mirrors HSMDataCollector.Alerts) -------------------------------------------
   An alert is built before its sensor and attached at registration. The frozen enums below carry
   the EXACT numeric values of the managed AlertOperation/AlertProperty/AlertCombination/TargetType/
   AlertDestinationMode/AlertRepeatMode (HSMSensorDataObjects.SensorRequests) so the registration
   payload is byte-identical on the wire. */
typedef struct hsm_alert_t hsm_alert_t;

/* Which list the alert lands in: a data alert (instant/bar conditions) goes to AddOrUpdate.Alerts;
   a TTL alert (IfInactivityPeriodIs) goes to AddOrUpdate.TtlAlerts and its inactivity period also
   populates AddOrUpdate.TTLs (ticks). The instant/bar split is purely which condition properties
   are valid; both serialize into the same Alerts array. */
typedef enum hsm_alert_kind_t HSM_ENUM_INT32
{
    HSM_ALERT_KIND_INSTANT = 0,
    HSM_ALERT_KIND_BAR = 1,
    HSM_ALERT_KIND_TTL = 2
} hsm_alert_kind_t;

typedef enum hsm_alert_combination_t HSM_ENUM_INT32
{
    HSM_ALERT_COMBINATION_AND = 0,
    HSM_ALERT_COMBINATION_OR = 1
} hsm_alert_combination_t;

typedef enum hsm_alert_operation_t HSM_ENUM_INT32
{
    HSM_ALERT_OP_LESS_THAN_OR_EQUAL = 0,
    HSM_ALERT_OP_LESS_THAN = 1,
    HSM_ALERT_OP_GREATER_THAN = 2,
    HSM_ALERT_OP_GREATER_THAN_OR_EQUAL = 3,
    HSM_ALERT_OP_EQUAL = 4,
    HSM_ALERT_OP_NOT_EQUAL = 5,
    HSM_ALERT_OP_IS_CHANGED = 20,
    HSM_ALERT_OP_IS_ERROR = 21,
    HSM_ALERT_OP_IS_OK = 22,
    HSM_ALERT_OP_IS_CHANGED_TO_ERROR = 23,
    HSM_ALERT_OP_IS_CHANGED_TO_OK = 24,
    HSM_ALERT_OP_CONTAINS = 30,
    HSM_ALERT_OP_STARTS_WITH = 31,
    HSM_ALERT_OP_ENDS_WITH = 32,
    HSM_ALERT_OP_RECEIVED_NEW_VALUE = 50
} hsm_alert_operation_t;

typedef enum hsm_alert_property_t HSM_ENUM_INT32
{
    HSM_ALERT_PROP_STATUS = 0,
    HSM_ALERT_PROP_COMMENT = 1,
    HSM_ALERT_PROP_VALUE = 20,
    HSM_ALERT_PROP_MIN = 101,
    HSM_ALERT_PROP_MAX = 102,
    HSM_ALERT_PROP_MEAN = 103,
    HSM_ALERT_PROP_COUNT = 104,
    HSM_ALERT_PROP_LAST_VALUE = 105,
    HSM_ALERT_PROP_FIRST_VALUE = 106,
    HSM_ALERT_PROP_LENGTH = 120,
    HSM_ALERT_PROP_ORIGINAL_SIZE = 151,
    HSM_ALERT_PROP_NEW_SENSOR_DATA = 200,
    HSM_ALERT_PROP_EMA_VALUE = 210,
    HSM_ALERT_PROP_EMA_MIN = 211,
    HSM_ALERT_PROP_EMA_MAX = 212,
    HSM_ALERT_PROP_EMA_MEAN = 213,
    HSM_ALERT_PROP_EMA_COUNT = 214
} hsm_alert_property_t;

typedef enum hsm_alert_target_type_t HSM_ENUM_INT32
{
    HSM_ALERT_TARGET_CONST = 0,
    HSM_ALERT_TARGET_LAST_VALUE = 1
} hsm_alert_target_type_t;

typedef enum hsm_alert_destination_mode_t HSM_ENUM_INT32
{
    HSM_ALERT_DESTINATION_NOT_INITIALIZED = 1,
    HSM_ALERT_DESTINATION_EMPTY = 2,
    HSM_ALERT_DESTINATION_FROM_PARENT = 3,
    HSM_ALERT_DESTINATION_ALL_CHATS = 200
} hsm_alert_destination_mode_t;

typedef enum hsm_alert_repeat_mode_t HSM_ENUM_INT32
{
    HSM_ALERT_REPEAT_FIVE_MINUTES = 5,
    HSM_ALERT_REPEAT_TEN_MINUTES = 6,
    HSM_ALERT_REPEAT_FIFTEEN_MINUTES = 7,
    HSM_ALERT_REPEAT_THIRTY_MINUTES = 10,
    HSM_ALERT_REPEAT_HOURLY = 20,
    HSM_ALERT_REPEAT_DAILY = 50,
    HSM_ALERT_REPEAT_WEEKLY = 100
} hsm_alert_repeat_mode_t;

/* Built-in alert icons. hsm_alert_set_icon maps these to the same UTF-8 emoji the managed
   AlertIcon.ToUtf8() produces; pass an arbitrary emoji with hsm_alert_set_icon_raw instead. */
typedef enum hsm_alert_icon_t HSM_ENUM_INT32
{
    HSM_ALERT_ICON_OK = 0,
    HSM_ALERT_ICON_WARNING = 1,
    HSM_ALERT_ICON_ERROR = 2,
    HSM_ALERT_ICON_PAUSE = 3,
    HSM_ALERT_ICON_ARROW_UP = 10,
    HSM_ALERT_ICON_ARROW_DOWN = 11,
    HSM_ALERT_ICON_CLOCK = 100,
    HSM_ALERT_ICON_HOURGLASS = 101
} hsm_alert_icon_t;

/* User callbacks for function sensors. Invoked on the collector's scheduler thread OUTSIDE any
   collector/sensor lock (re-entering the same sensor from a callback is safe); they must not
   throw across the C ABI boundary, and must NOT call a collector lifecycle method
   (start/stop/dispose) — doing so from the scheduler thread would join that thread on itself.
   LIFETIME: `user_data` must outlive the COLLECTOR, not just the sensor handle —
   hsm_sensor_release frees only the handle, the collector keeps the sensor registered and the
   scheduler keeps invoking the callback until the collector is destroyed. */
typedef int32_t (*hsm_int_function_t)(void* user_data);
typedef int32_t (*hsm_int_values_function_t)(const int32_t* values, int32_t count, void* user_data);

/* Mirrors the managed CollectorOptions (public-api/feature.md). Every numeric
   field uses 0 to mean "take the managed default" shown in [brackets]; pass an
   explicit value to override. Validation (hsm_collector_create) rejects a blank
   access_key/server_address, a port outside 1..65535, and any negative numeric
   field. The DataSender transport seam is not exposed here — it arrives with the
   HTTP transport (#1096). */
typedef struct hsm_collector_options_t
{
    /* Connection. */
    const char* access_key;     /* required, non-blank */
    const char* server_address; /* required, non-blank */
    int32_t port;               /* 1..65535 */
    const char* client_name;    /* may be NULL */
    const char* module;         /* path prefix; may be NULL/blank */
    const char* computer_name;  /* path prefix; may be NULL/blank */

    /* Pipeline. The queue evicts its oldest value when max_queue_size is exceeded.
       NOTE: the managed package/period defaults dispatch every 15 s; the
       conformance harness sets a small package/period explicitly so the corpus
       stays fast — the 0-default here is the production value, not the test one. */
    int32_t max_queue_size;            /* [20000]  > 0 */
    int32_t max_values_in_package;     /* [1000]   > 0 */
    int32_t package_collect_period_ms; /* [15000]  > 0 */
    int32_t request_timeout_ms;        /* [30000]  > 0 */
    int32_t max_sensors;               /* [100000] > 0 — registration cap */

    /* Transport flags (consumed once the HTTP sender lands, #1096). */
    bool allow_untrusted_server_certificate; /* [false] */
    bool allow_plaintext_transport;          /* [false] */

    /* Error deduplication (see hsm_collector_set_logger). A window of 0 logs
       every message immediately with no dedup. */
    int64_t exception_deduplicator_window_ms; /* [3600000] >= 0 */
    int32_t max_deduplicated_messages;        /* [1000]    > 0 */
} hsm_collector_options_t;

/* Packed ABI version (see HSM_COLLECTOR_VERSION). Lets a consumer built against
   one header verify the linked library is compatible. */
int32_t hsm_collector_version(void);

hsm_result_t hsm_collector_create(const hsm_collector_options_t* options, hsm_collector_t** out_collector);
void hsm_collector_destroy(hsm_collector_t* collector);

/* Start/Stop should be driven from one thread (or serialized externally), same
   assumption as the managed collector. Both are idempotent: Start while Running
   and Stop while Stopped are no-ops returning OK. Start/Stop on a Disposed
   collector are rejected with HSM_RESULT_INVALID_STATE. */
hsm_result_t hsm_collector_start(hsm_collector_t* collector);
hsm_result_t hsm_collector_stop(hsm_collector_t* collector);

/* Current lifecycle status. Safe to call from any thread/state. */
hsm_collector_status_t hsm_collector_status(const hsm_collector_t* collector);

/* Dispose: terminal and idempotent, never fails, callable from any thread/state.
   Stops the collector if it is running — joining an in-flight Stop on another
   thread rather than issuing a duplicate, so exactly one stopped-notification
   fires and the terminal mode wins — then moves to Disposed. After dispose,
   create/start/stop/registration are rejected without crashing the host.
   destroy() still frees the handle; dispose() is the graceful terminal
   transition and may be called before destroy(). */
void hsm_collector_dispose(hsm_collector_t* collector);

/* TestConnection: callable in any lifecycle state (mirrors the managed
   ConnectionResult.IsOk). Returns OK when the sender reports the server
   reachable. Until the HTTP transport lands (#1096) the in-memory sender always
   reports reachable. */
hsm_result_t hsm_collector_test_connection(hsm_collector_t* collector);

/* Switch the collector from the in-memory recording sender to the real libcurl
   HTTP transport: values serialize to the .NET server WIRE format and are POSTed
   to /list, and every sensor is registered (wire AddOrUpdate batch -> /commands)
   at Start. Call BEFORE Start. Returns HSM_RESULT_OK on success, or
   HSM_RESULT_INVALID_STATE when the library was built without the HTTP transport
   (HSM_COLLECTOR_HTTP off). Default builds stay on the in-memory sender (#1165). */
hsm_result_t hsm_collector_use_http_transport(hsm_collector_t* collector);

/* Make the collector session the transport: one persistent WebSocket to the server
   (GET /api/sensors/session) that carries value batches and sensor registrations as frames, each
   confirmed by the server. Call instead of hsm_collector_use_http_transport, before Start.
   A collector on a session sends nothing over the HTTP routes and never falls back to them: while
   no session is up, values wait in the queue as they do when the server is unreachable.
   File values travel in `list` frames like the other values (since #1660 step 2b; before, they were
   refused with HSM_RESULT_INVALID_STATE). Needs a libcurl of at least 8.14.0
   built with WebSocket support; without it Start still completes, one error is logged and nothing
   is delivered. Returns HSM_RESULT_INVALID_STATE unless the collector is stopped, or when the
   library was built without the HTTP transport. Since 0.12.0. */
hsm_result_t hsm_collector_use_session_transport(hsm_collector_t* collector);

/* Install the ready-made Windows PDH / Win32 metric-source factory (#1164): the value-typed default
   sensors (Total CPU, Free RAM, disk gauges, free disk, process counters, TCP connections) read live
   values via PDH/Win32 each post period. Call BEFORE Start. Returns HSM_RESULT_OK on Windows, or
   HSM_RESULT_INVALID_STATE on other platforms. Equivalent to installing the Windows factory through
   hsm_collector_set_metric_source_factory; a custom factory may be installed instead. */
hsm_result_t hsm_collector_install_windows_metric_sources(hsm_collector_t* collector);

/* Install the ready-made Linux /proc + statvfs metric-source factory (#1414): the value-typed
   default sensors of the Unix catalog (Total CPU, Free RAM, free disk space, process CPU / memory /
   thread count) read live values each post period. Every source reads the SAME OS truth the managed
   Unix sensor reads and runs the mirrored normalization (repo rule #10), so the two collectors
   cannot drift. Call BEFORE Start. Returns HSM_RESULT_OK on Linux, or HSM_RESULT_INVALID_STATE on
   other platforms. Equivalent to installing the Linux factory through
   hsm_collector_set_metric_source_factory; a custom factory may be installed instead. */
hsm_result_t hsm_collector_install_linux_metric_sources(hsm_collector_t* collector);

/* Lifecycle observer (portable ILifecycleListener equivalent). The callback
   fires on the thread driving the transition, under the lifecycle lock, AFTER
   the status changes; only transitions after registration are delivered (no
   replay). A throwing/crashing callback is isolated — it can neither cross the
   C ABI boundary nor break the collector. The callback may read collector state
   and may add another listener, but must NOT call a lifecycle method
   (start/stop/dispose) — that thread already holds the lifecycle lock.
   `user_data` must outlive the collector. NULL callback returns INVALID_ARGUMENT. */
typedef void (*hsm_lifecycle_callback_t)(hsm_collector_status_t status, void* user_data);
hsm_result_t hsm_collector_add_lifecycle_listener(
    hsm_collector_t* collector,
    hsm_lifecycle_callback_t callback,
    void* user_data);

/* Pluggable log sink. Levels mirror the managed ICollectorLogger (debug/info/
   error). The callback is wrapped swallow-all: an exception escaping it is
   caught and dropped (a broken logger must never break the collector). Error
   messages pass through the MessageDeduplicator first (window/capacity from the
   options). Passing a NULL callback clears the sink. */
typedef enum hsm_log_level_t HSM_ENUM_INT32
{
    HSM_LOG_LEVEL_DEBUG = 0,
    HSM_LOG_LEVEL_INFO = 1,
    HSM_LOG_LEVEL_ERROR = 2
} hsm_log_level_t;
typedef void (*hsm_log_callback_t)(hsm_log_level_t level, const char* message, void* user_data);
hsm_result_t hsm_collector_set_logger(hsm_collector_t* collector, hsm_log_callback_t callback, void* user_data);

/* Built-in rolling file logger (parity with the managed NLog default sink). Writes
   <directory>/DataCollector_<UTC-date>.txt (every level >= min_level) and
   <directory>/DataCollector_error_<UTC-date>.txt (errors only), asynchronously,
   rolling when the UTC date changes; line format "yyyy-MM-dd HH:mm:ss|LEVEL| message".
   Complements set_logger: both the callback (if any) and the file receive every
   message (the file applies its own min_level filter). Call before Start. */
hsm_result_t hsm_collector_enable_file_logging(
    hsm_collector_t* collector, const char* directory, hsm_log_level_t min_level);

hsm_result_t hsm_collector_create_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_bool_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
/* A custom Double sensor driven by the installed metric-source factory (#1164 value-source plugin):
   the factory supplies the value each post_period_ms instead of the app calling AddValue. The crypto-
   quote plugin is the canonical use. post_period_ms must be > 0. */
hsm_result_t hsm_collector_create_metric_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_string_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_enum_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
/* TimeSpan (type 7) and Version (type 8) instant sensors. TimeSpan values are 100-ns ticks
   (TimeSpan.Ticks); Version values are the four components (major.minor[.build[.revision]]) with
   a negative component meaning "absent" — both serialize exactly like the managed DTOs
   ("1.02:03:04.0050000" / "1.2.3.4"). */
hsm_result_t hsm_collector_create_timespan_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_version_sensor(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_t** out_sensor);
/* Sensor registration metadata (the AddOrUpdate command in the managed collector).
   Every sensor registers on every collector start, and immediately when created while
   the collector is running. The recorded registration JSON is the canonical
   cross-language registration text (see registration_contract.hsmtest). */
typedef struct hsm_enum_option_t
{
    int32_t key;
    const char* value;
    int32_t color;
    const char* description;
} hsm_enum_option_t;

/* ttl_ms <= 0 => no TTL; unit < 0 => unset (codes per the managed Unit enum);
   description may be NULL (instant sensors default to an empty description). */
hsm_result_t hsm_collector_create_int_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t ttl_ms,
    int32_t unit,
    const char* description,
    hsm_sensor_t** out_sensor);
/* Service-commands sensor (CreateServiceCommandsSensor): a string sensor reporting fixed lifecycle
   commands with an initiator comment. Registers at ".module/Service commands" with the managed
   Description and an implicit alert (IfReceivedNewValue -> ThenSendNotification("[$product] $value -
   $comment")). The send helpers post the exact managed command strings; the comment is always
   "Initiator: <initiator>". send_update_version omits the "from <old>" clause when old_version is
   NULL/empty ("Service update to <new>" vs "Service update from <old> to <new>"). */
hsm_result_t hsm_collector_create_service_commands_sensor(hsm_collector_t* collector, hsm_sensor_t** out_sensor);
hsm_result_t hsm_service_commands_send_custom(hsm_sensor_t* sensor, const char* command, const char* initiator);
hsm_result_t hsm_service_commands_send_restart(hsm_sensor_t* sensor, const char* initiator);
hsm_result_t hsm_service_commands_send_start(hsm_sensor_t* sensor, const char* initiator);
hsm_result_t hsm_service_commands_send_stop(hsm_sensor_t* sensor, const char* initiator);
hsm_result_t hsm_service_commands_send_update(hsm_sensor_t* sensor, const char* initiator);
hsm_result_t hsm_service_commands_send_update_version(
    hsm_sensor_t* sensor,
    const char* initiator,
    const char* new_version,
    const char* old_version);

/* ---- Default-sensor catalog (#1099) --------------------------------------------------------
   The built-in sensors of IWindowsCollection/IUnixCollection (managed Prototypes/Collections). Each
   id maps 1:1 to a managed prototype and registers a byte-identical AddOrUpdateSensorRequest:
   path (.computer/.module + category + name), SensorType, OriginalUnit, Statistics, KeepHistory,
   TTLs, AggregateData/EnableGrafana/IsSingleton, EnumOptions, and the default alert(s). The
   per-sensor Description is NOT part of the byte contract: the managed originals interpolate
   machine-specific data (process name, readable periods) and are non-deterministic.

   LIVE VALUES are out of scope here — a default sensor reads from the metric-source seam
   (hsm_metric_source_*), whose production factory is a no-op; the real PDH/WMI/registry/EventLog
   (Windows) and procfs (Linux) readers are the #1099 live-value follow-up. The .NET-specific
   time-in-GC sensors are intentionally dropped (no managed GC in a native host). The Unix surface
   is the managed parity subset (process / total CPU / free RAM / root free-disk + prediction). */
typedef enum hsm_default_sensor_t HSM_ENUM_INT32
{
    /* Process (.module/Process <name>/...). DoubleBar; EMA except CPU. */
    HSM_DEFAULT_PROCESS_CPU = 0,
    HSM_DEFAULT_PROCESS_MEMORY = 1,
    HSM_DEFAULT_PROCESS_THREAD_COUNT = 2,
    HSM_DEFAULT_PROCESS_THREADPOOL_THREAD_COUNT = 3,
    /* System (.computer/...). DoubleBar; EMA. */
    HSM_DEFAULT_TOTAL_CPU = 10,
    HSM_DEFAULT_FREE_RAM_MEMORY = 11,
    /* Disks (.computer/Disks monitoring/...). disk_letter substitutes the {letter} segment. */
    HSM_DEFAULT_FREE_DISK_SPACE = 20,
    HSM_DEFAULT_FREE_DISK_SPACE_PREDICTION = 21,
    HSM_DEFAULT_ACTIVE_DISK_TIME = 22,
    HSM_DEFAULT_DISK_QUEUE_LENGTH = 23,
    HSM_DEFAULT_DISK_AVERAGE_WRITE_SPEED = 24,
    /* Unix disk pair (#1414). The managed Unix prototypes name the sensor WITHOUT a drive letter
       ("Free space on disk"), because a Unix host reports one root mount — so these are separate
       catalog rows, not the {letter} rows with an empty substitution. Registered by
       add_disk_monitoring_sensors when the collector is BUILT for Linux. */
    HSM_DEFAULT_UNIX_FREE_DISK_SPACE = 25,
    HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION = 26,
    /* Windows OS info (.computer/Windows OS info/..., 12 h). */
    HSM_DEFAULT_WINDOWS_LAST_RESTART = 30,
    HSM_DEFAULT_WINDOWS_INSTALL_DATE = 31,
    HSM_DEFAULT_WINDOWS_LAST_UPDATE = 32,
    HSM_DEFAULT_WINDOWS_VERSION = 33,
    /* Windows event logs (.computer/Windows OS info/Windows <Status> Logs (<Category>)). */
    HSM_DEFAULT_WINDOWS_APPLICATION_ERROR_LOGS = 40,
    HSM_DEFAULT_WINDOWS_SYSTEM_ERROR_LOGS = 41,
    HSM_DEFAULT_WINDOWS_APPLICATION_WARNING_LOGS = 42,
    HSM_DEFAULT_WINDOWS_SYSTEM_WARNING_LOGS = 43,
    /* Network (.computer/Network/..., 1 min, KeepHistory 90 d). */
    HSM_DEFAULT_NETWORK_CONNECTIONS_ESTABLISHED = 50,
    HSM_DEFAULT_NETWORK_CONNECTION_FAILURES = 51,
    HSM_DEFAULT_NETWORK_CONNECTIONS_RESET = 52,
    /* Per-interface network speed (.computer/Network/{iface}/..., DoubleBar, MB/sec, 1 min, TTL 5 min).
       interface_name in params substitutes the {iface} segment; NULL => "Ethernet". */
    HSM_DEFAULT_NETWORK_INTERFACE_RECEIVED_MB_SEC = 53,
    HSM_DEFAULT_NETWORK_INTERFACE_SENT_MB_SEC = 54,
    /* Module info (.module/...). */
    HSM_DEFAULT_COLLECTOR_ALIVE = 60,
    HSM_DEFAULT_COLLECTOR_VERSION = 61,
    HSM_DEFAULT_COLLECTOR_ERRORS = 62,
    HSM_DEFAULT_PRODUCT_VERSION = 63,
    HSM_DEFAULT_SERVICE_STATUS = 64,
    /* Queue self-diagnostics (.module/Collector queue stats/..., priority). */
    HSM_DEFAULT_QUEUE_OVERFLOW = 70,
    HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT = 71,
    HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME = 72,
    HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE = 73
} hsm_default_sensor_t;

/* Deterministic substitutions for the volatile path/alert segments (the managed prototypes read
   these from the live machine). All fields are optional: NULL/sentinel takes the documented
   default. Start from hsm_default_sensor_params_default(). Only process_name and disk_letter affect
   the registration today; the remaining fields are RESERVED for the #1099 live-value follow-up
   (the readers + non-host service placement) and are currently ignored. */
typedef struct hsm_default_sensor_params_t
{
    const char* process_name;    /* "Process <name>" category; NULL => "process". Native hosts leave it
                                    NULL ON PURPOSE (#1429): the fixed ".module/Process process" node is
                                    identical on every host, so one HSM alert template matches all of
                                    them. Do not default it to the real process name. */
    const char* disk_letter;     /* the {letter} in a disk sensor name; NULL => "C" */
    const char* interface_name;  /* the {iface} in a per-interface network sensor name; NULL => "Ethernet" */
    const char* service_name;    /* RESERVED (not yet honored): service-status resolution */
    int is_host_service;         /* RESERVED (not yet honored): service-status registers under .module
                                    regardless — non-host placement lands with the live readers */
    const char* product_version; /* The connected application's version. In
                                    hsm_collector_add_all_module_sensors it both gates WHETHER the
                                    product-version sensor registers (NULL/empty => skip) and is parsed
                                    + emitted as the sensor's value ("M.m[.b[.r]]") with a
                                    "Start: dd/MM/yyyy HH:mm:ss" comment on every Start and a
                                    "Stop: dd/MM/yyyy HH:mm:ss" comment on every Stop (UTC).
                                    Ignored by hsm_collector_add_default_sensor (no emission
                                    there). */
} hsm_default_sensor_params_t;

hsm_default_sensor_params_t hsm_default_sensor_params_default(void);

/* Register one built-in sensor. `params` may be NULL (all defaults). The handle is owned by the
   collector like any other sensor; out_sensor may be NULL if the caller does not need it. */
hsm_result_t hsm_collector_add_default_sensor(
    hsm_collector_t* collector,
    hsm_default_sensor_t id,
    const hsm_default_sensor_params_t* params,
    hsm_sensor_t** out_sensor);

/* Group helpers mirroring the managed AddAll* surface; product_version may be NULL to skip the
   product-version sensor.

   PLATFORM-CORRECT COMPOSITION (#1414). The managed collector picks WindowsSensorsCollection or
   UnixSensorsCollection at runtime; the native collector is compiled for one OS, so the choice is
   made at compile time:
   - On Linux, add_disk_monitoring_sensors registers the Unix pair (free space + prediction, no
     drive letter) and add_all_computer_sensors registers system + disk only — mirroring
     UnixSensorsCollection.AddAllComputerSensors. The Windows-only info / event-log / network nodes
     are NOT registered there: they could never produce a value on Linux and would only add
     permanently empty sensors to the server tree.
   - Everywhere else the composition is unchanged: the five Windows disk sensors, plus
     windows-info and network in add_all_computer_sensors. The guard is deliberately __linux__,
     not "not Windows": Linux is the only non-Windows platform with live readers and a CI lane;
     other Unixes keep their previous composition until they get the same treatment.
   Semantic note for consumers: this is a behavior change of these two group helpers on Linux
   between 0.6.x and 0.7.0 (the ABI itself is unchanged) — a Linux host upgrading across 0.7.0
   registers a different, smaller computer sensor set.
   add_windows_info_monitoring_sensors / add_all_network_sensors stay callable on any platform (the
   registration payload is platform-agnostic text) — they are simply not part of the Linux
   all-computer set. */
hsm_result_t hsm_collector_add_all_default_sensors(hsm_collector_t* collector, const char* product_version);
hsm_result_t hsm_collector_add_all_computer_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_all_module_sensors(hsm_collector_t* collector, const char* product_version);
hsm_result_t hsm_collector_add_process_monitoring_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_system_monitoring_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_disk_monitoring_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_windows_info_monitoring_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_all_network_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_collector_monitoring_sensors(hsm_collector_t* collector);
hsm_result_t hsm_collector_add_all_queue_diagnostic_sensors(hsm_collector_t* collector);

/* ---- Metric-source seam (#1099) ------------------------------------------------------------
   The native equivalent of IPerformanceCounterFactory/IPerformanceCounter: the value source a
   default monitoring sensor reads on each scheduled tick. A source returns a sample, signals "no
   value this tick", or reports a read failure; on a source fault the collector disposes and
   recreates it (managed recreate-on-InvalidOperationException), and disposes it on stop. Every
   reported failure reaches the collector's error channel — the deduplicated error log and, when it
   is registered, the `.module/Collector errors` sensor — and a value-typed (non-bar) sensor also
   posts one Error-status value carrying the message, exactly as the managed monitoring base does
   when its GetValue throws (#1426). The DEFAULT factory is a no-op
   that never yields a value — installing a real factory (or a fake, for tests) is what feeds live
   data. Callbacks run on the scheduler thread outside any collector lock and must not throw across
   the boundary or call a lifecycle method. */
typedef enum hsm_metric_read_t HSM_ENUM_INT32
{
    HSM_METRIC_READ_OK = 0,       /* *out_value holds this tick's sample */
    HSM_METRIC_READ_NO_VALUE = 1, /* no sample this tick (skip the post) */
    HSM_METRIC_READ_ERROR = 2,    /* the SOURCE is faulted: the collector recreates it */
    /* (#1426) THIS READ failed and the source is still usable (an unreadable /proc file, a failing
       statvfs): the collector reports `sample.error` through its error channel and KEEPS the
       source, so a stateful reader does not lose its baseline over a transient failure. Never
       answer a legitimately empty tick with this — that is HSM_METRIC_READ_NO_VALUE, which stays
       silent by design (a rate source seeding its baseline, a quiet delta counter). */
    HSM_METRIC_READ_SAMPLE_ERROR = 3
} hsm_metric_read_t;

/* Create a source for `sensor_path` (the full registered path). Return NULL to leave the sensor
   without a live source (it still registers). `factory_user_data` is the pointer registered with
   the factory; `out_source_user_data` receives a per-source pointer handed back to read/dispose. */
typedef hsm_metric_read_t (*hsm_metric_read_fn)(void* source_user_data, double* out_value);
typedef void (*hsm_metric_dispose_fn)(void* source_user_data);
typedef int (*hsm_metric_source_factory_fn)(
    void* factory_user_data,
    const char* sensor_path,
    hsm_metric_read_fn* out_read,
    hsm_metric_dispose_fn* out_dispose,
    void** out_source_user_data);

/* Install the metric-source factory (replaces the no-op default). Passing NULL restores the no-op.
   At Start each value-typed default/candidate sensor asks the factory for a reader for its path; a
   bound sensor then posts live values each post period (DoubleBar/IntBar as a one-sample bar,
   Double/Int as a value), recreating its source on a READ_ERROR and disposing it on Stop (#1164).
   For Windows, `hsm_collector_install_windows_metric_sources` installs a ready-made PDH factory. */
hsm_result_t hsm_collector_set_metric_source_factory(
    hsm_collector_t* collector,
    hsm_metric_source_factory_fn factory,
    void* factory_user_data);

/* ---- Typed metric sources (#1426) -----------------------------------------------------------
   The double-only seam above cannot say WHY a read failed (so a broken source degrades silently,
   against root rule #8) and cannot carry a non-double value (so the TimeSpan-typed
   "Free space on disk prediction" had no live value at all). Both gaps are closed additively: the
   callbacks and the setter above keep their exact signatures and semantics, a source that fills
   only `read` behaves precisely as before, and the two shipped platform factories plus any host
   plugin keep linking unchanged.

   `kind` declares which of the value fields this tick's sample was written to, and is ENFORCED: it
   must match the bound sensor's type (TIMESPAN_MS for a TimeSpan sensor, DOUBLE for every other
   value type, including the sample a bar accumulates), or the read is treated as a failure and
   reported like one. Leaving it at its default on a TimeSpan sensor would otherwise publish
   00:00:00 from an untouched `timespan_ms` — a wrong value with an OK status.

   `status`/`comment` are the posted value's status and comment (managed GetStatus/GetComment); an
   out-of-range status falls back to OK and a comment longer than 1024 characters is trimmed, the
   same guards every other value path applies. `error` is the failure detail for
   HSM_METRIC_READ_ERROR / HSM_METRIC_READ_SAMPLE_ERROR. The collector zero-initializes the struct,
   sets `struct_size`, `kind` and `status` before every call, and copies any string it keeps during
   the call — a source may point `comment`/`error` at its own storage. A source built against a
   NEWER header must not write past the `struct_size` it is handed. */
typedef enum hsm_metric_value_kind_t HSM_ENUM_INT32
{
    HSM_METRIC_VALUE_DOUBLE = 0,     /* `double_value` (the default; what `read` produces) */
    HSM_METRIC_VALUE_TIMESPAN_MS = 1 /* `timespan_ms` — required by a TimeSpan-typed sensor */
} hsm_metric_value_kind_t;

typedef struct hsm_metric_sample_t
{
    size_t struct_size;           /* sizeof as the COLLECTOR knows it; never written by the source */
    hsm_metric_value_kind_t kind; /* must match the sensor's type — see above */
    double double_value;
    int64_t timespan_ms;
    int32_t status;      /* hsm_sensor_status_t; HSM_SENSOR_STATUS_OK on entry */
    const char* comment; /* NULL => no comment */
    const char* error;   /* failure detail; NULL => the collector logs a generic line */
} hsm_metric_sample_t;

/* Reader for a typed source, and the optional auxiliary tick. Both use one signature; `refresh`
   ignores the sample's value fields and only its outcome + `error` are read. */
typedef hsm_metric_read_t (*hsm_metric_read_sample_fn)(void* source_user_data, hsm_metric_sample_t* sample);

/* Filled by the extended factory. The collector zero-initializes it and sets `struct_size`.
   - `read_sample` takes precedence over `read`; supply exactly one.
   - `refresh` is an OPTIONAL second cadence for sources whose posted value is derived from samples
     taken more often than it is posted — the native shape of a managed sensor that runs its own
     sampling loop beside the post loop (FreeDiskSpacePredictionBase: free space every 30 s,
     prediction posted every 5 min). It runs on the same scheduler thread as `read`, never
     concurrently with it, every `refresh_period_ms` (<= 0 disables it entirely). */
typedef struct hsm_metric_source_t
{
    size_t struct_size;
    hsm_metric_read_fn read;
    hsm_metric_read_sample_fn read_sample;
    hsm_metric_read_sample_fn refresh;
    int64_t refresh_period_ms;
    hsm_metric_dispose_fn dispose;
    void* user_data;
} hsm_metric_source_t;

/* Return non-zero after filling `out_source`, or 0 to leave the sensor registration-only. */
typedef int (*hsm_metric_source_factory_ex_fn)(
    void* factory_user_data,
    const char* sensor_path,
    hsm_metric_source_t* out_source);

/* Install a typed factory. It replaces whichever factory is installed (the two setters share one
   slot), and NULL restores the no-op default. */
hsm_result_t hsm_collector_set_metric_source_factory_ex(
    hsm_collector_t* collector,
    hsm_metric_source_factory_ex_fn factory,
    void* factory_user_data);

hsm_result_t hsm_collector_create_enum_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    const char* description,
    const hsm_enum_option_t* enum_options,
    size_t enum_option_count,
    hsm_sensor_t** out_sensor);

/* Default-alert suppression flags (mirrors the managed [Flags] DefaultAlertsOptions). The SERVER
   auto-attaches a default TTL inactivity alert and a default status-change notification to every new
   sensor; the collector only forwards these flags so the server registers those defaults disabled.
   Combine with bitwise OR. */
typedef enum hsm_default_alerts_options_t HSM_ENUM_INT32
{
    HSM_DEFAULT_ALERTS_NONE = 0,
    HSM_DEFAULT_ALERTS_DISABLE_TTL = 1,
    HSM_DEFAULT_ALERTS_DISABLE_STATUS_CHANGE = 2,
} hsm_default_alerts_options_t;

/* Full SensorOptions registration surface (#1098 §6). Every nullable field uses a sentinel for
   "emit null / take the managed default": ttl_ms/keep_history_ms/self_destroy_ms = 0 => null;
   unit/display_unit/statistics < 0 => null; the tri-state bools is_singleton/aggregate_data/
   enable_grafana use -1 => null, 0 => false, 1 => true. is_computer_sensor anchors the path at the
   computer node AND forces IsSingletonSensor=true on the wire (managed `singleton | computer`).
   sensor_location (0 = Module, 1 = Product) selects a non-computer sensor's path anchor. */
typedef struct hsm_sensor_options_t
{
    int64_t ttl_ms;
    int32_t unit;
    const char* description; /* NULL => instant default "" */
    int64_t keep_history_ms;
    int64_t self_destroy_ms;
    int32_t display_unit;
    int32_t statistics; /* StatisticsOptions flags: EMA = 1 */
    int32_t is_singleton;
    int32_t aggregate_data;
    int32_t enable_grafana;
    bool is_computer_sensor;
    int32_t sensor_location;
    /* DefaultAlertsOptions bitmask (hsm_default_alerts_options_t flags); 0 => None. */
    int64_t default_alert_options;
} hsm_sensor_options_t;

/* Returns an options value pre-filled with the managed defaults (every nullable field at its
   "emit null / take default" sentinel: unit/display_unit/statistics = -1, the tri-states = -1,
   numerics = 0, description = NULL, is_computer_sensor = false, sensor_location = Module). ALWAYS
   start from this rather than zero-initializing — a `{0}` would wrongly set the tri-state bools to
   false instead of null. Override the fields you care about, then pass to create_sensor_with_options. */
hsm_sensor_options_t hsm_sensor_options_default(void);

/* Generic instant-sensor create with the full options surface. `type` is any instant kind
   (bool/int/double/string/enum/timespan/version). The recorded registration reflects every option. */
hsm_result_t hsm_collector_create_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    hsm_sensor_type_t type,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor);

/* Enum sensor carrying BOTH its option set and the full SensorOptions surface (0.9.0) — the managed
   `CreateEnumSensor(path, new EnumSensorOptions { EnumOptions, AggregateData, TTL, ... })`, e.g. the
   ServiceStatusPrototype shape (EnumOptions + AggregateData = true + an alert attached afterwards).
   hsm_collector_create_enum_sensor_with_options takes only a description; this one takes `options`
   (start from hsm_sensor_options_default(); its `description` is the sensor description). Like every
   enum registration it emits DisplayUnit:null unless options->display_unit is set. NOTE: unlike the
   managed EnumSensorOptions constructor, nothing defaults aggregate_data to true here — the default
   options emit AggregateData:null, so a state sensor must set aggregate_data = 1 explicitly (the
   options struct is shared by every sensor kind; its sentinel means "null" for all of them).
   `options` must not be NULL; `enum_options` may be NULL only when enum_option_count is 0. The
   option strings are borrowed for the call and copied. */
hsm_result_t hsm_collector_create_enum_sensor_with_sensor_options(
    hsm_collector_t* collector,
    const char* path,
    const hsm_sensor_options_t* options,
    const hsm_enum_option_t* enum_options,
    size_t enum_option_count,
    hsm_sensor_t** out_sensor);

/* The recorded registrations (one per sensor per Start, plus runtime creates). The text behind a
   returned pointer stays valid until the collector is destroyed — also when an alert attach while
   running (0.9.1) replaces that entry. Exception (0.10.0): when hsm_sensor_set_description
   replaces an entry, its previous text is kept only until 256 later description changes, so copy
   text read around description changes promptly. */
size_t hsm_collector_registration_count(const hsm_collector_t* collector);
hsm_result_t hsm_collector_get_registration_json(
    const hsm_collector_t* collector,
    size_t index,
    const char** out_json);

/* ---- The module's log folder (#2118, since 0.19.0) ------------------------------------------
   Names the folder this module (the `module` option) writes its logs to, so the HSM server can read
   them. The server keeps it per product (the access key's), host (the `computer_name` option; a
   collector without one names no host, and the server then reads the folder on every host of the
   product) and module. `folder` is an absolute folder of the host, sent as given (copied).
   - HSM_RESULT_INVALID_ARGUMENT: NULL collector, NULL or whitespace-only folder.
   - HSM_RESULT_INVALID_STATE: the collector has no module (empty or whitespace-only), or is disposed.
   Every refusal is logged through the error channel (the logger and ".module/Collector errors", which
   takes no values while the collector is stopped) and keeps the folder reported before. The last folder accepted is the one sent. Every Start sends it; a
   call while the collector is starting goes with that Start, one while it is running is sent at once, one
   while it is stopped is sent by the next Start. On the wire it is a LogFolder command (/api/sensors/commands, or the
   session's `commands` frame), always in a request of its own, sent on a thread of its own: a server
   that does not take it costs the report and nothing else. A refusal is final and logged as an error:
   a 4xx (a server that predates the command answers 400), or the server's text for the module's node
   in the body of a 200. No answer or a 5xx is retried after 15 s, then twice as long each time, up to 30 min, and logged once per status;
   only the latest folder waits. Stop does not wait for a retry. Callable from any thread,
   concurrently with Start and Stop; never throws across the boundary. */
hsm_result_t hsm_collector_report_log_folder(hsm_collector_t* collector, const char* folder);

/* hsm_collector_report_log_folder for a host and module other than the options' (since 0.21.0): a
   program whose sensors are under one node and whose logs are known to the server under another name
   (the HSM agents: their own logs are the module "agent" of the host they run on, whatever their
   `module` and `computer_name` options say). NULL: the option's value; a computer_name of "" names no
   host. Everything else is hsm_collector_report_log_folder's: the collector keeps one report, so the last call of
   either wins, and the sensors stay where they are.
   - HSM_RESULT_INVALID_ARGUMENT: as hsm_collector_report_log_folder, or a module that is whitespace-only.
   - HSM_RESULT_INVALID_STATE: a NULL module in a collector without one, or a disposed collector. */
hsm_result_t hsm_collector_report_log_folder_for(
    hsm_collector_t* collector,
    const char* computer_name,
    const char* module,
    const char* folder);

/* A kind of logs the module declares in its folder (#2118, since 0.19.0): the shape of a kind of a
   product type's tree on the server, with its parsing inline. All strings are UTF-8, read during the
   call only (copied); the caller keeps ownership.
   - name: required (not NULL, not whitespace-only); the value of the field `kind` of its lines.
   - mask: required (not NULL, not whitespace-only); the files it reads, relative to the folder.
   - start_pattern: optional, NULL for none; the regular expression a record starts with.
   - vrl: optional, NULL for none; VRL run on the kind's lines.
   Nothing is normalized: "" is sent as "", NULL as null. The server checks the rest (characters,
   lengths, the caps) and refuses a bad kind alone. Elements of an array: no struct_size. */
typedef struct hsm_log_kind_t
{
    const char* name;
    const char* mask;
    const char* start_pattern;
    const char* vrl;
} hsm_log_kind_t;

/* hsm_collector_report_log_folder with the kinds the module declares (#2118, since 0.19.0): the
   module's whole declaration, sent in the same LogFolder command as the folder ("Kinds", in the
   order of the array) and replacing the one reported before. `kinds` may be NULL only when
   kind_count is 0; a kind_count of 0 declares none, exactly as hsm_collector_report_log_folder (which
   also declares none): the command then has no "Kinds" member. The last call accepted wins, folder
   and kinds together, so a call without kinds takes back the kinds declared before; every Start and
   every retry sends the kinds kept with the folder. The kinds are copied during the call; the
   collector keeps the last declaration only, so its memory is that of one declaration however often
   it is called.
   - HSM_RESULT_INVALID_ARGUMENT: as hsm_collector_report_log_folder, or `kinds` NULL with a
     kind_count above 0, or a kind whose name or mask is NULL or whitespace-only.
   - HSM_RESULT_INVALID_STATE: as hsm_collector_report_log_folder.
   A refusal is logged through the error channel and keeps the folder and kinds reported before. The
   server's answer refusing some kinds (the folder taken) is logged as an error and not retried. The
   wire is byte-identical to the managed collector's ReportLogFolder(folder, kinds). Callable from any
   thread; never throws across the boundary. */
hsm_result_t hsm_collector_report_log_folder_with_kinds(
    hsm_collector_t* collector,
    const char* folder,
    const hsm_log_kind_t* kinds,
    size_t kind_count);

/* The recorded log folder reports, in the canonical text of the conformance corpus
   ({"Command":"LogFolder","Path":..,"ComputerName":..|null,"Module":..,"Folder":..}, then
   ,"Kinds":[{"Name":..,"Mask":..,"StartPattern":..|null,"Vrl":..|null},..] when it declares kinds): one per Start
   with a folder and one per call accepted while starting or running, recorded when the report is due
   to be sent (on any transport). The count is of every report recorded; the collector keeps the text
   of the last two only, so the memory stays bounded however often it reports or starts: an older
   index is HSM_RESULT_NOT_FOUND. The text behind a returned pointer is the calling thread's own copy,
   which no other thread and no report changes: it stays valid until the same thread has been given two
   more texts by this function (of any collector), so a thread can hold both reports at once, and at
   most until that thread ends; copy it to keep it longer or to hand it to another thread. */
size_t hsm_collector_log_folder_report_count(const hsm_collector_t* collector);
hsm_result_t hsm_collector_get_log_folder_report_json(
    const hsm_collector_t* collector,
    size_t index,
    const char** out_json);

/* ---- Alert builders ------------------------------------------------------------------------
   Lifetime: an alert handle is owned by the collector and freed when the collector is destroyed
   (no separate release). Build conditions/actions, then attach to a sensor with
   hsm_sensor_attach_alert — attaching rebuilds the sensor's registration payload. Before Start, the
   rebuilt payload is what Start registers. While the collector runs (0.9.1), attaching also works:
   a sensor created at runtime is registered on the server by the worker's next dispatch cycle (the
   managed command-queue cadence), so alerts attached right after its create call ride that one
   registration; an alert attached after it went out re-registers the sensor. Either way the
   recorded registration for the run (hsm_collector_get_registration_json) is replaced in place, so
   it carries the alerts. A NULL handle argument returns INVALID_ARGUMENT; the builder setters never
   throw across the boundary. */
hsm_result_t hsm_collector_create_alert(
    hsm_collector_t* collector,
    hsm_alert_kind_t kind,
    hsm_alert_t** out_alert);

/* Append one condition with an explicit AND/OR combination. The managed fluent DSL always stamps
   And on every condition; an Or combination only arises through the lower-level template builder
   (which the conformance harness exercises), so this ABI honors an arbitrary per-condition value to
   match the DTO contract. target_value is the Const comparand as text (the managed DSL calls
   value.ToString()); it is ignored — and may be NULL — when target_type is LAST_VALUE. */
hsm_result_t hsm_alert_add_condition(
    hsm_alert_t* alert,
    hsm_alert_combination_t combination,
    hsm_alert_property_t property,
    hsm_alert_operation_t operation,
    hsm_alert_target_type_t target_type,
    const char* target_value);

/* Actions (AlertAction<T>). set_notification mirrors ThenSendNotification; set_scheduled_notification
   mirrors ThenSendScheduledNotification (time is unix-ms, serialized as ISO-8601-Z). set_icon maps a
   built-in AlertIcon to its emoji; set_icon_raw takes an arbitrary UTF-8 string. set_sensor_error
   raises the alert Status to Error. set_confirmation_period stores AndConfirmationPeriod (ms, encoded
   as ticks). set_disabled marks the alert IsDisabled (BuildAndDisable). For a TTL alert,
   set_inactivity_period sets the inactivity window (ms) that feeds TTLs/TtlAlerts. */
hsm_result_t hsm_alert_set_notification(
    hsm_alert_t* alert,
    const char* notification_template,
    hsm_alert_destination_mode_t destination);
hsm_result_t hsm_alert_set_scheduled_notification(
    hsm_alert_t* alert,
    const char* notification_template,
    int64_t time_unix_ms,
    hsm_alert_repeat_mode_t repeat_mode,
    bool instant_send,
    hsm_alert_destination_mode_t destination);
hsm_result_t hsm_alert_set_icon(hsm_alert_t* alert, hsm_alert_icon_t icon);
hsm_result_t hsm_alert_set_icon_raw(hsm_alert_t* alert, const char* utf8_icon);
hsm_result_t hsm_alert_set_sensor_error(hsm_alert_t* alert);
hsm_result_t hsm_alert_set_confirmation_period(hsm_alert_t* alert, int64_t period_ms);
hsm_result_t hsm_alert_set_disabled(hsm_alert_t* alert, bool disabled);
hsm_result_t hsm_alert_set_inactivity_period(hsm_alert_t* alert, int64_t period_ms);

/* Attach a built alert to a sensor and rebuild its registration payload. */
hsm_result_t hsm_sensor_attach_alert(hsm_sensor_t* sensor, hsm_alert_t* alert);

/* Replace a sensor's registration description and rebuild its payload. NULL sets it to null, which
   the server reads as "unchanged" — so NULL clears only a registration not yet sent; to clear a
   description the server already has, pass "". Rebuilds the payload
   (0.10.0) with the same re-emission rules as hsm_sensor_attach_alert: before Start the new text is what
   Start registers; while the collector runs the run's recorded registration is replaced in place
   and, on the HTTP transport, the sensor is re-registered at the worker's next cycle. For a host
   whose description carries live facts (the Linux probe's Docker memory limit). */
hsm_result_t hsm_sensor_set_description(hsm_sensor_t* sensor, const char* description);

/* Paths this sensor was registered under before a layout change (0.13.0, sensor move #1724): each a
   FULL path relative to the product as the server tree shows it (e.g. "demo-server/System/CPU") —
   no computer/module prefix is added. A server that supports sensor move moves the sensor found at
   such a path to this sensor's path on registration, keeping its history, settings and alerts
   (merging into a sensor of the same type already there; the first listed path wins). Repeating it
   on every registration is safe; older servers ignore the member. NULL and whitespace-only entries
   are skipped; count 0 (previous_paths may then be NULL) removes them. The strings are copied.
   Re-emission rules as hsm_sensor_set_description: before Start the paths ride the Start
   registration; while running the sensor is re-registered. */
hsm_result_t hsm_sensor_set_previous_paths(hsm_sensor_t* sensor, const char* const* previous_paths, size_t count);

hsm_result_t hsm_collector_create_last_value_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int32_t default_value,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_last_value_bool_sensor(
    hsm_collector_t* collector,
    const char* path,
    bool default_value,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_last_value_double_sensor(
    hsm_collector_t* collector,
    const char* path,
    double default_value,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_last_value_string_sensor(
    hsm_collector_t* collector,
    const char* path,
    const char* default_value,
    hsm_sensor_t** out_sensor);

/* Bar sensors aggregate values into [open, close) windows aligned to bar_period_ms in unix-ms
   space. A bar is published when a value arrives past the current close time (roll-on-add) and
   when the collector stops with a non-empty bar (flush-on-stop). post_period_ms mirrors the C#
   option but periodic partial posting is outside the conformance contract and not implemented. */
hsm_result_t hsm_collector_create_int_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_double_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    hsm_sensor_t** out_sensor);

/* Bar create carrying the full SensorOptions registration surface (TTL/unit/description/keep-history/
   self-destroy/statistics/singleton/aggregate/grafana/computer/location/DefaultAlertsOptions). Bars
   always emit DisplayUnit:null unless `display_unit` is set; a default-initialized options struct
   (hsm_sensor_options_default) reproduces the plain create_*_bar_sensor registration byte-for-byte. */
hsm_result_t hsm_collector_create_int_bar_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_double_bar_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t bar_period_ms,
    int64_t post_period_ms,
    int32_t precision,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor);

/* Periodic sensors (rate / function): the FIRST post fires immediately on collector Start,
   then every post_period_ms. Rate = accumulated sum / measured elapsed seconds since the
   previous post (fallback: the configured period for the first sample); the sum resets on
   every post; status/comment are sticky from the last accepted increment. Stop does NOT
   flush the pending rate sum or trigger an extra function post. */
hsm_result_t hsm_collector_create_rate_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor);
/* Rate sensor with the full registration surface (mirrors RateSensorOptions). Like
   hsm_collector_create_rate_sensor, but `options` carries TTL/unit/display_unit/keep_history/
   self_destroy/statistics/aggregate/grafana/singleton/location. Start from
   hsm_sensor_options_default(); for each field left at its sentinel the rate defaults apply:
   OriginalUnit = ValueInSecond (3000) and DisplayUnit = 0 are ALWAYS emitted (never null), and
   Description stays null unless set. `options` must not be NULL. */
hsm_result_t hsm_collector_create_rate_sensor_with_options(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    const hsm_sensor_options_t* options,
    hsm_sensor_t** out_sensor);
hsm_result_t hsm_collector_create_function_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_int_function_t function,
    void* user_data,
    hsm_sensor_t** out_sensor);
/* Values-function: AddValue buffers into a sliding window (oldest evicted past
   max_cache_size); every post passes a snapshot of the window to the callback — the buffer
   is NOT drained. Values may be buffered before Start. */
hsm_result_t hsm_collector_create_values_function_int_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    int32_t max_cache_size,
    hsm_int_values_function_t function,
    void* user_data,
    hsm_sensor_t** out_sensor);
/* File sensor (string-content path only; disk reads are not part of the portable contract). */
hsm_result_t hsm_collector_create_file_sensor(
    hsm_collector_t* collector,
    const char* path,
    const char* default_file_name,
    const char* extension,
    hsm_sensor_t** out_sensor);

void hsm_sensor_release(hsm_sensor_t* sensor);

hsm_result_t hsm_sensor_add_int(
    hsm_sensor_t* sensor,
    int32_t value,
    hsm_sensor_status_t status,
    const char* comment);
hsm_result_t hsm_sensor_add_bool(
    hsm_sensor_t* sensor,
    bool value,
    hsm_sensor_status_t status,
    const char* comment);
hsm_result_t hsm_sensor_add_double(
    hsm_sensor_t* sensor,
    double value,
    hsm_sensor_status_t status,
    const char* comment);
hsm_result_t hsm_sensor_add_string(
    hsm_sensor_t* sensor,
    const char* value,
    hsm_sensor_status_t status,
    const char* comment);
hsm_result_t hsm_sensor_add_enum(
    hsm_sensor_t* sensor,
    int32_t value,
    hsm_sensor_status_t status,
    const char* comment);
/* TimeSpan value = 100-ns ticks. Version value = components; pass -1 for an absent build/revision
   (Version.ToString() drops trailing absent components, so major.minor is the minimum). A NULL
   string is never produced — these always serialize a value. */
hsm_result_t hsm_sensor_add_timespan(
    hsm_sensor_t* sensor,
    int64_t ticks,
    hsm_sensor_status_t status,
    const char* comment);
hsm_result_t hsm_sensor_add_version(
    hsm_sensor_t* sensor,
    int32_t major,
    int32_t minor,
    int32_t build,
    int32_t revision,
    hsm_sensor_status_t status,
    const char* comment);

/* Rate increment: a non-finite value or an invalid status is silently dropped (the call
   returns HSM_RESULT_OK and neither the sum nor the sticky status/comment change). */
hsm_result_t hsm_sensor_add_rate(
    hsm_sensor_t* sensor,
    double value,
    hsm_sensor_status_t status,
    const char* comment);

/* Values-function buffer append (works before Start as well). */
hsm_result_t hsm_sensor_add_function_int(hsm_sensor_t* sensor, int32_t value);

/* File content publish: NULL content is silently ignored (returns HSM_RESULT_OK). On every
   transport the value travels with the other values: in a /list batch over HTTP, in a `list` frame
   on the collector session (since #1660 step 2b; before, the session refused it with
   HSM_RESULT_INVALID_STATE). Since 0.16.0 (ADR-0022 point 20, #1887): on the session, a content
   larger than a quarter of the frame limit of the session it is sent on (1 MiB at the default 4 MiB),
   decided when the value queue is about to send it, is sent on the file connection as a large file
   value that is not secure, when the server has file connections, the sensor's registration was
   acknowledged and the collector is built with large files; it is then stored as a large value of the
   same File sensor (no preview; its time is the time the server accepted it). Otherwise, as before:
   a file whose value does not fit a session frame is dropped, logged and counted in Queue overflow,
   like any value larger than a frame. A value past the 64 MiB of routed sends that may wait in
   memory goes that way too. A routed send that is refused for good or cut by a stop after its upload
   began is dropped, logged and counted the same way; one a stop finds not begun goes back to the value
   queue. The call returns as it always did. */
hsm_result_t hsm_sensor_add_file(
    hsm_sensor_t* sensor,
    const char* utf8_content,
    hsm_sensor_status_t status,
    const char* comment);

/* File publish from a filesystem path (host-I/O convenience mirroring managed FileSensor.SendFile):
   reads the file, derives Name (file stem) and Extension from the path — overriding the sensor's
   creation-time defaults — and publishes it with the given status/comment. Content is treated as
   UTF-8 text, like hsm_sensor_add_file. Returns HSM_RESULT_NOT_FOUND if the file cannot be opened or
   is truncated mid-read, HSM_RESULT_LIMIT_EXCEEDED if it exceeds 10 MiB (the managed
   FileSensorOptions.MaxFileSizeBytes default), HSM_RESULT_INVALID_ARGUMENT for a NULL sensor/path or
   an invalid status (the send fails, matching managed SendFile — NOT a silent no-op), and
   HSM_RESULT_INVALID_STATE if the collector cannot accept data (not started / stopped) — checked
   BEFORE the file is read, so a no-op never performs the disk read. On the session transport the
   file travels as hsm_sensor_add_file says. */
hsm_result_t hsm_sensor_add_file_from_path(
    hsm_sensor_t* sensor,
    const char* file_path,
    hsm_sensor_status_t status,
    const char* comment);

/* Bar accumulation. A non-finite double value (NaN/Infinity) and an inconsistent partial
   (count < 1 or mean/first/last outside [min, max] — strict for int bars, FP-tolerant for
   double bars) are silently skipped: the call returns HSM_RESULT_OK and the bar is unchanged. */
hsm_result_t hsm_sensor_add_bar_int(hsm_sensor_t* sensor, int32_t value);
hsm_result_t hsm_sensor_add_bar_double(hsm_sensor_t* sensor, double value);
hsm_result_t hsm_sensor_add_bar_int_partial(
    hsm_sensor_t* sensor,
    int32_t min,
    int32_t max,
    int32_t mean,
    int32_t first,
    int32_t last,
    int32_t count);
hsm_result_t hsm_sensor_add_bar_double_partial(
    hsm_sensor_t* sensor,
    double min,
    double max,
    double mean,
    double first,
    double last,
    int32_t count);

/* Test/failure injection: the next `count` send attempts fail before recording anything;
   the queue re-enqueues the batch at the tail and retries on a later dispatch cycle. */
void hsm_collector_set_send_fail_next(hsm_collector_t* collector, int32_t count);

/* Test/failure injection: while enabled, every send attempt blocks until the stop path cancels
   in-flight sends (models a dead/black-holed transport). A cancelled hung send counts as a
   failed send, so the bounded stop drain drops the pending data instead of waiting it out —
   collector shutdown must never block the host's restart. */
void hsm_collector_set_send_hang(hsm_collector_t* collector, bool hang);

/* Server-directive channel (#1198). Extra headers are injected into every sensor-data HTTP
   POST. The agent uses this to send X-Agent-Version so the server can emit directives
   conditionally. Multiple calls append multiple headers. Call before Start(). */
hsm_result_t hsm_collector_set_extra_request_header(
    hsm_collector_t* collector,
    const char* name,
    const char* value);

/* Override the ".module/Collector version" value (#1189 follow-up). By default that sensor reports
   the compile-time HSM_COLLECTOR_VERSION_* library version; a host that embeds the collector (e.g.
   the agent) can set its own build version here so the reported collector version tracks each
   deploy. Call before AddAllModuleSensors / Start. Empty or unset keeps the library default. */
hsm_result_t hsm_collector_set_collector_version_override(
    hsm_collector_t* collector,
    const char* version);

/* Server-directive callback. Over HTTP: called on the worker thread for every X-Hsm-Directive
   header in a successful data-POST response. On the collector session
   (hsm_collector_use_session_transport): called on the session thread for every directive the
   server pushes ({"op":"directive"}, #1660 step 5), in the order they arrive, never while the
   collector holds a lock of its own and not once Stop has begun; the server pushes the whole set
   when the session opens, a directive when it changes, and the whole set again every 5 minutes.
   Either way `verb` is the directive name (e.g. "update-available"); `payload` is the
   colon-separated argument (e.g. "0.5.2") or an empty string when absent. The server sends
   directives only to a client that states X-Agent-Version (hsm_collector_set_extra_request_header).
   `user_data` must outlive the collector. NULL callback clears the handler. Set before Start. */
typedef void (*hsm_server_directive_callback_t)(
    const char* verb,
    const char* payload,
    void* user_data);

hsm_result_t hsm_collector_set_server_directive_handler(
    hsm_collector_t* collector,
    hsm_server_directive_callback_t callback,
    void* user_data);

/* One GET on this collector's server (#2040, since 0.20.0): how a host fetches what a directive
   names (e.g. the agents' host log configuration) over the collector's own server address, TLS
   settings (peer and host verification unless allow_untrusted_server_certificate) and request
   timeout, with its access key ("Key"), "ClientName" and the extra request headers. `path` is
   appended to the server root ("<scheme>://<host>[:<port>]"): it starts with '/', is at most 2048
   printable ASCII characters without spaces, and its query may carry arguments. No redirect is
   followed. The body is refused past `max_body_bytes` (> 0): HSM_RESULT_LIMIT_EXCEEDED.
   `should_cancel` (NULL: none) is polled during the transfer, about once a second; true ends it
   (HSM_RESULT_INTERNAL_ERROR, like any failed transfer: no answer, connection or TLS refused,
   timeout; hsm_collector_last_error says which). When an answer came, `on_response` is called once,
   on the calling thread, with its HTTP status (any) and body (valid for the call only), and the
   result is HSM_RESULT_OK. Blocks the calling thread for up to the request timeout: never call it
   from a collector callback (the directive handler, the logger). Callable in any state but
   Disposed (HSM_RESULT_INVALID_STATE), and HSM_RESULT_INVALID_STATE in a build without
   HSM_COLLECTOR_HTTP. Nothing is logged: the host reports the outcome. */
typedef void (*hsm_server_get_response_callback_t)(
    int32_t status,
    const char* body,
    size_t body_length,
    void* user_data);

typedef bool (*hsm_server_get_cancel_callback_t)(void* user_data);

hsm_result_t hsm_collector_server_get(
    hsm_collector_t* collector,
    const char* path,
    size_t max_body_bytes,
    hsm_server_get_response_callback_t on_response,
    hsm_server_get_cancel_callback_t should_cancel,
    void* user_data);

size_t hsm_collector_sent_count(const hsm_collector_t* collector);
hsm_result_t hsm_collector_get_sent_json(const hsm_collector_t* collector, size_t index, const char** out_json);

/* The message of the last failed call on this collector, or "" when the last call succeeded.

   THREAD CONTRACT (#1444): the returned pointer belongs to the CALLING THREAD, not to the
   collector. Its contents are refreshed on every call and remain valid until the same thread calls
   this function again; a different thread's call never disturbs it. The buffer is one per THREAD
   and shared by every collector handle, so a call for another collector on the same thread also
   overwrites it. Copy the text if you need it to outlive your next call. The pointer is never
   NULL, and a NULL handle returns a static literal.
   Reading the message from one thread while another fails an operation is therefore safe — which
   it was NOT before 0.8.2, when this returned an interior pointer the collector's own worker
   threads could reallocate under the reader. */
const char* hsm_collector_last_error(const hsm_collector_t* collector);

/* Enable per-process CPU-usage sensors (Windows only, #1179). Starts a background thread that
   samples all processes at intervals of `period_ms` milliseconds, filters to the `count` busiest
   above `min_percent`% of total machine CPU, and posts a Double sensor for each at path
   "Top CPU processes/<exe-name>". Call BEFORE Start().
   The number of distinct per-process sensors is capped (max(count * 8, 64)) so a host that churns
   through many distinctly named processes cannot grow the sensor namespace without bound or exhaust
   the global MaxSensors cap; once the cap is reached, newly seen process names are skipped.
   Returns HSM_RESULT_INVALID_ARGUMENT if count <= 0 or period_ms <= 0.
   Returns HSM_RESULT_INVALID_STATE if already started or not on Windows. */
hsm_result_t hsm_collector_enable_top_cpu_sensors(
    hsm_collector_t* collector,
    int32_t count,
    double min_percent,
    int32_t period_ms);

/* Enable per-interface network speed sensors (Windows only, #1189). Starts a background thread that
   samples GetIfTable2 cumulative octet counters at intervals of `period_ms` milliseconds, computes
   MB/sec deltas for every active (Up, non-loopback) interface, and posts DoubleBar sensors at
   "Network/<interface-name>/{Received,Sent} MB/sec". Call BEFORE Start().
   Returns HSM_RESULT_INVALID_ARGUMENT if period_ms <= 0.
   Returns HSM_RESULT_INVALID_STATE if already started or not on Windows. */
hsm_result_t hsm_collector_enable_network_interface_speed_sensors(
    hsm_collector_t* collector,
    int32_t period_ms);

/* Enable the TCP connection failure rate sensor (Windows only). Starts a background thread that every
   `period_ms` milliseconds reads the cumulative failed-connection-attempt counter
   (MIB_TCPSTATS.dwAttemptFails, IPv4+IPv6) and pushes the per-interval delta into a Rate sensor at
   ".computer/Network/Connection failures rate" (OriginalUnit ValueInSecond, DisplayUnit per-minute).
   The rate sensor is created synchronously at Start, so it is registered the moment Start returns.
   Call BEFORE Start().
   Asked for more than once (0.13.1, #1752): THE FIRST PERIOD STAYS, for the life of the collector
   (across Stop and a later Start too). A repeated call with the same period changes nothing and
   reports nothing. A repeated call with another period does not apply it and reports that once
   through the collector's logger (hsm_collector_set_logger). Only there: the call comes while
   the collector is stopped, when ".module/Collector errors" takes no values. The call
   itself still returns HSM_RESULT_OK, as a repeated call always has. This is the rule of the
   managed IWindowsCollection.AddNetworkConnectionFailuresRate. Before 0.13.1 the last period
   given before Start was the one used.
   A tick on which the TCP statistics of neither IPv4 nor IPv6 can be read is reported through the
   collector's error channel (the logger and ".module/Collector errors"), deduplicated (once per exception_deduplicator_window_ms however long it
   lasts), because the sensor goes on posting 0 meanwhile; one unreadable family is not reported.
   Returns HSM_RESULT_INVALID_ARGUMENT if period_ms <= 0 (on a repeated call too).
   Returns HSM_RESULT_INVALID_STATE if already started or not on Windows. */
hsm_result_t hsm_collector_enable_tcp_connection_failure_rate_sensor(
    hsm_collector_t* collector,
    int32_t period_ms);

/* Enable live monitoring of a Windows service's status (Windows only; mirrors the managed
   WindowsServiceStatusSensor). Registers the ".module/Service status" enum sensor and starts a
   background thread that every `scan_period_ms` milliseconds queries the named service via the SCM
   (Win32 OpenService/QueryServiceStatus) and posts its ServiceControllerStatus (Stopped=1..Paused=7)
   to the sensor ON CHANGE. A missing/unqueryable service posts -1 with Error ("Service not found!")
   and then backs off for an hour. `service_name` is the service NAME (case-insensitive), not the
   display name; it drives the query only and is not part of the registration. Call BEFORE Start().
   Returns HSM_RESULT_INVALID_ARGUMENT if service_name is NULL/empty or scan_period_ms <= 0.
   Returns HSM_RESULT_INVALID_STATE if already started or not on Windows. */
hsm_result_t hsm_collector_enable_service_status_monitoring(
    hsm_collector_t* collector,
    const char* service_name,
    int32_t scan_period_ms);

/* ---- Table sensors (since 0.15.0, #1848, ADR-0021) ------------------------------------------
   A table sensor holds rows of a fixed schema: the time first (implicit, named "time"), then value
   columns of 64-bit integers or doubles, every value column nullable. Rows are added from any thread;
   the collector keeps them in memory and once per table tick (10 s by default) packs the rows of all
   its table sensors into one block of the table block format and hands it to delivery, one block in
   flight at a time, in sequence order.

   The functions exist in every build. Whether a sensor can send is decided when it is created and
   again at every Start: a sensor that cannot is in state UNAVAILABLE with the reason in
   hsm_table_sensor_state_reason, and its rows are dropped and counted. The reasons: the library was
   built without table support (HSM_COLLECTOR_TABLES=OFF) or without the network transport
   (HSM_COLLECTOR_HTTP=OFF); the collector does not use the session transport
   (hsm_collector_use_session_transport); the libcurl of the process cannot carry a WebSocket. Since
   0.15.1 a collector on the session delivers its blocks over the session's table connection (in
   0.15.0 every table sensor of a real host was UNAVAILABLE).

   Every dropped row is counted on its sensor (rows_dropped) and, while the collector runs, reported
   once per tick through the error channel (".module/Collector errors" and the logger) and the
   ".module/Collector queue stats/Queue overflow" sensor. The add calls never set the collector's
   last-error string: a refusal costs two counters.

   Every struct below starts with struct_size: the caller sets it to sizeof as it knows the struct,
   and the library never reads or writes past it. Strings are borrowed for the call and copied. */
typedef struct hsm_table_sensor_t hsm_table_sensor_t;

/* The type of a value column; the numbers are those of the block format. */
typedef enum hsm_table_column_type_t HSM_ENUM_INT32
{
    HSM_TABLE_COLUMN_INT64 = 2,
    HSM_TABLE_COLUMN_DOUBLE = 3
} hsm_table_column_type_t;

/* A value column: a name (UTF-8, 1..255 bytes, no control character, unique, not "time") and a type. */
typedef struct hsm_table_column_t
{
    const char* name;
    hsm_table_column_type_t type;
} hsm_table_column_t;

/* One cell: the column's type says which member is read. A double travels bit for bit (NaN, the
   infinities, -0.0). A cell without a value is marked in the `nulls` bit map of the add call. */
typedef union hsm_table_cell_t {
    int64_t i64;
    double f64;
} hsm_table_cell_t;

typedef struct hsm_table_sensor_options_t
{
    size_t struct_size;
    const char* description; /* NULL => "" */
    int64_t keep_history_ms; /* 0 => the server's default */
    int32_t sensor_location; /* 0 = Module (ComputerName/Module/path), 1 = Product (path at the root) */
} hsm_table_sensor_options_t;

/* struct_size set, description NULL, keep_history_ms 0, sensor_location Module. */
hsm_table_sensor_options_t hsm_table_sensor_options_default(void);

/* Collector-wide table settings. 0 in a field takes the default in [brackets]. */
typedef struct hsm_table_options_t
{
    size_t struct_size;
    int32_t tick_period_ms;    /* [10000], at least 1000 */
    int64_t max_buffer_bytes;  /* [64 MiB] rows waiting for the tick, 8 bytes per column per row, time included */
    int64_t max_backlog_bytes; /* [64 MiB] packed blocks waiting for delivery */
} hsm_table_options_t;

/* Sets the table settings. Call before the first table sensor is created: afterwards
   HSM_RESULT_INVALID_STATE. HSM_RESULT_INVALID_ARGUMENT for a NULL argument, a struct_size of 0, a
   tick period below 1000 ms, or a negative value. */
hsm_result_t hsm_collector_set_table_options(hsm_collector_t* collector, const hsm_table_options_t* options);

/* Creates a table sensor, or returns a new handle to the one created before under the same path with
   the same columns. The path is the server's normalized form: the location prefix as for every sensor,
   then no empty segments and no white space around a segment. `options` may be NULL (the defaults).
   HSM_RESULT_INVALID_ARGUMENT, with the reason in hsm_collector_last_error, for a mistake of the call:
   a NULL path or out, no column, a column named "time", an invalid or duplicate column name, an
   unknown column type, a path with no segment, with a backslash or a tab, or longer than 1,024 UTF-8
   bytes in its normalized form, a path created before with other columns, a struct_size of 0, a
   sensor_location other than 0 or 1, a negative keep_history_ms. HSM_RESULT_INVALID_STATE once the
   collector is disposed. It never fails because the collector cannot send tables: that sensor is
   UNAVAILABLE. Release the handle with hsm_table_sensor_release. */
hsm_result_t hsm_collector_create_table_sensor(hsm_collector_t* collector, const char* path, const hsm_table_column_t* columns, size_t column_count, const hsm_table_sensor_options_t* options, hsm_table_sensor_t** out_sensor);

/* Frees the handle. The sensor stays in the collector (its buffered rows still go out). Safe before
   or after the collector is destroyed; NULL is ignored. */
void hsm_table_sensor_release(hsm_table_sensor_t* sensor);

/* Adds one row. `time_unix_ns` is the row's time in nanoseconds since 1970-01-01 UTC, kept to 100 ns
   (rounded down). `cells` holds one cell per value column, in column order; `nulls` is NULL (every
   cell has a value) or a bit map in which bit c (byte c / 8, bit c % 8) marks column c as without a
   value. Rows keep the order given; times may repeat and go backwards. Any thread.
   HSM_RESULT_OK: taken. HSM_RESULT_INVALID_ARGUMENT: a wrong shape (NULL sensor, a cell count other
   than the column count, NULL cells); nothing is counted. Every other refusal drops the row and counts
   it: HSM_RESULT_INVALID_STATE (the collector is not running or is destroyed, or the sensor is
   REFUSED or UNAVAILABLE), HSM_RESULT_LIMIT_EXCEEDED (max_buffer_bytes is reached, or the buffer
   could not grow). */
hsm_result_t hsm_table_sensor_add_row(hsm_table_sensor_t* sensor, int64_t time_unix_ns, const hsm_table_cell_t* cells, size_t cell_count, const uint8_t* nulls);

/* Adds `row_count` rows at once, all or nothing. `cells` is row-major (row_count x column count);
   `nulls` is NULL or a bit map in which bit r * column count + c marks row r, column c. The result
   codes are those of hsm_table_sensor_add_row. `out_rows_taken` (may be NULL) receives row_count or 0.
   A row_count of 0 takes nothing and returns HSM_RESULT_OK. A row_count no array can have (its rows
   would take more than INT64_MAX bytes, for example SIZE_MAX from an n - 1 below zero) is a wrong
   shape: HSM_RESULT_INVALID_ARGUMENT, nothing counted. */
hsm_result_t hsm_table_sensor_add_rows(hsm_table_sensor_t* sensor, const int64_t* times_unix_ns, const hsm_table_cell_t* cells, const uint8_t* nulls, size_t row_count, size_t* out_rows_taken);

typedef enum hsm_table_sensor_state_t HSM_ENUM_INT32
{
    HSM_TABLE_SENSOR_PENDING = 0,    /* not registered yet in this run; rows are kept within the buffer bound */
    HSM_TABLE_SENSOR_REGISTERED = 1, /* its rows go into the next block */
    HSM_TABLE_SENSOR_REFUSED = 2,    /* the server said no; final for the life of the collector */
    HSM_TABLE_SENSOR_UNAVAILABLE = 3 /* this collector cannot send tables now (see the reason) */
} hsm_table_sensor_state_t;

typedef struct hsm_table_sensor_stats_t
{
    size_t struct_size;
    hsm_table_sensor_state_t state;
    uint64_t rows_accepted; /* rows taken into the buffer */
    uint64_t rows_dropped;  /* rows refused by an add call, and rows taken but lost later */
} hsm_table_sensor_stats_t;

/* Reads the sensor's state and counters (no lock). The caller sets out->struct_size. Valid also after
   the collector is destroyed. */
hsm_result_t hsm_table_sensor_get_stats(const hsm_table_sensor_t* sensor, hsm_table_sensor_stats_t* out);

/* Copies why the sensor is REFUSED or UNAVAILABLE ("" otherwise) into `buffer` as a NUL-terminated
   UTF-8 string cut to `size` bytes, and returns the length the whole text needs, NUL not included.
   `buffer` may be NULL when `size` is 0. */
size_t hsm_table_sensor_state_reason(const hsm_table_sensor_t* sensor, char* buffer, size_t size);

/* The sensor's normalized full path; valid until the handle is released. NULL for a NULL sensor. */
const char* hsm_table_sensor_path(const hsm_table_sensor_t* sensor);

/* ---- Large files (since 0.16.0, #1887, ADR-0022) ----------------------------------------------------
   A large file is a value of a File sensor whose content travels in pieces on the file connection of
   the collector session (a WebSocket of its own) and is kept on the server's disk; it may be as large as
   the server allows (64 GB by design). The collector compresses each piece with zstd level 3, sends one
   piece at a time and continues an upload that was cut, after a drop or a restart of either side, from
   the piece the server has. The source file is deleted after the server answered that it stored the
   whole file (unless keep_source), and only the file that was sent.

   One file is uploaded at a time, on one background thread of lowered priority that the collector makes
   at Start (or at the first watch or file while it runs) and joins at Stop; the caller's thread never
   reads a file. Stop and dispose do not wait for an upload: it is cut and continues after the next Start.
   The logger may be called on that thread: a logger must not call stop, dispose or destroy (a Stop or
   Dispose called there does nothing; destroy there is not allowed, as for the lifecycle listener).

   Large files need the session transport and a build with HSM_COLLECTOR_HTTP and HSM_COLLECTOR_TABLES.
   They never make a call fail: a watch of a collector that cannot send them is UNAVAILABLE, and a file
   handed over to it ends UNAVAILABLE, with the reason, said once through the error channel (the HTTP
   transport or the in-memory default at Start, a build without large files, a libcurl without
   WebSocket). HSM_RESULT_INVALID_STATE means only that the collector is disposed.

   Every file not sent (refused, given up, vanished, unreadable, a link, a name that is not UTF-8, a
   handed-over file still pending at dispose) is said once per file and run through the error channel
   (".module/Collector errors" and the logger) and counted in ".module/Collector queue stats/Queue
   overflow".

   Paths, folders and masks are UTF-8; a relative one is made absolute from the current directory at the
   call. Every struct starts with struct_size: the caller sets it to sizeof as it knows the struct, the
   library reads an input struct and writes an output struct only up to min(struct_size, sizeof), and a
   field past struct_size takes its default. 0 in every field of hsm_large_file_options_t is its default.
   Strings are borrowed for the call and copied. Every function may be called from any thread; the calls
   on a handle stay valid after the collector is destroyed. */

/* max_bytes_per_second: no speed limit. */
#define HSM_LARGE_FILE_NO_SPEED_LIMIT (-1)

typedef struct hsm_large_file_options_t
{
    size_t struct_size;
    int64_t settle_ms;            /* 0 => 60000; else at least 1000: size and modification time unchanged this long (watched folders) */
    int32_t keep_source;          /* 0 => the source is deleted after the server stored it; 1 => kept, recorded, not sent again */
    int64_t max_bytes_per_second; /* 0 => 10000000 bytes sent per second, kept by waiting between pieces; HSM_LARGE_FILE_NO_SPEED_LIMIT => none */
    int32_t no_new_file_alert;    /* 0 => the File sensor is registered with the alert "new data has been received"; 1 => without */
    int32_t sensor_location;      /* 0 => Module (ComputerName/Module/path), 1 => Product (path at the root) */
    const char* description;      /* NULL => none */
    int64_t keep_history_ms;      /* 0 => the server's default */
    int64_t ttl_ms;               /* 0 => none */
    int64_t self_destroy_ms;      /* 0 => none */
    int32_t not_secure;           /* 0 => secure: the server keeps the file in a zip under the product's dump password; 1 => a zip without a password */
} hsm_large_file_options_t;

/* struct_size set and every other field 0 (every default). */
hsm_large_file_options_t hsm_large_file_options_default(void);

/* Where the collector keeps what must survive a restart: which files were delivered or given up, and the
   upload in progress (its id, the facts it was begun with, the piece digests). NULL or "" restores the
   default: <LocalAppData>/HSMDataCollector/<identity> on Windows (the known folder), $XDG_DATA_HOME or
   $HOME/.local/share elsewhere, the temporary folder when there is none (said once); <identity> is
   derived from the server, the port, the access key, the computer, the module and the executable's path.
   A set folder holds the same <identity> subfolder. It applies to the watches and files made after the
   call. A folder that cannot be created or written is said once; files are then sent without the state
   (a kept file may be offered again after a restart: the server answers "stored" for a file it still
   has). HSM_RESULT_INVALID_STATE after dispose only. */
hsm_result_t hsm_collector_set_data_folder(hsm_collector_t* collector, const char* folder);

/* ---- A watched folder ---- */
typedef struct hsm_large_file_watch_t hsm_large_file_watch_t;

typedef enum hsm_large_file_watch_state_t HSM_ENUM_INT32
{
    HSM_LARGE_FILE_WATCH_ACTIVE = 0,      /* scanning while the collector runs (or waiting for Start) */
    HSM_LARGE_FILE_WATCH_UNAVAILABLE = 1, /* this collector cannot send large files (see the reason) */
    HSM_LARGE_FILE_WATCH_REFUSED = 2,     /* the server refused the sensor's registration; until the next Start */
    HSM_LARGE_FILE_WATCH_STOPPED = 3      /* released, or the collector was disposed */
} hsm_large_file_watch_state_t;

/* Watches `folder` (not its subfolders) and uploads every file whose name matches `mask` as a large value
   of the File sensor at `sensor_path` (placed as hsm_table_sensor_options_t.sensor_location places it),
   once the file has settled: its size and modification time unchanged for settle_ms as the collector
   observed them and, on Windows, no process holding it open for writing. Files already there are taken
   by the same rule, oldest first. Links and reparse points are never taken. The mask has `*` (any run of
   characters) and `?` (one character), matches the whole name, and ignores the case of ASCII letters on
   Windows only. A missing or unreadable folder is said once and scanned again. Callable in every state
   but disposed; scanning runs between Start and Stop. `options` may be NULL (the defaults). `out_watch`
   may be NULL: the watch then lasts as long as the collector.
   HSM_RESULT_INVALID_ARGUMENT, with the reason in hsm_collector_last_error: a NULL or empty folder, mask
   or sensor path; a mask with [, ], ;, \, / or a control character; a sensor path with no segment, a
   backslash or a tab, or whose full path is longer than 1024 characters (UTF-16, the server's bound
   of a large file's begin); a struct_size of 0; settle_ms between 1 and 999 or negative; a negative
   max_bytes_per_second other than HSM_LARGE_FILE_NO_SPEED_LIMIT; sensor_location other than 0 or 1;
   another negative field; a live watch of the same folder, mask and sensor path.
   HSM_RESULT_INVALID_STATE: the collector is disposed. */
hsm_result_t hsm_collector_watch_large_files(hsm_collector_t* collector, const char* sensor_path, const char* folder, const char* mask,
                                             const hsm_large_file_options_t* options, hsm_large_file_watch_t** out_watch);

typedef struct hsm_large_file_watch_stats_t
{
    size_t struct_size;
    hsm_large_file_watch_state_t state;
    uint64_t files_stored;   /* since the watch was made */
    uint64_t files_not_sent; /* refused, given up, vanished, unreadable: each once per file and run */
} hsm_large_file_watch_stats_t;

/* Reads the watch's state and counters. The caller sets out->struct_size. */
hsm_result_t hsm_large_file_watch_get_stats(const hsm_large_file_watch_t* watch, hsm_large_file_watch_stats_t* out);

/* Copies why the watch is UNAVAILABLE or REFUSED, or the last problem said ("" when none), into `buffer`
   as a NUL-terminated UTF-8 string cut to `size` bytes, and returns the length the whole text needs, NUL
   not included. `buffer` may be NULL when `size` is 0. */
size_t hsm_large_file_watch_state_reason(const hsm_large_file_watch_t* watch, char* buffer, size_t size);

/* Stops watching and frees the handle. An upload of it in progress is cut; its part stays on the server
   for a continue. NULL is ignored. */
void hsm_large_file_watch_release(hsm_large_file_watch_t* watch);

/* ---- One file handed over ---- */
typedef struct hsm_large_file_t hsm_large_file_t;

typedef enum hsm_large_file_outcome_t HSM_ENUM_INT32
{
    HSM_LARGE_FILE_PENDING = 0,     /* waiting or uploading, also across Stop and Start */
    HSM_LARGE_FILE_STORED = 1,      /* the server stored it; the source is deleted unless keep_source */
    HSM_LARGE_FILE_REFUSED = 2,     /* refused for good (over the server's limit, a sensor that cannot take it, ...) */
    HSM_LARGE_FILE_GIVEN_UP = 3,    /* failures a repeat does not cure (the server discarded it three times, ...) */
    HSM_LARGE_FILE_MISSING = 4,     /* not there, a link or a reparse point, or unreadable */
    HSM_LARGE_FILE_UNAVAILABLE = 5, /* this collector cannot send large files; the reason says why */
    HSM_LARGE_FILE_CANCELLED = 6    /* hsm_large_file_cancel, or the collector was disposed first */
} hsm_large_file_outcome_t;

/* Uploads one file as a large value of the File sensor at `sensor_path`. The caller says the file is
   complete: there is no settle time, but on Windows a file still open for writing waits until it is not.
   Handed-over files go before the files of watched folders, in the order they were handed over. Returns
   at once; the outcome is read from `out_file` (may be NULL). The same file and sensor handed over again
   while the first is pending is the same upload (a second handle to it). It is not kept across a restart
   of the process: the application hands the file over again and the server continues it. Result codes as
   for hsm_collector_watch_large_files (a NULL or empty file path is HSM_RESULT_INVALID_ARGUMENT). */
hsm_result_t hsm_collector_send_large_file(hsm_collector_t* collector, const char* sensor_path, const char* file_path,
                                           const hsm_large_file_options_t* options, hsm_large_file_t** out_file);

typedef struct hsm_large_file_result_t
{
    size_t struct_size;
    hsm_large_file_outcome_t outcome;
    bool source_deleted;
    int64_t stored_time_unix_ns; /* the value's time the server answered (UTC); 0 unless STORED, and 0 when the server had it before */
} hsm_large_file_result_t;

/* Reads the file's outcome. The caller sets out->struct_size. */
hsm_result_t hsm_large_file_get_result(const hsm_large_file_t* file, hsm_large_file_result_t* out);

/* Copies why the outcome is not STORED ("" when PENDING or STORED), as hsm_large_file_watch_state_reason. */
size_t hsm_large_file_reason(const hsm_large_file_t* file, char* buffer, size_t size);

/* Takes the file out of the queue; an upload of it in progress is cut (its part stays on the server).
   The outcome becomes CANCELLED unless it was settled before, or unless the collector already has the
   server's "stored" and has decided the delete of the source (then it ends STORED). A cancel that comes
   before that decision keeps the source. NULL is ignored. */
void hsm_large_file_cancel(hsm_large_file_t* file);

/* Frees the handle; the file stays queued. NULL is ignored. */
void hsm_large_file_release(hsm_large_file_t* file);

#ifdef __cplusplus
}
#endif
