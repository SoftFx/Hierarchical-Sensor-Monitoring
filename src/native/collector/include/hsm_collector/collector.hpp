#pragma once

/// @file
/// @brief The Collector facade: lifecycle, callbacks, and every sensor factory over the C ABI.

#include "hsm_collector/alerts.hpp"
#include "hsm_collector/default_sensors.hpp"
#include "hsm_collector/detail/callbacks.hpp"
#include "hsm_collector/enums.hpp"
#include "hsm_collector/error.hpp"
#include "hsm_collector/hsm_collector.h"
#include "hsm_collector/large_files.hpp"
#include "hsm_collector/options.hpp"
#include "hsm_collector/sensors.hpp"
#include "hsm_collector/tables.hpp"

#include <chrono>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <future>
#include <memory>
#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace hsm::collector
{
    /// Connection + pipeline configuration (mirrors hsm_collector_options_t / the managed
    /// CollectorOptions). Numeric `0` means "take the managed default"; pass an explicit value to
    /// override. `access_key` and `server_address` are required.
    struct CollectorOptions
    {
        std::string access_key;
        std::string server_address;
        int port = 443;
        std::string client_name;
        std::string module;
        std::string computer_name;

        int max_queue_size = 0;            ///< [20000]
        int max_values_in_package = 0;     ///< [1000]
        int package_collect_period_ms = 0; ///< [15000]
        int request_timeout_ms = 0;        ///< [30000]
        int max_sensors = 0;               ///< [100000]

        bool allow_untrusted_server_certificate = false;
        bool allow_plaintext_transport = false;

        std::int64_t exception_deduplicator_window_ms = 0; ///< [3600000]
        int max_deduplicated_messages = 0;                 ///< [1000]

        // Server-directive channel (#1198). Each pair is injected as an HTTP request header into
        // every sensor-data POST (e.g. {"X-Agent-Version", "0.5.1"} so the server can decide
        // whether to return an update-available directive).
        std::vector<std::pair<std::string, std::string>> extra_request_headers;

        // Called on the send thread whenever the server returns an X-Hsm-Directive response
        // header, and on the session thread for every directive the server pushes on a collector
        // session (#1660 step 5). First arg: verb ("update-available", "sensor-disable", …).
        // Second arg: payload after the colon, or empty string when absent.
        std::function<void(const std::string&, const std::string&)> on_server_directive;
    };

    /// A kind of logs the module declares in its folder (since 0.19.0, #2118; C: hsm_log_kind_t).
    /// `name` (the field `kind` of its lines) and `mask` (its files, relative to the folder) are
    /// required; `start_pattern` (the regular expression a record starts with) and `vrl` (VRL run on
    /// its lines) are optional: std::nullopt for none. Nothing is normalized: "" is sent as "".
    struct LogKind
    {
        std::string name;
        std::string mask;
        std::optional<std::string> start_pattern;
        std::optional<std::string> vrl;
    };

    /// Owning RAII handle to a native collector. Move-only. The destructor disposes and frees the
    /// underlying handle; std::function callbacks registered through this object are kept alive
    /// until after that happens.
    ///
    /// Threading:
    /// - `AddValue` is safe from any thread.
    /// - Plain sensor `Create*` factories (`CreateBoolSensor`/`CreateIntSensor`/`CreateDoubleSensor`/
    ///   `CreateStringSensor`/… and their option/last-value variants) are also safe from any thread,
    ///   incl. after `Start()`: the underlying C-ABI serializes the sensor registry on the collector's
    ///   internal mutex, and the scheduler thread reads it only via a snapshot taken under that mutex.
    ///   They register no `std::function` callback, so they don't touch the unsynchronized storage below.
    /// - The CALLBACK-registering setup — `SetLogger`, `AddLifecycleListener`, `SetMetricSourceFactory`,
    ///   and `CreateMetricSensor` (binds a metric source) — stores `std::function`s that are NOT
    ///   synchronized: drive these from a single thread, before `Start()`. A callback running on the
    ///   scheduler thread must not register from inside itself while another thread also registers.
    /// The natural pattern is still to configure the collector fully before `Start()`; lazily creating
    /// plain sensors at runtime (e.g. the agent's top-CPU sensors) is the supported exception.
    class Collector
    {
    public:
        explicit Collector(const CollectorOptions& options)
        {
            hsm_collector_options_t native{};
            native.access_key = options.access_key.c_str();
            native.server_address = options.server_address.c_str();
            native.port = options.port;
            native.client_name = options.client_name.empty() ? nullptr : options.client_name.c_str();
            native.module = options.module.empty() ? nullptr : options.module.c_str();
            native.computer_name = options.computer_name.empty() ? nullptr : options.computer_name.c_str();
            native.max_queue_size = options.max_queue_size;
            native.max_values_in_package = options.max_values_in_package;
            native.package_collect_period_ms = options.package_collect_period_ms;
            native.request_timeout_ms = options.request_timeout_ms;
            native.max_sensors = options.max_sensors;
            native.allow_untrusted_server_certificate = options.allow_untrusted_server_certificate;
            native.allow_plaintext_transport = options.allow_plaintext_transport;
            native.exception_deduplicator_window_ms = options.exception_deduplicator_window_ms;
            native.max_deduplicated_messages = options.max_deduplicated_messages;

            // handle_ is null on failure so there is no last-error string to pull; surface the
            // result-code name so the caller can tell INVALID_ARGUMENT (bad key/address/port) from
            // an internal error.
            const auto result = hsm_collector_create(&native, &handle_);
            if (result != HSM_RESULT_OK)
                throw Error(std::string{ "Failed to create collector. (" } + detail::ResultName(result) + ")");

            for (const auto& [name, value] : options.extra_request_headers)
                Check(hsm_collector_set_extra_request_header(handle_, name.c_str(), value.c_str()),
                      "Failed to set extra request header.");

            if (options.on_server_directive)
            {
                auto holder = std::make_unique<std::function<void(const std::string&, const std::string&)>>(options.on_server_directive);
                Check(hsm_collector_set_server_directive_handler(
                          handle_,
                          [](const char* verb, const char* payload, void* ud) {
                              auto* fn = static_cast<std::function<void(const std::string&, const std::string&)>*>(ud);
                              (*fn)(std::string{ verb }, std::string{ payload });
                          },
                          holder.get()),
                      "Failed to set server directive handler.");
                directive_holders_.push_back(std::move(holder));
            }
        }

        Collector(const Collector&) = delete;
        Collector& operator=(const Collector&) = delete;

        Collector(Collector&& other) noexcept
            : handle_(std::exchange(other.handle_, nullptr)), lifecycle_listeners_(std::move(other.lifecycle_listeners_)), loggers_(std::move(other.loggers_)), metric_factories_(std::move(other.metric_factories_)), int_functions_(std::move(other.int_functions_)), int_values_functions_(std::move(other.int_values_functions_))
        {
        }

        Collector& operator=(Collector&& other) noexcept
        {
            if (this != &other)
            {
                Reset();
                handle_ = std::exchange(other.handle_, nullptr);
                lifecycle_listeners_ = std::move(other.lifecycle_listeners_);
                loggers_ = std::move(other.loggers_);
                metric_factories_ = std::move(other.metric_factories_);
                int_functions_ = std::move(other.int_functions_);
                int_values_functions_ = std::move(other.int_values_functions_);
            }

            return *this;
        }

        ~Collector()
        {
            Reset();
        }

        // ---- Lifecycle ----------------------------------------------------------------------

        void Start()
        {
            Check(hsm_collector_start(handle_), "Failed to start collector.");
        }

        void Stop()
        {
            Check(hsm_collector_stop(handle_), "Failed to stop collector.");
        }

        /// Start on a background thread. The returned future's task captures `this`, so the Collector
        /// must outlive the future and must NOT be moved or destroyed while the future is pending.
        /// Wait on (or discard) the returned future; note std::async's future blocks in its
        /// destructor until the task completes.
        std::future<void> StartAsync()
        {
            return std::async(std::launch::async, [this] { Start(); });
        }

        std::future<void> StopAsync()
        {
            return std::async(std::launch::async, [this] { Stop(); });
        }

        /// Probe server reachability (callable in any lifecycle state).
        void TestConnection()
        {
            Check(hsm_collector_test_connection(handle_), "TestConnection failed.");
        }

        /// Switch to the real HTTP transport: values post to the server in wire format and every
        /// sensor is registered (/commands) at Start. Call BEFORE Start. Throws hsm::collector::Error
        /// if the library was built without the HTTP transport (HSM_COLLECTOR_HTTP off).
        void UseHttpTransport()
        {
            Check(hsm_collector_use_http_transport(handle_), "HTTP transport is not available (build with HSM_COLLECTOR_HTTP).");
        }

        /// Make the collector session the transport: one persistent WebSocket to the server instead
        /// of the HTTP routes. Call INSTEAD of UseHttpTransport, before Start. There is no fallback
        /// to HTTP: while no session is up, values wait in the queue. File values travel in `list`
        /// frames like every other value (#1660 step 2b); one larger than a frame of the server is
        /// dropped, logged and counted as queue overflow. Throws hsm::collector::Error if the library
        /// was built without the HTTP transport.
        void UseSessionTransport()
        {
            Check(hsm_collector_use_session_transport(handle_), "The session transport is not available (build with HSM_COLLECTOR_HTTP).");
        }

        /// Install the ready-made Windows PDH/Win32 metric-source factory so the value-typed default
        /// sensors report live values. Call BEFORE Start. Throws hsm::collector::Error off Windows.
        void InstallWindowsMetricSources()
        {
            Check(hsm_collector_install_windows_metric_sources(handle_), "Windows metric sources are only available on Windows.");
        }

        /// Install the ready-made Linux /proc + statvfs metric-source factory so the Unix catalog's
        /// value-typed default sensors report live values, mirroring the managed Unix sensors
        /// algorithm-for-algorithm. Call BEFORE Start. Throws hsm::collector::Error off Linux.
        void InstallLinuxMetricSources()
        {
            Check(hsm_collector_install_linux_metric_sources(handle_), "Linux metric sources are only available on Linux.");
        }

        /// Graceful, terminal, idempotent shutdown. Safe from any thread/state.
        void Dispose()
        {
            hsm_collector_dispose(handle_);
        }

        CollectorStatus Status() const
        {
            return static_cast<CollectorStatus>(hsm_collector_status(handle_));
        }

        // ---- Observers ----------------------------------------------------------------------

        /// Register a lifecycle observer. Fires after each transition; must not call a lifecycle
        /// method from within the callback.
        void AddLifecycleListener(LifecycleListener listener)
        {
            auto holder = std::make_unique<LifecycleListener>(std::move(listener));
            Check(
                hsm_collector_add_lifecycle_listener(handle_, &detail::hsm_collector_cpp_lifecycle_thunk, holder.get()),
                "Failed to add lifecycle listener.");
            lifecycle_listeners_.push_back(std::move(holder));
        }

        /// Install (or, with an empty std::function, clear) the log sink. Prefer to call this ONCE,
        /// before Start(). A replaced/cleared holder is retained (not freed) until the Collector is
        /// destroyed: the C side may still be invoking the previous logger on the scheduler thread,
        /// so freeing it here would be a use-after-free. There is no safe reclamation point, so
        /// repeatedly re-installing on a long-lived collector accumulates one holder per call.
        void SetLogger(Logger logger)
        {
            if (!logger)
            {
                Check(hsm_collector_set_logger(handle_, nullptr, nullptr), "Failed to clear logger.");
                return;
            }

            auto holder = std::make_unique<Logger>(std::move(logger));
            Check(hsm_collector_set_logger(handle_, &detail::hsm_collector_cpp_log_thunk, holder.get()), "Failed to set logger.");
            loggers_.push_back(std::move(holder));
        }

        /// Install the built-in rolling file logger (parity with the managed NLog default): writes
        /// `<directory>/DataCollector_<UTC-date>.txt` (levels >= `min_level`) plus a `_error_` file
        /// (errors only), asynchronously, rolling by date. Complements SetLogger - both the callback
        /// and the file receive every message. Call before Start(); an empty `directory` clears it.
        void EnableFileLogging(const std::string& directory, LogLevel min_level = LogLevel::Info)
        {
            Check(
                hsm_collector_enable_file_logging(handle_, directory.c_str(), static_cast<hsm_log_level_t>(min_level)),
                "Failed to enable file logging.");
        }

        /// Install (or, with an empty std::function, clear) the metric-source factory. As with
        /// SetLogger, call once before Start(): a replaced/cleared holder is retained until
        /// destruction (the factory may be in use on the scheduler thread), with no reclamation.
        void SetMetricSourceFactory(MetricSourceFactory factory)
        {
            if (!factory)
            {
                Check(
                    hsm_collector_set_metric_source_factory(handle_, nullptr, nullptr),
                    "Failed to clear metric-source factory.");
                return;
            }

            auto holder = std::make_unique<MetricSourceFactory>(std::move(factory));
            Check(
                hsm_collector_set_metric_source_factory(handle_, &detail::hsm_collector_cpp_metric_factory_thunk, holder.get()),
                "Failed to set metric-source factory.");
            metric_factories_.push_back(std::move(holder));
        }

        // ---- Instant sensors ----------------------------------------------------------------

        BoolSensor CreateBoolSensor(const std::string& path)
        {
            return BoolSensor(CreateSimple(&hsm_collector_create_bool_sensor, path, "Failed to create bool sensor."));
        }

        BoolSensor CreateBoolSensor(const std::string& path, const SensorOptions& options)
        {
            return BoolSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_BOOLEAN, options));
        }

        IntSensor CreateIntSensor(const std::string& path)
        {
            return IntSensor(CreateSimple(&hsm_collector_create_int_sensor, path, "Failed to create int sensor."));
        }

        IntSensor CreateIntSensor(const std::string& path, const SensorOptions& options)
        {
            return IntSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_INT, options));
        }

        DoubleSensor CreateDoubleSensor(const std::string& path)
        {
            return DoubleSensor(CreateSimple(&hsm_collector_create_double_sensor, path, "Failed to create double sensor."));
        }

        DoubleSensor CreateDoubleSensor(const std::string& path, const SensorOptions& options)
        {
            return DoubleSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_DOUBLE, options));
        }

        /// A custom Double sensor whose value comes from the installed metric-source factory each
        /// `post_period` (a value-source plugin; #1164) instead of the app calling AddValue. The
        /// returned handle owns the sensor's lifetime. SetMetricSourceFactory must supply a reader for
        /// `path`, and InstallWindows/UseHttpTransport etc. install before Start.
        DoubleSensor CreateMetricSensor(const std::string& path, std::chrono::milliseconds post_period)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_metric_double_sensor(
                    handle_, path.c_str(), static_cast<std::int64_t>(post_period.count()), &sensor),
                "Failed to create metric double sensor.");
            return DoubleSensor(sensor);
        }

        StringSensor CreateStringSensor(const std::string& path)
        {
            return StringSensor(CreateSimple(&hsm_collector_create_string_sensor, path, "Failed to create string sensor."));
        }

        StringSensor CreateStringSensor(const std::string& path, const SensorOptions& options)
        {
            return StringSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_STRING, options));
        }

        EnumSensor CreateEnumSensor(const std::string& path)
        {
            return EnumSensor(CreateSimple(&hsm_collector_create_enum_sensor, path, "Failed to create enum sensor."));
        }

        EnumSensor CreateEnumSensor(const std::string& path, const SensorOptions& options)
        {
            return EnumSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_ENUM, options));
        }

        /// Enum sensor with its EnumOptions table (key/value/color/description).
        EnumSensor CreateEnumSensor(
            const std::string& path,
            const std::string& description,
            const std::vector<EnumOption>& enum_options)
        {
            std::vector<hsm_enum_option_t> native;
            native.reserve(enum_options.size());
            for (const auto& option : enum_options)
            {
                hsm_enum_option_t entry{};
                entry.key = option.key;
                entry.value = option.value.c_str();
                entry.color = option.color;
                entry.description = option.description.c_str();
                native.push_back(entry);
            }

            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_enum_sensor_with_options(
                    handle_,
                    path.c_str(),
                    description.c_str(),
                    native.empty() ? nullptr : native.data(),
                    native.size(),
                    &sensor),
                "Failed to create enum sensor with options.");
            return EnumSensor(sensor);
        }

        TimeSpanSensor CreateTimeSpanSensor(const std::string& path)
        {
            return TimeSpanSensor(CreateSimple(&hsm_collector_create_timespan_sensor, path, "Failed to create timespan sensor."));
        }

        TimeSpanSensor CreateTimeSpanSensor(const std::string& path, const SensorOptions& options)
        {
            return TimeSpanSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_TIMESPAN, options));
        }

        VersionSensor CreateVersionSensor(const std::string& path)
        {
            return VersionSensor(CreateSimple(&hsm_collector_create_version_sensor, path, "Failed to create version sensor."));
        }

        VersionSensor CreateVersionSensor(const std::string& path, const SensorOptions& options)
        {
            return VersionSensor(CreateWithOptions(path, HSM_SENSOR_TYPE_VERSION, options));
        }

        // ---- Last-value sensors -------------------------------------------------------------

        BoolSensor CreateLastValueBoolSensor(const std::string& path, bool default_value)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_last_value_bool_sensor(handle_, path.c_str(), default_value, &sensor),
                "Failed to create last-value bool sensor.");
            return BoolSensor(sensor);
        }

        IntSensor CreateLastValueIntSensor(const std::string& path, std::int32_t default_value)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_last_value_int_sensor(handle_, path.c_str(), default_value, &sensor),
                "Failed to create last-value int sensor.");
            return IntSensor(sensor);
        }

        DoubleSensor CreateLastValueDoubleSensor(const std::string& path, double default_value)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_last_value_double_sensor(handle_, path.c_str(), default_value, &sensor),
                "Failed to create last-value double sensor.");
            return DoubleSensor(sensor);
        }

        StringSensor CreateLastValueStringSensor(const std::string& path, const std::string& default_value)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_last_value_string_sensor(handle_, path.c_str(), default_value.c_str(), &sensor),
                "Failed to create last-value string sensor.");
            return StringSensor(sensor);
        }

        // ---- Bar sensors --------------------------------------------------------------------

        IntBarSensor CreateIntBarSensor(const std::string& path, const BarOptions& options = {})
        {
            const hsm_sensor_options_t native = options.ToNative();
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_int_bar_sensor_with_options(
                    handle_,
                    path.c_str(),
                    static_cast<std::int64_t>(options.bar_period.count()),
                    static_cast<std::int64_t>(options.post_period.count()),
                    &native,
                    &sensor),
                "Failed to create int bar sensor.");
            return IntBarSensor(sensor);
        }

        DoubleBarSensor CreateDoubleBarSensor(const std::string& path, const BarOptions& options = {})
        {
            const hsm_sensor_options_t native = options.ToNative();
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_double_bar_sensor_with_options(
                    handle_,
                    path.c_str(),
                    static_cast<std::int64_t>(options.bar_period.count()),
                    static_cast<std::int64_t>(options.post_period.count()),
                    options.precision,
                    &native,
                    &sensor),
                "Failed to create double bar sensor.");
            return DoubleBarSensor(sensor);
        }

        // ---- Periodic sensors (rate / function) ---------------------------------------------

        RateSensor CreateRateSensor(const std::string& path, const RateOptions& options = {})
        {
            const auto native = options.ToNative();
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_rate_sensor_with_options(
                    handle_,
                    path.c_str(),
                    static_cast<std::int64_t>(options.post_period.count()),
                    &native,
                    &sensor),
                "Failed to create rate sensor.");
            return RateSensor(sensor);
        }

        /// Rate sensor posting every minute (mirrors CreateM1RateSensor). `description` is always
        /// registered — empty by default, matching the managed convenience overload (which sets
        /// RateSensorOptions.Description = description, "" by default, vs null for CreateRateSensor).
        RateSensor CreateM1RateSensor(const std::string& path, const std::string& description = "")
        {
            RateOptions options;
            options.post_period = std::chrono::minutes(1);
            options.description = description;
            return CreateRateSensor(path, options);
        }

        /// Rate sensor posting every five minutes (mirrors CreateM5RateSensor).
        RateSensor CreateM5RateSensor(const std::string& path, const std::string& description = "")
        {
            RateOptions options;
            options.post_period = std::chrono::minutes(5);
            options.description = description;
            return CreateRateSensor(path, options);
        }

        /// Pull int function sensor: `function` is invoked every period on the scheduler thread.
        FunctionSensor CreateFunctionSensor(
            const std::string& path,
            std::chrono::milliseconds post_period,
            IntFunction function)
        {
            auto holder = std::make_unique<IntFunction>(std::move(function));
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_function_int_sensor(
                    handle_,
                    path.c_str(),
                    static_cast<std::int64_t>(post_period.count()),
                    &detail::hsm_collector_cpp_int_function_thunk,
                    holder.get(),
                    &sensor),
                "Failed to create function sensor.");
            int_functions_.push_back(std::move(holder));
            return FunctionSensor(sensor);
        }

        /// Values-function sensor: AddValue buffers into a sliding window of `max_cache_size`; the
        /// callback receives a snapshot each period.
        ValuesFunctionSensor CreateValuesFunctionSensor(
            const std::string& path,
            std::chrono::milliseconds post_period,
            int max_cache_size,
            IntValuesFunction function)
        {
            auto holder = std::make_unique<IntValuesFunction>(std::move(function));
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_values_function_int_sensor(
                    handle_,
                    path.c_str(),
                    static_cast<std::int64_t>(post_period.count()),
                    max_cache_size,
                    &detail::hsm_collector_cpp_int_values_function_thunk,
                    holder.get(),
                    &sensor),
                "Failed to create values-function sensor.");
            int_values_functions_.push_back(std::move(holder));
            return ValuesFunctionSensor(sensor);
        }

        // ---- File / service-commands --------------------------------------------------------

        FileSensor CreateFileSensor(const std::string& path, const std::string& default_file_name, const std::string& extension)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_file_sensor(handle_, path.c_str(), default_file_name.c_str(), extension.c_str(), &sensor),
                "Failed to create file sensor.");
            return FileSensor(sensor);
        }

        ServiceCommandsSensor CreateServiceCommandsSensor()
        {
            hsm_sensor_t* sensor = nullptr;
            Check(hsm_collector_create_service_commands_sensor(handle_, &sensor), "Failed to create service-commands sensor.");
            return ServiceCommandsSensor(sensor);
        }

        // ---- Table sensors (since 0.15.0) ---------------------------------------------------

        /// Collector-wide table settings; before the first table sensor is created.
        void SetTableOptions(const TableOptions& options)
        {
            hsm_table_options_t native{};
            native.struct_size = sizeof native;
            native.tick_period_ms = static_cast<int32_t>(options.tick_period.count());
            native.max_buffer_bytes = options.max_buffer_bytes;
            native.max_backlog_bytes = options.max_backlog_bytes;
            Check(hsm_collector_set_table_options(handle_, &native), "Failed to set table options.");
        }

        /// Creates a table sensor (or a new handle to the one with this path and these columns).
        /// Throws Error for a mistake of the call; a collector that cannot send tables gives a sensor
        /// in state Unavailable instead.
        TableSensor CreateTableSensor(const std::string& path, const TableSensorOptions& options)
        {
            std::vector<hsm_table_column_t> columns;
            std::vector<TableColumnType> types;
            columns.reserve(options.columns.size());
            types.reserve(options.columns.size());
            for (const auto& column : options.columns)
            {
                columns.push_back(hsm_table_column_t{ column.name.c_str(), static_cast<hsm_table_column_type_t>(column.type) });
                types.push_back(column.type);
            }

            hsm_table_sensor_options_t native = hsm_table_sensor_options_default();
            native.description = options.description.empty() ? nullptr : options.description.c_str();
            native.keep_history_ms = static_cast<int64_t>(options.keep_history.count());
            native.sensor_location = static_cast<int32_t>(options.location);

            hsm_table_sensor_t* sensor = nullptr;
            Check(hsm_collector_create_table_sensor(handle_, path.c_str(), columns.data(), columns.size(), &native, &sensor),
                  "Failed to create table sensor.");
            return TableSensor(sensor, std::move(types));
        }

        // ---- Large files (since 0.16.0, #1887) ------------------------------------------------

        /// Where the collector keeps the state of large files; empty restores the default. Applies to
        /// the watches and files made afterwards.
        void SetDataFolder(const std::string& folder)
        {
            Check(hsm_collector_set_data_folder(handle_, folder.empty() ? nullptr : folder.c_str()), "Failed to set the data folder.");
        }

        /// Watches a folder and uploads every settled file matching `mask` as a large value of the File
        /// sensor at `sensor_path`. Throws Error for a mistake of the call (and after dispose); a collector
        /// that cannot send large files gives a watch in state Unavailable instead. The returned watch
        /// stops watching when destroyed.
        [[nodiscard]] LargeFileWatch WatchLargeFiles(const std::string& sensor_path, const std::string& folder, const std::string& mask,
                                                     const LargeFileOptions& options = {})
        {
            const auto native = detail::ToNative(options);
            hsm_large_file_watch_t* watch = nullptr;
            Check(hsm_collector_watch_large_files(handle_, sensor_path.c_str(), folder.c_str(), mask.c_str(), &native, &watch), "Failed to watch large files.");
            return LargeFileWatch(watch);
        }

        /// As WatchLargeFiles, for the life of the collector (no handle).
        void WatchLargeFilesForLife(const std::string& sensor_path, const std::string& folder, const std::string& mask, const LargeFileOptions& options = {})
        {
            const auto native = detail::ToNative(options);
            Check(hsm_collector_watch_large_files(handle_, sensor_path.c_str(), folder.c_str(), mask.c_str(), &native, nullptr), "Failed to watch large files.");
        }

        /// Uploads one complete file as a large value of the File sensor at `sensor_path`; returns at
        /// once, the outcome is read from the handle. Throws Error for a mistake of the call (and after
        /// dispose); a collector that cannot send large files gives the outcome Unavailable instead.
        LargeFile SendLargeFile(const std::string& sensor_path, const std::string& file_path, const LargeFileOptions& options = {})
        {
            const auto native = detail::ToNative(options);
            hsm_large_file_t* file = nullptr;
            Check(hsm_collector_send_large_file(handle_, sensor_path.c_str(), file_path.c_str(), &native, &file), "Failed to send a large file.");
            return LargeFile(file);
        }

        // ---- Alerts -------------------------------------------------------------------------

        /// Begin building an alert. Attach the result to a sensor with Sensor::AttachAlert.
        AlertBuilder CreateAlert(AlertKind kind)
        {
            hsm_alert_t* alert = nullptr;
            Check(hsm_collector_create_alert(handle_, static_cast<hsm_alert_kind_t>(kind), &alert), "Failed to create alert.");
            return AlertBuilder(alert);
        }

        // ---- Default-sensor catalog ---------------------------------------------------------

        void AddDefaultSensor(DefaultSensor id)
        {
            Check(
                hsm_collector_add_default_sensor(handle_, static_cast<hsm_default_sensor_t>(id), nullptr, nullptr),
                "Failed to add default sensor.");
        }

        void AddDefaultSensor(DefaultSensor id, const DefaultSensorParams& params)
        {
            const auto native = params.ToNative();
            Check(
                hsm_collector_add_default_sensor(handle_, static_cast<hsm_default_sensor_t>(id), &native, nullptr),
                "Failed to add default sensor.");
        }

        void AddAllDefaultSensors(const std::string& product_version = "")
        {
            Check(
                hsm_collector_add_all_default_sensors(handle_, product_version.empty() ? nullptr : product_version.c_str()),
                "Failed to add all default sensors.");
        }

        void AddAllComputerSensors()
        {
            Check(hsm_collector_add_all_computer_sensors(handle_), "Failed to add computer sensors.");
        }

        void AddAllModuleSensors(const std::string& product_version = "")
        {
            Check(
                hsm_collector_add_all_module_sensors(handle_, product_version.empty() ? nullptr : product_version.c_str()),
                "Failed to add module sensors.");
        }

        // Make ".module/Collector version" report this version instead of the compile-time library
        // version. Call before AddAllModuleSensors. Used by the agent so the collector version tracks
        // the agent build (#1189 follow-up).
        void SetCollectorVersionOverride(const std::string& version)
        {
            Check(hsm_collector_set_collector_version_override(handle_, version.c_str()),
                  "Failed to set collector version override.");
        }

        void AddProcessMonitoringSensors()
        {
            Check(hsm_collector_add_process_monitoring_sensors(handle_), "Failed to add process sensors.");
        }

        void AddSystemMonitoringSensors()
        {
            Check(hsm_collector_add_system_monitoring_sensors(handle_), "Failed to add system sensors.");
        }

        void AddDiskMonitoringSensors()
        {
            Check(hsm_collector_add_disk_monitoring_sensors(handle_), "Failed to add disk sensors.");
        }

        void AddWindowsInfoMonitoringSensors()
        {
            Check(hsm_collector_add_windows_info_monitoring_sensors(handle_), "Failed to add windows-info sensors.");
        }

        void AddAllNetworkSensors()
        {
            Check(hsm_collector_add_all_network_sensors(handle_), "Failed to add network sensors.");
        }

        void AddCollectorMonitoringSensors()
        {
            Check(hsm_collector_add_collector_monitoring_sensors(handle_), "Failed to add collector-monitoring sensors.");
        }

        void AddAllQueueDiagnosticSensors()
        {
            Check(hsm_collector_add_all_queue_diagnostic_sensors(handle_), "Failed to add queue-diagnostic sensors.");
        }

        /// Enable per-process CPU sampling (Windows only, #1179). Call BEFORE Start().
        /// Creates Double sensors at "Top CPU processes/<exe-name>" for the busiest `count`
        /// processes above `min_percent`% of total machine CPU, sampled every `period`.
        void EnableTopCpuSensors(int count, double min_percent, std::chrono::milliseconds period)
        {
            Check(
                hsm_collector_enable_top_cpu_sensors(handle_, count, min_percent, static_cast<int32_t>(period.count())),
                "Failed to enable top-CPU sensors.");
        }

        /// Enable the TCP connection failure rate sensor (Windows only, push-fed Rate). Call BEFORE
        /// Start(). Each `period` it reads the failed-connection-attempt counter delta (IPv4+IPv6) and
        /// posts a Rate sensor at ".computer/Network/Connection failures rate" (displayed per minute).
        /// Asked for more than once, the first period stays: the same period again is silent, another
        /// period is not applied and is reported through the collector's logger (no throw).
        void EnableTcpConnectionFailureRateSensor(std::chrono::milliseconds period)
        {
            Check(
                hsm_collector_enable_tcp_connection_failure_rate_sensor(handle_, static_cast<int32_t>(period.count())),
                "Failed to enable TCP connection failure rate sensor.");
        }

        /// Enable live monitoring of a Windows service's status (Windows only; mirrors the managed
        /// WindowsServiceStatusSensor). Call BEFORE Start(). Registers ".module/Service status" and,
        /// every `scan_period`, posts the named service's ServiceControllerStatus on change (-1/Error
        /// when missing). `service_name` is the service name (case-insensitive), not the display name.
        void EnableServiceStatusMonitoring(const std::string& service_name, std::chrono::milliseconds scan_period)
        {
            Check(
                hsm_collector_enable_service_status_monitoring(handle_, service_name.c_str(), static_cast<int32_t>(scan_period.count())),
                "Failed to enable service status monitoring.");
        }

        // ---- The module's log folder (since 0.19.0, #2118) ------------------------------------

        /// Names the folder this module (CollectorOptions::module) writes its logs to, so the server
        /// can read them; the server keeps it per product, host (CollectorOptions::computer_name, none
        /// when empty) and module. True when accepted. Refused (false, logged through the logger and
        /// ".module/Collector errors", the folder reported before is kept) when the folder is empty or
        /// whitespace, the collector has no module, or it is disposed. The last folder accepted is sent
        /// by every Start, and at once when the collector is running. Callable
        /// from any thread; never throws. See hsm_collector_report_log_folder.
        bool ReportLogFolder(const std::string& folder) noexcept
        {
            return hsm_collector_report_log_folder(handle_, folder.c_str()) == HSM_RESULT_OK;
        }

        /// The log folder of another host and module than the options' (since 0.21.0), for a program whose
        /// sensors sit under one node and whose logs the server knows under another name. An empty
        /// `computer_name` names no host. The collector keeps one report: the last call wins, this or
        /// ReportLogFolder. True when accepted; never throws. See hsm_collector_report_log_folder_for.
        bool ReportLogFolderFor(const std::string& computer_name, const std::string& module, const std::string& folder) noexcept
        {
            return hsm_collector_report_log_folder_for(handle_, computer_name.c_str(), module.c_str(), folder.c_str()) == HSM_RESULT_OK;
        }

        /// The folder with the kinds the module declares in it (since 0.19.0): the module's whole
        /// declaration, sent in the same report and replacing the one reported before; an empty
        /// `kinds` declares none (as ReportLogFolder(folder)). The last call accepted wins, folder and
        /// kinds together. Also refused (false, logged, the folder and kinds reported before are kept)
        /// for a kind whose name or mask is empty or whitespace; the server checks the rest and
        /// refuses a bad kind alone. Callable from any thread; never throws (false when out of
        /// memory). See hsm_collector_report_log_folder_with_kinds.
        bool ReportLogFolder(const std::string& folder, const std::vector<LogKind>& kinds) noexcept
        {
            try
            {
                std::vector<hsm_log_kind_t> c_kinds;
                c_kinds.reserve(kinds.size());
                for (const auto& kind : kinds)
                    c_kinds.push_back(hsm_log_kind_t{ kind.name.c_str(), kind.mask.c_str(),
                                                      kind.start_pattern ? kind.start_pattern->c_str() : nullptr,
                                                      kind.vrl ? kind.vrl->c_str() : nullptr });
                return hsm_collector_report_log_folder_with_kinds(handle_, folder.c_str(), c_kinds.data(), c_kinds.size()) == HSM_RESULT_OK;
            }
            catch (...)
            {
                return false;
            }
        }

        // ---- Introspection ------------------------------------------------------------------

        std::size_t SentCount() const
        {
            return hsm_collector_sent_count(handle_);
        }

        std::string SentJson(std::size_t index) const
        {
            const char* json = nullptr;
            Check(hsm_collector_get_sent_json(handle_, index, &json), "Sent payload not found.");
            return json == nullptr ? std::string{} : std::string{ json };
        }

        std::size_t RegistrationCount() const
        {
            return hsm_collector_registration_count(handle_);
        }

        std::string RegistrationJson(std::size_t index) const
        {
            const char* json = nullptr;
            Check(hsm_collector_get_registration_json(handle_, index, &json), "Registration payload not found.");
            return json == nullptr ? std::string{} : std::string{ json };
        }

        std::size_t LogFolderReportCount() const
        {
            return hsm_collector_log_folder_report_count(handle_);
        }

        std::string LogFolderReportJson(std::size_t index) const
        {
            const char* json = nullptr;
            Check(hsm_collector_get_log_folder_report_json(handle_, index, &json), "Log folder report not found.");
            return json == nullptr ? std::string{} : std::string{ json };
        }

        std::string LastError() const
        {
            const auto error = hsm_collector_last_error(handle_);
            return error == nullptr ? std::string{} : std::string{ error };
        }

        /// Borrowed C handle for interop with the raw ABI (still owned by this object).
        hsm_collector_t* handle() const
        {
            return handle_;
        }

    private:
        using SimpleCreateFn = hsm_result_t (*)(hsm_collector_t*, const char*, hsm_sensor_t**);

        hsm_sensor_t* CreateSimple(SimpleCreateFn create, const std::string& path, const char* context)
        {
            hsm_sensor_t* sensor = nullptr;
            Check(create(handle_, path.c_str(), &sensor), context);
            return sensor;
        }

        hsm_sensor_t* CreateWithOptions(const std::string& path, hsm_sensor_type_t type, const SensorOptions& options)
        {
            const auto native = options.ToNative();
            hsm_sensor_t* sensor = nullptr;
            Check(
                hsm_collector_create_sensor_with_options(handle_, path.c_str(), type, &native, &sensor),
                "Failed to create sensor with options.");
            return sensor;
        }

        void Check(hsm_result_t result, const char* context) const
        {
            if (result == HSM_RESULT_OK)
                return;

            const auto error = LastError();
            if (!error.empty())
                throw Error(error);

            throw Error(std::string{ context } + " (" + detail::ResultName(result) + ")");
        }

        void Reset()
        {
            // Destroy the C handle FIRST so the scheduler/lifecycle stop invoking any registered
            // thunk before the std::function storage below is freed (user_data must outlive the
            // collector). The trampoline members are destroyed after Reset() returns.
            hsm_collector_destroy(handle_);
            handle_ = nullptr;
        }

        hsm_collector_t* handle_ = nullptr;

        // std::function storage kept alive for the C ABI's `void* user_data`. unique_ptr keeps each
        // callable at a stable heap address across moves. All are append-only graveyards: a holder
        // handed to the C side is never freed until the Collector is destroyed (the scheduler thread
        // may still be invoking it), so SetLogger/SetMetricSourceFactory retain replaced holders too.
        std::vector<std::unique_ptr<LifecycleListener>> lifecycle_listeners_;
        std::vector<std::unique_ptr<Logger>> loggers_;
        std::vector<std::unique_ptr<MetricSourceFactory>> metric_factories_;
        std::vector<std::unique_ptr<IntFunction>> int_functions_;
        std::vector<std::unique_ptr<IntValuesFunction>> int_values_functions_;
        // Keeps on_server_directive closures alive after they are handed to the C ABI.
        std::vector<std::unique_ptr<std::function<void(const std::string&, const std::string&)>>> directive_holders_;
    };
} // namespace hsm::collector
