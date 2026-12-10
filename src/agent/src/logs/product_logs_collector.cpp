// Product logs on the Windows agent (#2040, part W2 step 5): the parts over the collector and the
// real HsmVector (see product_logs.hpp).

#include "agent/other_products.hpp"
#include "agent/paths.hpp"
#include "agent/product_keys.hpp"
#include "agent/product_logs.hpp"
#include "agent/vector_logs_host.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_state_acl.hpp"

#include <nlohmann/json.hpp>

#include <exception>
#include <map>
#include <utility>

namespace hsm::agent::logs
{
    namespace hc = hsm::collector;
    namespace fs = std::filesystem;

    namespace
    {
        // The time of the Linux probe's `instant_hourly_schedule_anchor`: 12 h after the start of year 1,
        // in Unix milliseconds (an instant alert's hourly repeat counts from it).
        constexpr std::int64_t kInstantHourlyAnchorMs = -62135553600000LL;

        std::string CollectorError(hsm_collector_t* collector, hsm_result_t result)
        {
            const char* text = hsm_collector_last_error(collector);
            return text != nullptr && *text != '\0' ? std::string(text) : "result " + std::to_string(static_cast<int>(result));
        }

        struct AlertCodes
        {
            hsm_alert_kind_t kind;
            hsm_alert_property_t property;
            hsm_alert_operation_t operation;
            hsm_alert_repeat_mode_t repeat;
            hsm_alert_destination_mode_t destination;
            hsm_alert_icon_t icon;
        };

        // The table's names of what the Linux probe builds; anything else is refused, not guessed.
        bool CodesOf(const AlertSpec& spec, AlertCodes& out, std::string& error)
        {
            if (spec.kind != "instant" || spec.property != "value" || spec.repeat != "hourly" ||
                spec.destination != "fromParent")
            {
                error = "an alert the agent cannot build (" + spec.kind + ", " + spec.property + ", " + spec.repeat + ", " +
                        spec.destination + ")";
                return false;
            }
            out.kind = HSM_ALERT_KIND_INSTANT;
            out.property = HSM_ALERT_PROP_VALUE;
            out.repeat = HSM_ALERT_REPEAT_HOURLY;
            out.destination = HSM_ALERT_DESTINATION_FROM_PARENT;
            if (spec.operation == "greaterThan")
                out.operation = HSM_ALERT_OP_GREATER_THAN;
            else if (spec.operation == "lessThan")
                out.operation = HSM_ALERT_OP_LESS_THAN;
            else
            {
                error = "an alert operation the agent cannot build (" + spec.operation + ")";
                return false;
            }
            if (spec.icon == "warning")
                out.icon = HSM_ALERT_ICON_WARNING;
            else if (spec.icon == "error")
                out.icon = HSM_ALERT_ICON_ERROR;
            else
            {
                error = "an alert icon the agent cannot build (" + spec.icon + ")";
                return false;
            }
            return true;
        }

        class CollectorSink : public ReadingsSink
        {
        public:
            CollectorSink(hsm_collector_t* collector, SensorTable table, LogFn log)
                : collector_(collector), table_(std::move(table)), log_(std::move(log))
            {
            }

            ~CollectorSink() override
            {
                for (auto& [path, sensor] : sensors_)
                    hsm_sensor_release(sensor);
            }

            PostResult Post(const std::vector<Reading>& readings) override
            {
                PostResult posted;
                const auto fail = [&posted](const std::string& path, const std::string& why) {
                    posted.failed[path] = why;
                };
                for (const auto& reading : readings)
                {
                    hsm_sensor_t* sensor = nullptr;
                    auto found = sensors_.find(reading.path);
                    if (found != sensors_.end())
                        sensor = found->second;
                    else
                    {
                        std::string error;
                        sensor = Register(reading, error);
                        if (sensor == nullptr)
                        {
                            if (!error.empty())
                                fail(reading.path, error);
                            continue;
                        }
                    }
                    const hsm_sensor_status_t status = reading.error ? HSM_SENSOR_STATUS_ERROR : HSM_SENSOR_STATUS_OK;
                    const char* comment = reading.comment ? reading.comment->c_str() : nullptr;
                    hsm_result_t result = HSM_RESULT_OK;
                    switch (reading.type)
                    {
                    case Reading::Type::Bool:
                        result = hsm_sensor_add_bool(sensor, reading.bool_value, status, comment);
                        break;
                    case Reading::Type::Int:
                        result = hsm_sensor_add_int(sensor, reading.int_value, status, comment);
                        break;
                    case Reading::Type::String:
                        result = hsm_sensor_add_string(sensor, reading.string_value.c_str(), status, comment);
                        break;
                    }
                    if (result != HSM_RESULT_OK)
                        fail(reading.path, CollectorError(collector_, result));
                }
                return posted;
            }

        private:
            // Null with `error` empty: a source past the cap (logged once).
            hsm_sensor_t* Register(const Reading& reading, std::string& error)
            {
                bool is_source = false;
                const SensorSpec* spec = table_.SpecFor(reading.path, is_source);
                if (spec == nullptr)
                {
                    error = "not in the sensor table";
                    return nullptr;
                }
                if (is_source && sources_ >= table_.max_sources)
                {
                    if (!cap_logged_ && log_)
                        log_(hc::LogLevel::Error, "product logs: " + std::to_string(table_.max_sources) +
                                                      " sources have a sensor, the cap; new ones get none");
                    cap_logged_ = true;
                    return nullptr;
                }
                hsm_sensor_type_t type;
                if (spec->type == "bool" && reading.type == Reading::Type::Bool)
                    type = HSM_SENSOR_TYPE_BOOLEAN;
                else if (spec->type == "int" && reading.type == Reading::Type::Int)
                    type = HSM_SENSOR_TYPE_INT;
                else if (spec->type == "string" && reading.type == Reading::Type::String)
                    type = HSM_SENSOR_TYPE_STRING;
                else
                {
                    error = "the table says " + spec->type + ", the reading is another type";
                    return nullptr;
                }
                AlertCodes codes{};
                if (spec->alert && !CodesOf(*spec->alert, codes, error))
                    return nullptr;

                hsm_sensor_options_t options = hsm_sensor_options_default();
                options.description = spec->description.c_str();
                if (spec->unit)
                    options.unit = *spec->unit;
                if (spec->ttl_secs)
                    options.ttl_ms = *spec->ttl_secs * 1000;
                if (spec->aggregate_data)
                    options.aggregate_data = 1;
                hsm_sensor_t* sensor = nullptr;
                hsm_result_t result = hsm_collector_create_sensor_with_options(collector_, reading.path.c_str(), type, &options, &sensor);
                if (result != HSM_RESULT_OK || sensor == nullptr)
                {
                    error = "cannot register: " + CollectorError(collector_, result);
                    return nullptr;
                }
                if (spec->alert)
                {
                    const AlertSpec& a = *spec->alert;
                    hsm_alert_t* alert = nullptr;
                    result = hsm_collector_create_alert(collector_, codes.kind, &alert);
                    if (result == HSM_RESULT_OK)
                        result = hsm_alert_add_condition(alert, HSM_ALERT_COMBINATION_AND, codes.property, codes.operation,
                                                         HSM_ALERT_TARGET_CONST, a.target.c_str());
                    if (result == HSM_RESULT_OK)
                        result = hsm_alert_set_scheduled_notification(alert, a.notification.c_str(), kInstantHourlyAnchorMs,
                                                                      codes.repeat, true, codes.destination);
                    if (result == HSM_RESULT_OK)
                        result = hsm_alert_set_icon(alert, codes.icon);
                    if (result == HSM_RESULT_OK)
                        result = hsm_sensor_attach_alert(sensor, alert);
                    if (result != HSM_RESULT_OK)
                    {
                        // The sensor still posts; its default alert is missing, and the log says so.
                        error = "its alert cannot be attached: " + CollectorError(collector_, result);
                    }
                }
                if (is_source)
                    ++sources_;
                sensors_.emplace(reading.path, sensor);
                if (!error.empty())
                {
                    // Posted anyway: report the alert, keep the sensor.
                    if (log_)
                        log_(hc::LogLevel::Error, "product logs: " + reading.path + ": " + error);
                    error.clear();
                }
                return sensor;
            }

            hsm_collector_t* collector_;
            SensorTable table_;
            LogFn log_;
            std::map<std::string, hsm_sensor_t*> sensors_;
            std::size_t sources_ = 0;
            bool cap_logged_ = false;
        };
    } // namespace

    std::unique_ptr<ReadingsSink> MakeCollectorSink(hsm_collector_t* collector, SensorTable table, LogFn log)
    {
        return std::make_unique<CollectorSink>(collector, std::move(table), std::move(log));
    }

    Answer FetchThroughCollector(hsm_collector_t* collector, const std::function<bool()>& cancel)
    {
        return GetThroughCollector(collector, kPath, kMaxBytes, cancel);
    }

    Answer GetThroughCollector(hsm_collector_t* collector, const char* path, std::size_t max_bytes,
                               const std::function<bool()>& cancel)
    {
        struct Context
        {
            Answer answer;
            const std::function<bool()>* cancel;
        } context{ {}, &cancel };
        const auto on_response = [](int32_t status, const char* body, size_t length, void* user_data) {
            auto& ctx = *static_cast<Context*>(user_data);
            ctx.answer.ok = true;
            ctx.answer.status = status;
            if (body != nullptr && length > 0)
                ctx.answer.body.assign(body, length);
        };
        const auto should_cancel = [](void* user_data) -> bool {
            const auto& ctx = *static_cast<Context*>(user_data);
            try
            {
                return *ctx.cancel && (*ctx.cancel)();
            }
            catch (...)
            {
                return true;
            }
        };
        const hsm_result_t result = hsm_collector_server_get(collector, path, max_bytes, on_response, should_cancel, &context);
        if (result != HSM_RESULT_OK)
        {
            Answer failed;
            failed.error = CollectorError(collector, result);
            if (result == HSM_RESULT_LIMIT_EXCEEDED)
                failed.error += " (the limit is " + std::to_string(max_bytes) + " bytes)";
            return failed;
        }
        return context.answer;
    }

    static std::unique_ptr<ProductLogsWorker> MakeEnabledProductLogs(hsm_collector_t* collector,
                                                                     const fs::path& agent_exe, const LogFn& log,
                                                                     const hc::CollectorOptions* key_check);

    std::unique_ptr<ProductLogsWorker> MakeAgentProductLogs(bool enabled, hsm_collector_t* collector,
                                                            const fs::path& agent_exe, LogFn log,
                                                            const hc::CollectorOptions* key_check)
    {
        if (!enabled)
            return nullptr;
        // Rule 6: a failure to set product logs up is logged and leaves them off; the agent runs on.
        try
        {
            return MakeEnabledProductLogs(collector, agent_exe, log, key_check);
        }
        catch (const std::exception& e)
        {
            if (log)
                log(hsm::collector::LogLevel::Error, std::string("Product logs are off: setting them up failed: ") + e.what());
        }
        catch (...)
        {
            if (log)
                log(hsm::collector::LogLevel::Error, "Product logs are off: setting them up failed");
        }
        return nullptr;
    }

    static std::unique_ptr<ProductLogsWorker> MakeEnabledProductLogs(hsm_collector_t* collector,
                                                                     const fs::path& agent_exe, const LogFn& log,
                                                                     const hc::CollectorOptions* key_check)
    {
        namespace vec = hsm::agent::vector;
        struct Keep
        {
            std::unique_ptr<vec::ServiceManager> scm;
            std::unique_ptr<vec::LogsHostContext> context;
        };
        auto keep = std::make_shared<Keep>();
        keep->scm = vec::MakeWindowsServiceManager();
        const vec::VectorLayout layout = vec::DefaultVectorLayout(agent_exe);
        keep->context = std::make_unique<vec::LogsHostContext>(vec::LogsHostContext{ *keep->scm });
        keep->context->service_name = layout.service_name;

        WorkerDeps deps;
        deps.host = vec::MakeLogsHost(*keep->context);
        deps.layout_json = nlohmann::json{ { "programData", fs::path(ProgramDataDir()).u8string() },
                                           { "stateDir", layout.state_dir.u8string() },
                                           { "vectorBin", layout.Executable().u8string() } }
                               .dump();
        deps.handover_file = layout.HandoverFile();
        deps.prepare = [layout](std::string& error) {
            return vec::PrepareVectorState(layout.state_dir, layout.service_name, error);
        };
        // The worker is made below; the fetch's cancel check reads it then.
        auto self = std::make_shared<ProductLogsWorker*>(nullptr);
        deps.fetch = [collector, self] {
            return FetchThroughCollector(collector, [self] { return *self != nullptr && (*self)->StopRequested(); });
        };
        deps.make_sink = [collector, log](const SensorTable& table) { return MakeCollectorSink(collector, table, log); };
        deps.log = log;
        deps.keep_alive = keep;
        if (key_check != nullptr)
        {
            // The keys of other products (#2118 part 6a), each checked through a collector of its own, and the
            // products they serve shipped (part 6c-2), each fetched with its own key on a thread of its own.
            deps.other_products = std::make_shared<OtherProducts>(
                ProductKeysFile(), layout.HandoverFile().parent_path(), key_check->access_key,
                MakeCollectorKeyCheck(*key_check, [self] { return *self != nullptr && (*self)->StopRequested(); }),
                MakeCollectorConfigurationFetch(*key_check), log);
        }
        auto worker = std::make_unique<ProductLogsWorker>(std::move(deps));
        *self = worker.get();
        return worker;
    }
} // namespace hsm::agent::logs
