#include "hsm_collector/hsm_collector.h"
#include "hsm_collector/hsm_collector.hpp"
#include "../src/cpu_top.hpp"
#include "../src/disk_prediction.hpp"
#include "../src/hsm_http_endpoints.hpp"
#include "../src/hsm_http_retry.hpp"
#include "../src/proc_metrics.hpp"
#include "../src/tcp_connection_stats.hpp"
#include <iostream>
#include <fstream>
#include <filesystem>
#include <algorithm>
#include <atomic>
#include <cctype>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <functional>
#include <limits>
#include <iterator>
#include <map>
#include <memory>
#include <mutex>
#include <random>
#include <set>
#include <sstream>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#if defined(HSM_COLLECTOR_HTTP)
#include "../src/hsm_http_transport.hpp"
#include "../src/hsm_reconnect_backoff.hpp"
#include "../src/hsm_session_transport.hpp"
#include "../src/hsm_ws_connection.hpp"
#include "http_capture_server.hpp"
#include "ws_test_server.hpp"
#include <nlohmann/json.hpp>
#endif

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_LARGE_FILES)
// The large file verbs of the conformance driver (#1887): the scripted file side and the uploader's test seams.
#include "../src/large_files/hsm_file_connection.hpp"
#include "../src/large_files/hsm_large_file_test_seams.hpp"
#include "file_server_script.hpp"
#if defined(_WIN32)
#include <windows.h>
#else
#include <fcntl.h>
#include <sys/stat.h>
#endif
#endif

// Test-only seam (defined in hsm_collector.cpp, deliberately not in the public header): drive
// the scheduler's injectable clock from the native unit tests (issue #1095 §13).
extern "C" void hsm_collector_test_install_manual_clock(hsm_collector_t* collector, int64_t base_ms);
extern "C" void hsm_collector_test_advance_clock_ms(hsm_collector_t* collector, int64_t delta_ms);
extern "C" void hsm_collector_test_log_error(hsm_collector_t* collector, const char* message);
extern "C" int32_t hsm_collector_test_hung_send_count(hsm_collector_t* collector);
extern "C" int64_t hsm_collector_test_requeue_dropped_total(hsm_collector_t* collector);
// #1751, the stop drain scenarios: what the injected sender does with every send (0 up, 1 down,
// 2 hung), the hang that ends with the cancellation of a parked send, and the sends started so far.
extern "C" void hsm_collector_test_set_send_mode(hsm_collector_t* collector, int32_t mode);
extern "C" void hsm_collector_test_set_send_hang_until_cancelled(hsm_collector_t* collector);
extern "C" int64_t hsm_collector_test_send_attempt_count(hsm_collector_t* collector);
// #1752: the period the TCP connection failure rate sensor will sample with (0 = not enabled).
extern "C" int32_t hsm_collector_test_tcp_failure_rate_period_ms(hsm_collector_t* collector);
#if defined(HSM_COLLECTOR_HTTP)
// Live-path seam (#1097): swap the recording sender for the libcurl transport before Start.
extern "C" void hsm_collector_test_install_http_sender(hsm_collector_t* collector);
#endif
// Real-wire serializers (#1096): exercised directly from the unit tests.
extern "C" const char* hsm_collector_test_iso_from_unix_ms(int64_t unix_ms);
extern "C" const char* hsm_collector_test_timespan_c_format(int64_t ticks);
extern "C" const char* hsm_collector_test_wire_value_json(
    int32_t type,
    const char* value_json,
    const char* comment,
    int comment_is_null,
    int32_t status,
    int64_t time_ms,
    const char* path);
extern "C" const char* hsm_collector_test_wire_bar_json(
    int is_int,
    double min,
    double max,
    double total_sum,
    double first,
    double last,
    int32_t count,
    int precision,
    double welford_m2,
    int stddev_unknown,
    int64_t open_ms,
    int64_t close_ms,
    int64_t time_ms,
    const char* path);
extern "C" const char* hsm_collector_test_wire_file_json(
    const char* extension,
    const char* name,
    const char* content,
    const char* comment,
    int comment_is_null,
    int32_t status,
    int64_t time_ms,
    const char* path);
extern "C" const char* hsm_collector_test_wire_registration_json(
    int32_t type,
    int64_t ttl_ms,
    int32_t unit,
    int has_description,
    const char* description,
    int has_enum,
    int32_t enum_key,
    const char* enum_value,
    const char* enum_description,
    int32_t enum_color,
    const char* path);
extern "C" const char* hsm_sensor_test_wire_registration_json(hsm_sensor_t* sensor);
#if defined(HSM_COLLECTOR_HTTP)
extern "C" void hsm_collector_test_set_log_folder_retry(hsm_collector_t* collector, int64_t first_ms, int64_t max_ms);
extern "C" void hsm_collector_test_hold_log_folder_report(hsm_collector_t* collector);
extern "C" int64_t hsm_collector_test_log_folder_retry_delay_ms(hsm_collector_t* collector, int failures);
#endif
extern "C" const char* hsm_collector_test_wire_log_folder_json(const char* computer_name, const char* module, const char* folder);
extern "C" const char* hsm_collector_test_wire_log_folder_kinds_json(
    const char* computer_name, const char* module, const char* folder, const hsm_log_kind_t* kinds, size_t kind_count);
extern "C" const char* hsm_alert_test_wire_json(hsm_alert_t* alert);
extern "C" const char* hsm_collector_test_default_sensor_wire_json(
    int32_t id,
    const char* process_name,
    const char* disk_letter);
extern "C" int32_t hsm_collector_test_metric_source_binds(hsm_collector_t* collector, const char* sensor_path);
extern "C" int32_t hsm_collector_test_drive_metric_source(
    hsm_collector_t* collector,
    const char* sensor_path,
    int32_t max_reads,
    double* out_values,
    int32_t* out_recreated);
extern "C" hsm_result_t hsm_collector_test_create_metric_timespan_sensor(
    hsm_collector_t* collector,
    const char* path,
    int64_t post_period_ms,
    hsm_sensor_t** out_sensor);
extern "C" hsm_result_t hsm_collector_test_create_sampled_bar_sensor(
    hsm_collector_t* collector,
    const char* path,
    int32_t is_int,
    int64_t bar_period_ms,
    int64_t bar_tick_ms,
    int64_t post_period_ms,
    int32_t precision,
    hsm_sensor_t** out_sensor);
extern "C" const char* hsm_collector_test_merge_registration_json(
    int proto_is_computer,
    int64_t proto_ttl_ms,
    const char* proto_description,
    int64_t custom_ttl_ms,
    const char* custom_description,
    int custom_has_description,
    const char* path);

// The table sensor verbs of the conformance corpus and the table tests live in hsm_table_pipeline_tests.cpp (#1848).
struct TableConformanceState;
std::shared_ptr<TableConformanceState> NewTableConformanceState();
void PrepareTableConformanceCollector(TableConformanceState& state, hsm_collector_t* collector, bool with_channel);
bool ExecuteTableConformanceStep(TableConformanceState& state, hsm_collector_t* collector, const std::vector<std::string>& step);
#if defined(HSM_COLLECTOR_HTTP)
namespace hsm::test
{
    class WebSocketTestServer;
}
// The scripted session server takes the table connection of a session collector (#1848 part 4).
void PrepareTableConformanceSession(TableConformanceState& state, hsm_collector_t* collector, hsm::test::WebSocketTestServer& server);
#endif
const std::map<std::string, std::function<void(const std::string&)>>& TablePipelineTests();

namespace
{
    void Require(bool condition, const char* message)
    {
        if (!condition)
            throw std::runtime_error(message);
    }

    void Contains(const std::string& value, const std::string& expected)
    {
        if (value.find(expected) == std::string::npos)
            throw std::runtime_error("Expected substring not found: " + expected + "\nActual: " + value);
    }

    void NotContains(const std::string& value, const std::string& unexpected)
    {
        if (value.find(unexpected) != std::string::npos)
            throw std::runtime_error("Unexpected substring found: " + unexpected + "\nActual: " + value);
    }

    hsm_collector_options_t TestOptions()
    {
        hsm_collector_options_t options{};
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.port = 443;
        options.module = "conformance-module";
        options.computer_name = "conformance-host";
        // The managed package/period defaults dispatch every 15 s; the corpus needs fast
        // dispatch, so the harness sets the small test values explicitly (matching the C#
        // CollectorConformanceTests harness). create_collector_with_limits overrides these.
        options.max_values_in_package = 50;
        options.package_collect_period_ms = 20;
        return options;
    }

    struct CollectorHandle
    {
        hsm_collector_t* value = nullptr;

        CollectorHandle() = default;

        explicit CollectorHandle(hsm_collector_t* handle)
            : value(handle)
        {
        }

        CollectorHandle(const CollectorHandle&) = delete;
        CollectorHandle& operator=(const CollectorHandle&) = delete;

        CollectorHandle(CollectorHandle&& other) noexcept
            : value(std::exchange(other.value, nullptr))
        {
        }

        CollectorHandle& operator=(CollectorHandle&& other) noexcept
        {
            if (this != &other)
            {
                hsm_collector_destroy(value);
                value = std::exchange(other.value, nullptr);
            }

            return *this;
        }

        ~CollectorHandle()
        {
            hsm_collector_destroy(value);
        }
    };

    struct SensorHandle
    {
        hsm_sensor_t* value = nullptr;

        SensorHandle() = default;

        explicit SensorHandle(hsm_sensor_t* handle)
            : value(handle)
        {
        }

        SensorHandle(const SensorHandle&) = delete;
        SensorHandle& operator=(const SensorHandle&) = delete;

        SensorHandle(SensorHandle&& other) noexcept
            : value(std::exchange(other.value, nullptr))
        {
        }

        SensorHandle& operator=(SensorHandle&& other) noexcept
        {
            if (this != &other)
            {
                hsm_sensor_release(value);
                value = std::exchange(other.value, nullptr);
            }

            return *this;
        }

        ~SensorHandle()
        {
            hsm_sensor_release(value);
        }
    };

    CollectorHandle CreateCollector()
    {
        CollectorHandle collector;
        auto options = TestOptions();

        Require(hsm_collector_create(&options, &collector.value) == HSM_RESULT_OK, "collector create failed");

        return collector;
    }

    CollectorHandle CreateCollector(const hsm_collector_options_t& options)
    {
        CollectorHandle collector;

        Require(hsm_collector_create(&options, &collector.value) == HSM_RESULT_OK, "collector create failed");

        return collector;
    }

    SensorHandle CreateIntSensor(hsm_collector_t* collector, const char* path)
    {
        SensorHandle sensor;

        Require(hsm_collector_create_int_sensor(collector, path, &sensor.value) == HSM_RESULT_OK, "sensor create failed");

        return sensor;
    }

    SensorHandle CreateBoolSensor(hsm_collector_t* collector, const char* path)
    {
        SensorHandle sensor;

        Require(hsm_collector_create_bool_sensor(collector, path, &sensor.value) == HSM_RESULT_OK, "bool sensor create failed");

        return sensor;
    }

    SensorHandle CreateDoubleSensor(hsm_collector_t* collector, const char* path)
    {
        SensorHandle sensor;

        Require(hsm_collector_create_double_sensor(collector, path, &sensor.value) == HSM_RESULT_OK, "double sensor create failed");

        return sensor;
    }

    SensorHandle CreateStringSensor(hsm_collector_t* collector, const char* path)
    {
        SensorHandle sensor;

        Require(hsm_collector_create_string_sensor(collector, path, &sensor.value) == HSM_RESULT_OK, "string sensor create failed");

        return sensor;
    }

    SensorHandle CreateEnumSensor(hsm_collector_t* collector, const char* path)
    {
        SensorHandle sensor;

        Require(hsm_collector_create_enum_sensor(collector, path, &sensor.value) == HSM_RESULT_OK, "enum sensor create failed");

        return sensor;
    }

    SensorHandle CreateLastIntSensor(hsm_collector_t* collector, const char* path, int default_value)
    {
        SensorHandle sensor;

        Require(
            hsm_collector_create_last_value_int_sensor(collector, path, default_value, &sensor.value) == HSM_RESULT_OK,
            "last int sensor create failed");

        return sensor;
    }

    SensorHandle CreateLastBoolSensor(hsm_collector_t* collector, const char* path, bool default_value)
    {
        SensorHandle sensor;

        Require(
            hsm_collector_create_last_value_bool_sensor(collector, path, default_value, &sensor.value) == HSM_RESULT_OK,
            "last bool sensor create failed");

        return sensor;
    }

    SensorHandle CreateLastDoubleSensor(hsm_collector_t* collector, const char* path, double default_value)
    {
        SensorHandle sensor;

        Require(
            hsm_collector_create_last_value_double_sensor(collector, path, default_value, &sensor.value) == HSM_RESULT_OK,
            "last double sensor create failed");

        return sensor;
    }

    SensorHandle CreateLastStringSensor(hsm_collector_t* collector, const char* path, const char* default_value)
    {
        SensorHandle sensor;

        Require(
            hsm_collector_create_last_value_string_sensor(collector, path, default_value, &sensor.value) == HSM_RESULT_OK,
            "last string sensor create failed");

        return sensor;
    }

    std::string SentJson(hsm_collector_t* collector, size_t index)
    {
        const char* json = nullptr;

        Require(hsm_collector_get_sent_json(collector, index, &json) == HSM_RESULT_OK, "payload lookup failed");

        return std::string{ json };
    }

    // Dispatch is asynchronous (worker thread + collect period), so count asserts poll with a
    // deadline — exact-equality semantics matching the C# harness's WaitForCountAsync.
    bool WaitForSentCountEquals(hsm_collector_t* collector, size_t expected, int timeout_ms = 2000)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);

        while (std::chrono::steady_clock::now() < deadline)
        {
            if (hsm_collector_sent_count(collector) == expected)
                return true;

            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }

        return hsm_collector_sent_count(collector) == expected;
    }

    bool WaitForSentCountAtLeast(hsm_collector_t* collector, size_t minimum, int timeout_ms)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);

        while (std::chrono::steady_clock::now() < deadline)
        {
            if (hsm_collector_sent_count(collector) >= minimum)
                return true;

            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }

        return hsm_collector_sent_count(collector) >= minimum;
    }

    std::string WaitForFirstPayload(hsm_collector_t* collector)
    {
        Require(WaitForSentCountEquals(collector, 1), "payload was not dispatched in time");
        return SentJson(collector, 0);
    }

    bool WaitForRegistrationCountEquals(hsm_collector_t* collector, size_t expected, int timeout_ms = 2000)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);

        while (std::chrono::steady_clock::now() < deadline)
        {
            if (hsm_collector_registration_count(collector) == expected)
                return true;

            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }

        return hsm_collector_registration_count(collector) == expected;
    }

    std::string RegistrationJson(hsm_collector_t* collector, size_t index)
    {
        const char* json = nullptr;
        Require(
            hsm_collector_get_registration_json(collector, index, &json) == HSM_RESULT_OK && json != nullptr,
            "registration json was not found");
        return json;
    }

    // The log folder reports recorded so far (#2118 part 4), polled like the registrations.
    bool WaitForLogFolderReportCountEquals(hsm_collector_t* collector, size_t expected, int timeout_ms)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
        while (std::chrono::steady_clock::now() < deadline)
        {
            if (hsm_collector_log_folder_report_count(collector) == expected)
                return true;

            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }

        return hsm_collector_log_folder_report_count(collector) == expected;
    }

    std::string LogFolderReportJson(hsm_collector_t* collector, size_t index)
    {
        const char* json = nullptr;
        Require(
            hsm_collector_get_log_folder_report_json(collector, index, &json) == HSM_RESULT_OK && json != nullptr,
            "log folder report json was not found");
        return json;
    }

    std::string NumberFieldFromPayload(const std::string& payload, const std::string& field)
    {
        const auto key = "\"" + field + "\":";
        const auto start = payload.find(key);
        Require(start != std::string::npos, ("payload should include field " + field + "\nActual: " + payload).c_str());

        const auto value_start = start + key.size();
        const auto end = payload.find_first_of(",}", value_start);
        Require(end != std::string::npos, "payload field should be terminated");

        return payload.substr(value_start, end - value_start);
    }

    bool IsBarPayload(const std::string& payload)
    {
        return payload.find("\"OpenTimeMs\":") != std::string::npos;
    }

    std::string CommentFromPayload(const std::string& payload)
    {
        const std::string prefix = "\"Comment\":\"";
        const auto start = payload.find(prefix);
        Require(start != std::string::npos, "payload should include Comment");

        const auto value_start = start + prefix.size();
        const auto end = payload.find('"', value_start);
        Require(end != std::string::npos, "payload Comment should be closed");

        return payload.substr(value_start, end - value_start);
    }

    // "<prefix>: dd/MM/yyyy HH:mm:ss" — the lifecycle-marker comment shape managed
    // ProductVersionSensor renders with SensorBase.DefaultTimeFormat (#1433). Only the layout is
    // pinned; the instant itself is wall-clock and never compared across implementations.
    bool IsTimeMarkerComment(const std::string& comment, const std::string& prefix)
    {
        const std::string head = prefix + ": ";
        const std::string layout = "dd/MM/yyyy HH:mm:ss";

        if (comment.size() != head.size() + layout.size() || comment.compare(0, head.size(), head) != 0)
            return false;

        for (size_t i = 0; i < layout.size(); ++i)
        {
            const char actual = comment[head.size() + i];
            const bool digit_expected = layout[i] != '/' && layout[i] != ':' && layout[i] != ' ';

            if (digit_expected ? (actual < '0' || actual > '9') : actual != layout[i])
                return false;
        }

        return true;
    }

    // Every captured payload whose text contains `path_fragment`, in delivery order.
    std::vector<std::string> PayloadsForPath(hsm_collector_t* collector, const std::string& path_fragment)
    {
        std::vector<std::string> matches;
        const auto count = hsm_collector_sent_count(collector);

        for (size_t index = 0; index < count; ++index)
        {
            auto payload = SentJson(collector, index);
            if (payload.find(path_fragment) != std::string::npos)
                matches.push_back(std::move(payload));
        }

        return matches;
    }

    std::vector<std::string> SplitBy(const std::string& text, char separator)
    {
        std::vector<std::string> parts;
        std::string part;
        std::istringstream input(text);

        while (std::getline(input, part, separator))
            parts.push_back(part);

        return parts;
    }

    std::vector<std::string> SplitLine(const std::string& line)
    {
        return SplitBy(line, '|');
    }

    int ToInt(const std::string& value)
    {
        return std::stoi(value);
    }

    bool ToBool(const std::string& value)
    {
        if (value == "true" || value == "True")
            return true;
        if (value == "false" || value == "False")
            return false;

        throw std::runtime_error("Unknown bool: " + value);
    }

    double ToDouble(const std::string& value)
    {
        if (value == "NaN")
            return std::numeric_limits<double>::quiet_NaN();
        if (value == "Infinity")
            return std::numeric_limits<double>::infinity();
        if (value == "-Infinity")
            return -std::numeric_limits<double>::infinity();

        return std::stod(value);
    }

    hsm_sensor_status_t ToStatus(const std::string& value)
    {
        if (value == "OffTime")
            return HSM_SENSOR_STATUS_OFF_TIME;
        if (value == "Ok")
            return HSM_SENSOR_STATUS_OK;
        if (value == "Warning")
            return HSM_SENSOR_STATUS_WARNING;
        if (value == "Error")
            return HSM_SENSOR_STATUS_ERROR;

        throw std::runtime_error("Unknown status: " + value);
    }

    hsm_sensor_status_t ToRawStatus(const std::string& value)
    {
        return static_cast<hsm_sensor_status_t>(std::stoi(value));
    }

    std::string ExpandTextToken(const std::string& value)
    {
        const std::string repeat_prefix = "repeat:";
        if (value.rfind(repeat_prefix, 0) != 0)
        {
            if (value == "token:json-special")
                return "quote\"slash\\tab\tnewline\n";
            if (value == "token:control-01")
                return std::string("a") + static_cast<char>(0x01) + "b";
            if (value == "token:control-02")
                return std::string("path") + static_cast<char>(0x02) + "part";
            if (value == "token:control-1f")
                return std::string("bad") + static_cast<char>(0x1f) + "comment";
            if (value == "token:blank")
                return " \t ";
            if (value == "token:null")
                return std::string{};

            return value;
        }

        const auto char_start = repeat_prefix.size();
        const auto separator = value.find(':', char_start);
        Require(separator != std::string::npos && separator > char_start, "repeat token should include a character and count");

        const auto ch = value[char_start];
        const auto count = static_cast<size_t>(std::stoul(value.substr(separator + 1)));
        return std::string(count, ch);
    }

    // create_disk_prediction_sensor (#1426): the production prediction math (disk_prediction.hpp)
    // fed by a SCRIPTED free-space series, so a fixture's timeline rather than the host's disk
    // decides what the sensor posts. Free space falls linearly with elapsed time — a function of the
    // clock, not of the call count, so the two drivers see the same drain even though they read the
    // source a different number of times. Touched only by the scheduler thread after Start.
    class ScriptedDiskPrediction
    {
    public:
        ScriptedDiskPrediction(long long calibration_requests, long long refresh_period_ms, double start, double drain_per_second)
            : prediction_(calibration_requests), refresh_period_ms_(refresh_period_ms), start_(start), drain_per_second_(drain_per_second), created_ms_(NowMs())
        {
            // The Start seed, mirroring managed StartAsync and the production factories'
            // SeedDiskPrediction (#1445). Without it this driver would spend its first refresh
            // establishing the baseline and run a whole sampling period behind the managed driver,
            // which is exactly the regression the platform seed exists to prevent - and the corpus
            // could not see it.
            prediction_.Sample(FreeSpace(created_ms_), 0.0);
            last_ms_ = created_ms_;
            has_last_ = true;
        }

        long long RefreshPeriodMs() const { return refresh_period_ms_; }

        void Refresh()
        {
            const auto now = NowMs();
            const double elapsed = has_last_ ? static_cast<double>(now - last_ms_) / 1000.0 : 0.0;
            prediction_.Sample(FreeSpace(now), elapsed);
            last_ms_ = now;
            has_last_ = true;
        }

        hsm_metric_read_t Read(hsm_metric_sample_t* sample)
        {
            const auto post = prediction_.NextPost(FreeSpace(NowMs()));
            comment_ = post.comment;

            sample->kind = HSM_METRIC_VALUE_TIMESPAN_MS;
            sample->timespan_ms = post.value_ms;
            sample->status = post.status;
            sample->comment = comment_.c_str();
            return HSM_METRIC_READ_OK;
        }

    private:
        static long long NowMs()
        {
            return std::chrono::duration_cast<std::chrono::milliseconds>(
                       std::chrono::steady_clock::now().time_since_epoch())
                .count();
        }

        double FreeSpace(long long now_ms) const
        {
            const double elapsed = static_cast<double>(now_ms - created_ms_) / 1000.0;
            const double free_space = start_ - drain_per_second_ * elapsed;
            return free_space > 0.0 ? free_space : 0.0;
        }

        hsm::collector::DiskSpacePrediction prediction_;
        long long refresh_period_ms_;
        double start_;
        double drain_per_second_;
        long long created_ms_;
        long long last_ms_ = 0;
        bool has_last_ = false;
        std::string comment_;
    };

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_LARGE_FILES)
    // The large files of a case of large_file_contract.hsmtest (#1887): its own folders (removed at the end of the
    // case), the file side of its scripted session server, and the handles of its hand-overs and watches (released
    // after the collector is destroyed, or at large_file_restart).
    struct LargeFileConformanceState
    {
        std::filesystem::path root;
        std::shared_ptr<hsm::test::FileServerScript> script;
        // The create_collector_on_session step of the case, repeated by large_file_restart.
        std::vector<std::string> session_step;
        // The latest hand-over of every file name, and every hand-over handle of the collector.
        std::map<std::string, hsm_large_file_t*> handed;
        std::vector<hsm_large_file_t*> handles;
        // In creation order (index 0 = the first watch).
        std::vector<hsm_large_file_watch_t*> watches;

        LargeFileConformanceState() = default;
        LargeFileConformanceState(const LargeFileConformanceState&) = delete;
        LargeFileConformanceState& operator=(const LargeFileConformanceState&) = delete;

        ~LargeFileConformanceState()
        {
            ReleaseHandles();
            if (!root.empty())
            {
                std::error_code ignored;
                std::filesystem::remove_all(root, ignored);
            }
        }

        void ReleaseHandles()
        {
            for (auto* file : handles)
                hsm_large_file_release(file);
            handles.clear();
            handed.clear();
            for (auto* watch : watches)
                hsm_large_file_watch_release(watch);
            watches.clear();
        }

        void EnsureRoot()
        {
            if (!root.empty())
                return;
            std::random_device random;
            root = std::filesystem::temp_directory_path() / ("hsm-conformance-large-" + std::to_string(random()) + "-" + std::to_string(random()));
            std::filesystem::create_directories(Files());
            std::filesystem::create_directories(Data());
        }

        std::filesystem::path Files() const { return root / "files"; }
        std::filesystem::path Data() const { return root / "data"; }
    };
#endif

    struct ConformanceState
    {
        // The fixture is large_file_*.hsmtest (#1887): its session server takes the file connection instead of
        // the table connection. Set by RunConformanceContract.
        bool large_file_fixture = false;

        std::vector<SensorHandle> sensors;

        struct MixedInstantSet
        {
            size_t bool_index;
            size_t int_index;
            size_t double_index;
            size_t string_index;
            size_t enum_index;
        };

        std::vector<MixedInstantSet> mixed_sets;

        // Keeps function-sensor constants alive for the lifetime of the case (the C API stores
        // the raw user_data pointer). MUST be destroyed AFTER the collector: the scheduler keeps
        // invoking the function callback (which reads this user_data) until the collector is
        // destroyed, so the collector is declared LAST here — members destruct in reverse
        // declaration order, so the collector (and its scheduler-worker join) tears down first,
        // before these constants are freed. (TSan caught the reverse order as a use-after-free.)
        std::vector<std::unique_ptr<int32_t>> function_constants;

        // Alert builder mirror (numeric enum args). The handles are owned by the collector, so
        // these are non-owning raw pointers valid until the collector is destroyed.
        hsm_alert_t* current_alert = nullptr;
        std::vector<hsm_alert_t*> pending_alerts;

        // create_sampled_*_bar_sensor (#1428): per-path sample counters read by the metric-source
        // factory (the n-th sample of a sensor is n). Declared before the collector for the same
        // lifetime reason as function_constants — the scheduler reads them until it is joined.
        std::vector<std::pair<std::string, std::unique_ptr<std::atomic<int>>>> sampled_counters;

        // create_failing_metric_sensor (#1426): a source whose every read fails with this message.
        // Same lifetime rule as sampled_counters.
        std::vector<std::pair<std::string, std::unique_ptr<std::string>>> failing_sources;

        // create_disk_prediction_sensor (#1426): the real prediction math (disk_prediction.hpp) over a
        // scripted free-space series, so the fixture's timeline — not the host's disk — decides what
        // is posted. Same lifetime rule as sampled_counters.
        std::vector<std::pair<std::string, std::unique_ptr<ScriptedDiskPrediction>>> prediction_sources;

#if defined(HSM_COLLECTOR_HTTP)
        // The scripted session server of a session case (create_collector_on_session and the
        // session_server_* verbs). Declared before the collector, so it is destroyed after it:
        // the collector's stop closes the session against a server that is still there.
        std::unique_ptr<hsm::test::WebSocketTestServer> session_server;

        // The recording server of a create_collector_sending_registrations case (#1751): the
        // collector of such a case sends over the HTTP transport, and this server is its sender.
        // Declared before the collector for the same reason as the session server.
        std::unique_ptr<hsm::test::HttpRecordingServer> send_record_server;

        // The server directives the collector of a session case handed to its host callback
        // (#1660 step 5), in order, written "verb:payload" ("verb" when the payload is empty).
        // Declared before the collector, which may call the callback until it is destroyed.
        struct DirectiveLog
        {
            std::mutex mutex;
            std::vector<std::string> received;
        };
        std::unique_ptr<DirectiveLog> directives;
#endif

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_LARGE_FILES)
        // Declared before the collector: its handles are released and its folders removed after the collector is
        // destroyed.
        std::unique_ptr<LargeFileConformanceState> large_files;
#endif

        // The table sensors of the case and the recording table channel (#1848). Declared before the
        // collector, so its handles are released after the collector is destroyed: a handle may outlive it.
        std::shared_ptr<TableConformanceState> tables = NewTableConformanceState();

        CollectorHandle collector;
    };

    // (#1751) The kinds of send a fixture names (expect_send_attempts, expect_sends).
    const std::string& ParseSendKind(const std::string& kind)
    {
        if (kind != "value" && kind != "registration")
            throw std::runtime_error("unknown kind of send '" + kind + "': value or registration");
        return kind;
    }

    // (#1751) True when the sender of the case is the recording server of
    // create_collector_sending_registrations, not the in-memory sender of the collector.
    bool SendsToRecordingServer(const ConformanceState& state)
    {
#if defined(HSM_COLLECTOR_HTTP)
        return state.send_record_server != nullptr;
#else
        (void)state;
        return false;
#endif
    }

    // (#1751) Every send the collector of the case has started so far, by kind, in the order of
    // their start. The in-memory sender is sent batches of values only (files ride in them), so its
    // record is that many "value" entries. The recording server sees every request: a POST to
    // /commands is a registration send, one to /list or /file a value send; any other request is
    // listed by its path, so that it fails the comparison instead of passing for one of the two.
    std::vector<std::string> StartedSends(const ConformanceState& state)
    {
#if defined(HSM_COLLECTOR_HTTP)
        if (state.send_record_server)
        {
            std::vector<std::string> sends;
            for (const auto& request : state.send_record_server->Requests())
            {
                if (request.path == "/api/sensors/commands")
                    sends.emplace_back("registration");
                else if (request.path == "/api/sensors/list" || request.path == "/api/sensors/file")
                    sends.emplace_back("value");
                else
                    sends.push_back(request.path);
            }
            return sends;
        }
#endif
        return std::vector<std::string>(static_cast<size_t>(hsm_collector_test_send_attempt_count(state.collector.value)), "value");
    }

    std::string JoinSends(const std::vector<std::string>& sends)
    {
        std::string text;
        for (const auto& send : sends)
            text += (text.empty() ? "" : ", ") + send;
        return "[" + text + "]";
    }

#if defined(HSM_COLLECTOR_HTTP)
    // The scripted session server of a case, created by the first verb that needs it.
    hsm::test::WebSocketTestServer& SessionServer(ConformanceState& state)
    {
        if (!state.session_server)
        {
            hsm::test::WebSocketTestServer::Options options;
            options.session = true;
            // The table connection of the session (#1848 part 4) is a side connection of the same route; in a
            // large file fixture the file connection (#1887) is, and the server gets the file script.
            options.side_subprotocol = state.large_file_fixture ? "hsm.files.v1" : "hsm.tables.v1";
            // Elsewhere the server is older than large files: a file connection is refused with 404, so a file
            // value above a quarter of the frame goes in a list frame (ADR-0022 point 21).
            if (!state.large_file_fixture)
                options.unoffered_subprotocol = "hsm.files.v1";
            state.session_server = std::make_unique<hsm::test::WebSocketTestServer>(options);
#if defined(HSM_COLLECTOR_LARGE_FILES)
            if (state.large_file_fixture)
            {
                if (!state.large_files)
                    state.large_files = std::make_unique<LargeFileConformanceState>();
                state.large_files->script = std::make_shared<hsm::test::FileServerScript>();
                state.large_files->script->SetLimits(65536, 68719476736LL);
                state.session_server->EnableFileScript(state.large_files->script);
                // File connections are offered only after file_server_accept_upgrades; until then the server
                // refuses them with 404, as a server older than large files does.
                state.session_server->RefuseSideUpgradesWith(404);
            }
#endif
        }
        return *state.session_server;
    }

    // Re-checks until the condition holds or the timeout (seconds, as written in the fixture) runs
    // out; a timeout of 0 checks once.
    template <typename Condition>
    bool PollSession(Condition condition, const std::string& timeout_seconds)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(std::stoi(timeout_seconds));
        while (!condition())
        {
            if (std::chrono::steady_clock::now() >= deadline)
                return false;
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }
        return true;
    }

    bool SessionFrameIsOp(const std::string& frame, const std::string& op)
    {
        return frame.find("\"op\":\"" + op + "\"") != std::string::npos;
    }

    bool SessionRequestAccepted(const hsm::test::WebSocketTestServer::SessionRequest& request)
    {
        return request.status >= 200 && request.status < 300;
    }

    size_t SessionRequestsContaining(hsm::test::WebSocketTestServer& server, const std::string& op, const std::string& text, bool accepted_only)
    {
        size_t count = 0;
        for (const auto& request : server.SessionRequests())
        {
            if (accepted_only && !SessionRequestAccepted(request))
                continue;
            if (SessionFrameIsOp(request.frame, op) && request.frame.find(text) != std::string::npos)
                ++count;
        }
        return count;
    }

    // The int values of the delivered list frames, read from the wire: an int value is written
    // {"Type":1,"Value":N,...} by both collectors.
    std::vector<long long> SessionDeliveredInts(hsm::test::WebSocketTestServer& server)
    {
        static const std::string kIntValue = "{\"Type\":1,\"Value\":";
        std::vector<long long> values;
        for (const auto& request : server.SessionRequests())
        {
            if (!SessionRequestAccepted(request) || !SessionFrameIsOp(request.frame, "list"))
                continue;
            for (size_t at = request.frame.find(kIntValue); at != std::string::npos; at = request.frame.find(kIntValue, at + 1))
            {
                size_t end = at + kIntValue.size();
                const size_t start = end;
                if (end < request.frame.size() && request.frame[end] == '-')
                    ++end;
                while (end < request.frame.size() && request.frame[end] >= '0' && request.frame[end] <= '9')
                    ++end;
                if (end > start)
                    values.push_back(std::stoll(request.frame.substr(start, end - start)));
            }
        }
        return values;
    }
#endif

    // The same rule for a log folder report index (expect_log_folder_report_contains, #2118 part 4).
    size_t ResolveLogFolderReportIndex(ConformanceState& state, const std::string& token)
    {
        const auto count = static_cast<long long>(hsm_collector_log_folder_report_count(state.collector.value));
        long long index = std::stoll(token);
        if (index < 0)
            index += count;

        Require(index >= 0 && index < count, "log folder report index out of range");
        return static_cast<size_t>(index);
    }

    // A fixture payload index, where a NEGATIVE index counts back from the end (−1 = last) as the
    // DSL spec documents. A fixture whose tail length depends on scheduler timing can only address
    // the last payload.
    size_t ResolvePayloadIndex(ConformanceState& state, const std::string& token)
    {
        const auto count = static_cast<long long>(hsm_collector_sent_count(state.collector.value));
        long long index = std::stoll(token);
        if (index < 0)
            index += count;

        Require(index >= 0 && index < count, "payload index out of range");
        return static_cast<size_t>(index);
    }

    // The same rule for a registration index (expect_registration_contains).
    size_t ResolveRegistrationIndex(ConformanceState& state, const std::string& token)
    {
        const auto count = static_cast<long long>(hsm_collector_registration_count(state.collector.value));
        long long index = std::stoll(token);
        if (index < 0)
            index += count;

        Require(index >= 0 && index < count, "registration index out of range");
        return static_cast<size_t>(index);
    }

    hsm_metric_read_t SampledBarCounterRead(void* user_data, hsm_metric_sample_t* sample)
    {
        sample->double_value = static_cast<double>(++*static_cast<std::atomic<int>*>(user_data));
        return HSM_METRIC_READ_OK;
    }

    void SampledBarCounterDispose(void*) {}

    // Every read fails with the fixture's message, and the source stays usable — the /proc case.
    hsm_metric_read_t FailingSourceRead(void* user_data, hsm_metric_sample_t* sample)
    {
        sample->error = static_cast<const std::string*>(user_data)->c_str();
        return HSM_METRIC_READ_SAMPLE_ERROR;
    }

    void ScriptedDispose(void*) {}

    hsm_metric_read_t DiskPredictionRefresh(void* user_data, hsm_metric_sample_t* /*sample*/)
    {
        static_cast<ScriptedDiskPrediction*>(user_data)->Refresh();
        return HSM_METRIC_READ_NO_VALUE;
    }

    hsm_metric_read_t DiskPredictionRead(void* user_data, hsm_metric_sample_t* sample)
    {
        return static_cast<ScriptedDiskPrediction*>(user_data)->Read(sample);
    }

    // Binds the paths created by the metric-driven create_* verbs (matched by suffix: the collector
    // passes the full computer/module-prefixed path); every other metric candidate stays unbound.
    int ConformanceMetricFactory(void* factory_user_data, const char* sensor_path, hsm_metric_source_t* out_source)
    {
        auto* state = static_cast<ConformanceState*>(factory_user_data);
        const std::string full(sensor_path != nullptr ? sensor_path : "");

        const auto matches = [&full](const std::string& tail) {
            return full.size() >= tail.size() && full.compare(full.size() - tail.size(), tail.size(), tail) == 0;
        };

        for (auto& entry : state->sampled_counters)
        {
            if (matches(entry.first))
            {
                out_source->read_sample = &SampledBarCounterRead;
                out_source->dispose = &SampledBarCounterDispose;
                out_source->user_data = entry.second.get();
                return 1;
            }
        }

        for (auto& entry : state->failing_sources)
        {
            if (matches(entry.first))
            {
                out_source->read_sample = &FailingSourceRead;
                out_source->dispose = &ScriptedDispose;
                out_source->user_data = entry.second.get();
                return 1;
            }
        }

        for (auto& entry : state->prediction_sources)
        {
            if (matches(entry.first))
            {
                out_source->read_sample = &DiskPredictionRead;
                out_source->refresh = &DiskPredictionRefresh;
                out_source->refresh_period_ms = entry.second->RefreshPeriodMs();
                out_source->dispose = &ScriptedDispose;
                out_source->user_data = entry.second.get();
                return 1;
            }
        }

        return 0;
    }

    struct BarPayloadFields
    {
        long long open = 0;
        long long close = 0;
        long long count = 0;
        std::string first;
    };

    std::vector<BarPayloadFields> BarPayloadsInDeliveryOrder(hsm_collector_t* collector)
    {
        std::vector<BarPayloadFields> bars;
        const auto sent_count = hsm_collector_sent_count(collector);
        for (size_t index = 0; index < sent_count; ++index)
        {
            const auto payload = SentJson(collector, index);
            if (!IsBarPayload(payload))
                continue;

            BarPayloadFields bar;
            bar.open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));
            bar.close = std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs"));
            bar.count = std::stoll(NumberFieldFromPayload(payload, "Count"));
            bar.first = NumberFieldFromPayload(payload, "First");
            bars.push_back(std::move(bar));
        }
        return bars;
    }

    int32_t ConstantIntFunction(void* user_data)
    {
        return *static_cast<int32_t*>(user_data);
    }

    int32_t SumIntValuesFunction(const int32_t* values, int32_t count, void* /*user_data*/)
    {
        long long sum = 0;

        for (int32_t index = 0; index < count; ++index)
            sum += values[index];

        return static_cast<int32_t>(sum);
    }

    // Scans the numeric `"Value":` field of a payload; quoted (string/file) values don't parse
    // and are skipped by the caller.
    bool TryNumericValueFromPayload(const std::string& payload, double& out_value)
    {
        const std::string key = "\"Value\":";
        const auto start = payload.find(key);
        if (start == std::string::npos)
            return false;

        const auto value_start = start + key.size();
        if (value_start >= payload.size() || payload[value_start] == '"')
            return false;

        const auto end = payload.find_first_of(",}", value_start);
        if (end == std::string::npos)
            return false;

        try
        {
            out_value = std::stod(payload.substr(value_start, end - value_start));
            return true;
        }
        catch (const std::exception&)
        {
            return false;
        }
    }

    using StepsByCase = std::map<std::string, std::vector<std::vector<std::string>>>;

    StepsByCase ReadConformanceFile(const std::string& path)
    {
        std::ifstream input(path);
        if (!input)
            throw std::runtime_error("Cannot open conformance fixture: " + path);

        StepsByCase cases;
        std::string line;

        while (std::getline(input, line))
        {
            // Fixtures may be checked out with CRLF endings (git autocrlf on Windows);
            // std::getline keeps the '\r' on POSIX, which would corrupt the last field.
            if (!line.empty() && line.back() == '\r')
                line.pop_back();

            if (line.empty() || line[0] == '#')
                continue;

            auto parts = SplitLine(line);
            if (parts.size() < 2)
                throw std::runtime_error("Invalid conformance line: " + line);

            auto case_name = parts[0];
            parts.erase(parts.begin());
            cases[case_name].push_back(std::move(parts));
        }

        return cases;
    }

    // Map a stable fixture id name to a hsm_default_sensor_t (#1099). The same names are used by the
    // C# conformance driver so a default_sensors_*.hsmtest case runs against both.
    hsm_default_sensor_t DefaultSensorIdFromName(const std::string& name)
    {
        static const std::map<std::string, hsm_default_sensor_t> ids = {
            { "process_cpu", HSM_DEFAULT_PROCESS_CPU },
            { "process_memory", HSM_DEFAULT_PROCESS_MEMORY },
            { "process_thread_count", HSM_DEFAULT_PROCESS_THREAD_COUNT },
            { "process_threadpool_thread_count", HSM_DEFAULT_PROCESS_THREADPOOL_THREAD_COUNT },
            { "total_cpu", HSM_DEFAULT_TOTAL_CPU },
            { "free_ram", HSM_DEFAULT_FREE_RAM_MEMORY },
            { "free_disk_space", HSM_DEFAULT_FREE_DISK_SPACE },
            { "free_disk_space_prediction", HSM_DEFAULT_FREE_DISK_SPACE_PREDICTION },
            { "unix_free_disk_space", HSM_DEFAULT_UNIX_FREE_DISK_SPACE },
            { "unix_free_disk_space_prediction", HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION },
            { "active_disk_time", HSM_DEFAULT_ACTIVE_DISK_TIME },
            { "disk_queue_length", HSM_DEFAULT_DISK_QUEUE_LENGTH },
            { "disk_write_speed", HSM_DEFAULT_DISK_AVERAGE_WRITE_SPEED },
            { "windows_last_restart", HSM_DEFAULT_WINDOWS_LAST_RESTART },
            { "windows_install_date", HSM_DEFAULT_WINDOWS_INSTALL_DATE },
            { "windows_last_update", HSM_DEFAULT_WINDOWS_LAST_UPDATE },
            { "windows_version", HSM_DEFAULT_WINDOWS_VERSION },
            { "windows_app_error_logs", HSM_DEFAULT_WINDOWS_APPLICATION_ERROR_LOGS },
            { "windows_sys_error_logs", HSM_DEFAULT_WINDOWS_SYSTEM_ERROR_LOGS },
            { "windows_app_warning_logs", HSM_DEFAULT_WINDOWS_APPLICATION_WARNING_LOGS },
            { "windows_sys_warning_logs", HSM_DEFAULT_WINDOWS_SYSTEM_WARNING_LOGS },
            { "network_established", HSM_DEFAULT_NETWORK_CONNECTIONS_ESTABLISHED },
            { "network_failures", HSM_DEFAULT_NETWORK_CONNECTION_FAILURES },
            { "network_reset", HSM_DEFAULT_NETWORK_CONNECTIONS_RESET },
            { "network_interface_received", HSM_DEFAULT_NETWORK_INTERFACE_RECEIVED_MB_SEC },
            { "network_interface_sent", HSM_DEFAULT_NETWORK_INTERFACE_SENT_MB_SEC },
            { "collector_alive", HSM_DEFAULT_COLLECTOR_ALIVE },
            { "collector_version", HSM_DEFAULT_COLLECTOR_VERSION },
            { "collector_errors", HSM_DEFAULT_COLLECTOR_ERRORS },
            { "product_version", HSM_DEFAULT_PRODUCT_VERSION },
            { "service_status", HSM_DEFAULT_SERVICE_STATUS },
            { "queue_overflow", HSM_DEFAULT_QUEUE_OVERFLOW },
            { "queue_values_count", HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT },
            { "queue_process_time", HSM_DEFAULT_QUEUE_PACKAGE_PROCESS_TIME },
            { "queue_content_size", HSM_DEFAULT_QUEUE_PACKAGE_CONTENT_SIZE },
        };
        const auto it = ids.find(name);
        if (it == ids.end())
            throw std::runtime_error("Unknown default sensor id name: " + name);
        return it->second;
    }

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_LARGE_FILES)
    // ---- Large file values (#1887): the verbs of large_file_contract.hsmtest ----
    // The collector of a case runs on a manual clock that only the case moves: every wait of the uploader but
    // its idle one ("nothing to upload") advances it by what it waits for, so a server's retryAfter passes at
    // once; large_file_clock_advance and every poll of a waiting expect_* verb move it a second at a time, with
    // a scan of the watched folders after each second. A request the file script leaves unanswered ends its ack
    // wait when the script has decided so (the connection's ack-deadline seam). A poll only fails a case when
    // its timeout expires.

    void ExecuteConformanceStep(ConformanceState& state, const std::vector<std::string>& step);

    void RequireLarge(bool condition, const std::string& message)
    {
        if (!condition)
            throw std::runtime_error(message);
    }

    LargeFileConformanceState& LargeFilesOf(ConformanceState& state)
    {
        if (!state.large_files)
            state.large_files = std::make_unique<LargeFileConformanceState>();
        return *state.large_files;
    }

    hsm::test::FileServerScript& FileScriptOf(ConformanceState& state, const std::string& verb)
    {
        RequireLarge(state.large_files && state.large_files->script, verb + " needs the scripted session server of a large file fixture (create_collector_on_session)");
        return *state.large_files->script;
    }

    // The seeded content both drivers write: xorshift32 from the seed (1 for 0), the low byte of every new state.
    std::string LargeFileContent(std::size_t size, std::uint32_t seed)
    {
        std::uint32_t x = seed == 0 ? 1 : seed;
        std::string bytes(size, '\0');
        for (auto& byte : bytes)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            byte = static_cast<char>(x & 0xFF);
        }
        return bytes;
    }

    // "2026-11-25T10:00:00Z" to seconds since 1970 (UTC).
    std::int64_t LargeFileUnixSeconds(const std::string& text)
    {
        const auto number = [&text](std::size_t at, std::size_t count) {
            int value = 0;
            for (std::size_t i = at; i < at + count; ++i)
            {
                RequireLarge(i < text.size() && text[i] >= '0' && text[i] <= '9', "a time of the form 2026-11-25T10:00:00Z: " + text);
                value = value * 10 + (text[i] - '0');
            }
            return value;
        };
        RequireLarge(text.size() == 20 && text[4] == '-' && text[7] == '-' && text[10] == 'T' && text[13] == ':' && text[16] == ':' && text[19] == 'Z',
                     "a time of the form 2026-11-25T10:00:00Z: " + text);
        const int year = number(0, 4), month = number(5, 2), day = number(8, 2), hour = number(11, 2), minute = number(14, 2), second = number(17, 2);
        // Days since 1970-01-01 of a civil date (proleptic Gregorian, H. Hinnant's algorithm).
        const std::int64_t y = year - (month <= 2 ? 1 : 0);
        const std::int64_t era = (y >= 0 ? y : y - 399) / 400;
        const std::int64_t yoe = y - era * 400;
        const std::int64_t doy = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
        const std::int64_t doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        const std::int64_t days = era * 146097 + doe - 719468;
        return days * 86400 + hour * 3600 + minute * 60 + second;
    }

    // The modification time of a file in 100 ns ticks since 1970, read and written through the file's
    // attributes only: no conflict with the collector's open of the file, and nothing left open.
    bool LargeFileModifiedTicks(const std::filesystem::path& path, std::int64_t& ticks)
    {
#if defined(_WIN32)
        HANDLE handle = CreateFileW(path.wstring().c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                    FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return false;
        FILETIME written{};
        const bool ok = GetFileTime(handle, nullptr, nullptr, &written) != 0;
        CloseHandle(handle);
        const std::uint64_t value = (static_cast<std::uint64_t>(written.dwHighDateTime) << 32) | written.dwLowDateTime;
        ticks = static_cast<std::int64_t>(value) - 116444736000000000LL;
        return ok;
#else
        struct stat info{};
        if (stat(path.c_str(), &info) != 0)
            return false;
        ticks = static_cast<std::int64_t>(info.st_mtim.tv_sec) * 10000000 + info.st_mtim.tv_nsec / 100;
        return true;
#endif
    }

    bool SetLargeFileModifiedTicks(const std::filesystem::path& path, std::int64_t ticks)
    {
#if defined(_WIN32)
        HANDLE handle = CreateFileW(path.wstring().c_str(), FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                    FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return false;
        const std::uint64_t value = static_cast<std::uint64_t>(ticks + 116444736000000000LL);
        FILETIME written{};
        written.dwLowDateTime = static_cast<DWORD>(value & 0xFFFFFFFFu);
        written.dwHighDateTime = static_cast<DWORD>(value >> 32);
        const bool ok = SetFileTime(handle, nullptr, nullptr, &written) != 0;
        CloseHandle(handle);
        return ok;
#else
        struct timespec times[2]{};
        times[0].tv_nsec = UTIME_OMIT;
        times[1].tv_sec = static_cast<time_t>(ticks / 10000000);
        times[1].tv_nsec = static_cast<long>((ticks % 10000000) * 100);
        return utimensat(AT_FDCWD, path.c_str(), times, 0) == 0;
#endif
    }

    // One second of the case: the clock a second forward, then a scan of the watched folders. The pause lets
    // the uploader act on it; it decides nothing.
    void LargeFileTick(ConformanceState& state)
    {
        if (state.collector.value != nullptr)
        {
            hsm_collector_test_advance_clock_ms(state.collector.value, 1000);
            hsm::collector::large_files::test::ScanNow(state.collector.value);
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
    }

    // Polls `condition`, moving the case's clock a second between polls; false once `timeout_seconds` of wall
    // time ran out (0: one check).
    template <typename Condition>
    bool PollLargeFiles(ConformanceState& state, Condition condition, const std::string& timeout_seconds)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(std::stoi(timeout_seconds));
        while (!condition())
        {
            if (std::chrono::steady_clock::now() >= deadline)
                return false;
            LargeFileTick(state);
        }
        return true;
    }

    // What the file script saw, for the message of a failed expectation.
    std::string LargeFileServerLog(ConformanceState& state)
    {
        if (!state.large_files || !state.large_files->script)
            return "(no file server)";
        const auto& script = *state.large_files->script;
        std::string text = "begins:";
        for (const auto& begin : script.Begins())
            text += " " + begin.name + "=" + std::to_string(begin.status);
        text += "; pieces:";
        for (const auto& piece : script.Pieces())
            text += " " + std::to_string(piece.number) + "=" + std::to_string(piece.status);
        text += "; ends:";
        for (const auto& end : script.Ends())
            text += " " + std::to_string(end.status);
        text += "; discards:";
        for (const auto& discard : script.Discards())
            text += " " + std::to_string(discard.status);
        text += "; connections: " + std::to_string(script.Connections().size());
        return text;
    }

    hsm_large_file_result_t LargeFileResultOf(hsm_large_file_t* file)
    {
        hsm_large_file_result_t result{};
        result.struct_size = sizeof result;
        hsm_large_file_get_result(file, &result);
        return result;
    }

    std::string LargeFileReasonOf(hsm_large_file_t* file)
    {
        char buffer[1024] = {};
        hsm_large_file_reason(file, buffer, sizeof buffer);
        return buffer;
    }

    hsm_large_file_outcome_t ParseLargeFileOutcome(const std::string& text)
    {
        static const std::map<std::string, hsm_large_file_outcome_t> outcomes = {
            { "stored", HSM_LARGE_FILE_STORED },
            { "refused", HSM_LARGE_FILE_REFUSED },
            { "given_up", HSM_LARGE_FILE_GIVEN_UP },
            { "missing", HSM_LARGE_FILE_MISSING },
            { "unavailable", HSM_LARGE_FILE_UNAVAILABLE },
            { "cancelled", HSM_LARGE_FILE_CANCELLED },
        };
        const auto found = outcomes.find(text);
        RequireLarge(found != outcomes.end(), "unknown large file outcome '" + text + "'");
        return found->second;
    }

    hsm_large_file_watch_state_t ParseLargeFileWatchState(const std::string& text)
    {
        static const std::map<std::string, hsm_large_file_watch_state_t> states = {
            { "active", HSM_LARGE_FILE_WATCH_ACTIVE },
            { "unavailable", HSM_LARGE_FILE_WATCH_UNAVAILABLE },
            { "refused", HSM_LARGE_FILE_WATCH_REFUSED },
            { "disposed", HSM_LARGE_FILE_WATCH_STOPPED },
        };
        const auto found = states.find(text);
        RequireLarge(found != states.end(), "unknown large file watch state '" + text + "'");
        return found->second;
    }

    // An answer of a file_server_answer_*_next verb (the fixture's header lists them).
    hsm::test::FileScriptAnswer ParseFileServerAnswer(const std::string& text)
    {
        using Answer = hsm::test::FileScriptAnswer;
        const auto colon = text.find(':');
        const std::string kind = text.substr(0, colon);
        const std::string argument = colon == std::string::npos ? std::string() : text.substr(colon + 1);
        const std::string zero_upload = "00000000000000000000000000000000";
        if (kind == "real")
            return Answer::Default();
        if (kind == "stored")
            return Answer::WithStatus(200, -1,
                                      "{\"upload\":\"" + zero_upload + "\",\"state\":\"stored\",\"time\":\"" + hsm::test::FileServerScript::kStoredTime + "\"}");
        if (kind == "checking")
            return Answer::WithStatus(202, 1, "{\"upload\":\"" + zero_upload + "\",\"state\":\"checking\"}");
        if (kind == "no_room" || kind == "fault")
            return Answer::WithStatus(503, 1, {}, "scripted");
        if (kind == "busy")
            return Answer::WithStatus(409, 1, {}, "scripted");
        if (kind == "too_large")
            return Answer::WithStatus(413, -1, {}, "scripted");
        if (kind == "cannot_take")
            return Answer::WithStatus(422, -1, {}, "scripted");
        if (kind == "invalid")
            return Answer::WithStatus(400, -1, {}, "scripted");
        if (kind == "checksum_mismatch")
            return Answer::WithStatus(409, -1, "{\"next\":" + (argument.empty() ? std::string("0") : argument) + ",\"reason\":\"checksum mismatch\"}",
                                      "checksum mismatch");
        if (kind == "out_of_order")
            return Answer::WithStatus(409, -1, "{\"next\":" + argument + ",\"reason\":\"out of order\"}", "out of order");
        if (kind == "missing")
            return Answer::WithStatus(409, -1, "{\"next\":" + argument + ",\"reason\":\"pieces are missing\"}", "pieces are missing");
        if (kind == "discarded" || kind == "mismatch")
            return Answer::Discarded();
        if (kind == "drop")
            return Answer::Cut();
        if (kind == "drop_after_store")
            return Answer::CutAfterStore();
        if (kind == "silent")
            return Answer::NoAnswer();
        if (kind == "close")
            return Answer::CloseWith(ToInt(argument), "scripted");
        throw std::runtime_error("unknown file server answer '" + text + "'");
    }

    // A collector of a large file case: the case's data folder, the manual clock, the waits that move it, and
    // the ack-deadline seam of the file connection.
    void PrepareLargeFileCollector(ConformanceState& state)
    {
        auto& files = LargeFilesOf(state);
        files.EnsureRoot();
        hsm_collector_t* collector = state.collector.value;
        RequireLarge(hsm_collector_set_data_folder(collector, files.Data().u8string().c_str()) == HSM_RESULT_OK, "the data folder of the case");
        hsm_collector_test_install_manual_clock(collector, 1000000);
        hsm::collector::large_files::test::OnWait(collector, [collector](const std::string& what, std::int64_t ms) {
            if (what != "nothing to upload")
                hsm_collector_test_advance_clock_ms(collector, ms);
        });
        if (files.script)
        {
            hsm::test::FileServerScript* script = files.script.get();
            hsm::collector::large_files::test::AdjustConnection(collector, [script](hsm::collector::large_files::FileConnectionOptions& connection) {
                connection.ack_abandoned_for_tests = [script](std::int64_t id) { return script->Unanswered(id); };
            });
        }
    }

    void PrepareLargeFileConformanceSession(ConformanceState& state, const std::vector<std::string>& step)
    {
        LargeFilesOf(state).session_step = step;
        PrepareLargeFileCollector(state);
    }

    hsm_large_file_options_t LargeFileOptionsOf(const std::string& keep_or_delete)
    {
        RequireLarge(keep_or_delete == "keep" || keep_or_delete == "delete", "keep or delete, not '" + keep_or_delete + "'");
        auto options = hsm_large_file_options_default();
        options.keep_source = keep_or_delete == "keep" ? 1 : 0;
        return options;
    }

    bool ExecuteLargeFileConformanceStep(ConformanceState& state, const std::vector<std::string>& step)
    {
        const auto& action = step[0];
        const auto args = [&](std::size_t count) { RequireLarge(step.size() >= count + 1, action + " needs " + std::to_string(count) + " argument(s)"); };

        // ---- sources and calls ----

        if (action == "large_file_create")
        {
            // name|size|seed[|modified]: the seeded content, closed, then its modification time set exactly.
            args(3);
            auto& files = LargeFilesOf(state);
            files.EnsureRoot();
            const auto path = files.Files() / std::filesystem::u8path(step[1]);
            const auto content = LargeFileContent(static_cast<std::size_t>(std::stoll(step[2])), static_cast<std::uint32_t>(std::stoul(step[3])));
            {
                std::ofstream out(path, std::ios::binary | std::ios::trunc);
                out.write(content.data(), static_cast<std::streamsize>(content.size()));
                RequireLarge(static_cast<bool>(out), "large_file_create: writing " + step[1] + " failed");
            }
            const std::int64_t seconds = LargeFileUnixSeconds(step.size() >= 5 && !step[4].empty() ? step[4] : "2026-11-25T10:00:00Z");
            RequireLarge(SetLargeFileModifiedTicks(path, seconds * 10000000), "large_file_create: setting the modification time of " + step[1] + " failed");
            return true;
        }

        if (action == "large_file_send" || action == "large_file_send_not_secure" || action == "large_file_send_without_alert")
        {
            // sensor|name|keep_or_delete; large_file_send_not_secure with the option Secure off,
            // large_file_send_without_alert with the option NewFileAlert off (no_new_file_alert = 1).
            args(3);
            auto& files = LargeFilesOf(state);
            files.EnsureRoot();
            auto options = LargeFileOptionsOf(step[3]);
            options.not_secure = action == "large_file_send_not_secure" ? 1 : 0;
            options.no_new_file_alert = action == "large_file_send_without_alert" ? 1 : 0;
            const auto path = (files.Files() / std::filesystem::u8path(step[2])).u8string();
            hsm_large_file_t* file = nullptr;
            const auto result = hsm_collector_send_large_file(state.collector.value, step[1].c_str(), path.c_str(), &options, &file);
            RequireLarge(result == HSM_RESULT_OK && file != nullptr, "large_file_send: " + std::string(hsm_collector_last_error(state.collector.value)));
            files.handles.push_back(file);
            files.handed[step[2]] = file;
            return true;
        }

        if (action == "large_file_watch")
        {
            // sensor|mask|settle_s|keep_or_delete, on the case's folder.
            args(4);
            auto& files = LargeFilesOf(state);
            files.EnsureRoot();
            auto options = LargeFileOptionsOf(step[4]);
            options.settle_ms = static_cast<std::int64_t>(ToInt(step[3])) * 1000;
            const auto folder = files.Files().u8string();
            hsm_large_file_watch_t* watch = nullptr;
            const auto result = hsm_collector_watch_large_files(state.collector.value, step[1].c_str(), folder.c_str(), step[2].c_str(), &options, &watch);
            RequireLarge(result == HSM_RESULT_OK && watch != nullptr, "large_file_watch: " + std::string(hsm_collector_last_error(state.collector.value)));
            files.watches.push_back(watch);
            return true;
        }

        if (action == "large_file_change_after_piece")
        {
            // name|piece: once the server decided its answer to that piece of the file, before the answer goes out,
            // the file's modification time is an hour later (once).
            args(2);
            auto& script = FileScriptOf(state, action);
            const std::string name = step[1];
            const std::int64_t piece = std::stoll(step[2]);
            const auto path = LargeFilesOf(state).Files() / std::filesystem::u8path(name);
            auto done = std::make_shared<std::atomic<bool>>(false);
            script.SetAfterPiece([name, piece, path, done](const std::string& file, std::int64_t number) {
                if (file != name || number != piece || done->exchange(true))
                    return;
                std::int64_t ticks = 0;
                if (LargeFileModifiedTicks(path, ticks))
                    SetLargeFileModifiedTicks(path, ticks + 3600LL * 10000000);
            });
            return true;
        }

        if (action == "large_file_clock_advance")
        {
            // seconds: a second at a time, a scan after each.
            args(1);
            const int seconds = ToInt(step[1]);
            for (int i = 0; i < seconds; ++i)
                LargeFileTick(state);
            return true;
        }

        if (action == "large_file_restart")
        {
            // Stop and destroy the collector, release its handles, then a new one with the same options, server,
            // data folder and hooks, started.
            auto& files = LargeFilesOf(state);
            RequireLarge(state.collector.value != nullptr && !files.session_step.empty(), "large_file_restart needs a collector on the session");
            RequireLarge(hsm_collector_stop(state.collector.value) == HSM_RESULT_OK, "large_file_restart: stop");
            state.collector = CollectorHandle{};
            files.ReleaseHandles();
            const auto session_step = files.session_step;
            ExecuteConformanceStep(state, session_step);
            RequireLarge(hsm_collector_start(state.collector.value) == HSM_RESULT_OK, "large_file_restart: start");
            return true;
        }

        if (action == "create_collector_on_http")
        {
            // On the HTTP transport, to a port nothing listens on: large files are unavailable on it. Not started.
            auto options = TestOptions();
            options.access_key = "conformance-key";
            options.server_address = "https://localhost";
            options.port = 1;
            state.collector = CreateCollector(options);
            RequireLarge(hsm_collector_use_http_transport(state.collector.value) == HSM_RESULT_OK, "create_collector_on_http: the HTTP transport");
            PrepareLargeFileCollector(state);
            return true;
        }

        // ---- the server's script ----

        if (action == "file_server_limits")
        {
            // piece_bytes|max_file_bytes: a hello whose pieceBytes is exactly piece_bytes.
            args(2);
            FileScriptOf(state, action).SetLimits(std::stoll(step[1]), std::stoll(step[2]));
            return true;
        }

        if (action == "file_server_refuse_upgrades")
        {
            args(1);
            FileScriptOf(state, action);
            SessionServer(state).RefuseSideUpgradesWith(ToInt(step[1]));
            return true;
        }

        if (action == "file_server_accept_upgrades")
        {
            FileScriptOf(state, action);
            SessionServer(state).RefuseSideUpgradesWith(0);
            return true;
        }

        if (action == "file_server_holds")
        {
            // name|pieces: the part of that file, when it is made at a begin of that name, has its first pieces
            // from the file the driver wrote.
            args(2);
            auto& script = FileScriptOf(state, action);
            const auto path = LargeFilesOf(state).Files() / std::filesystem::u8path(step[1]);
            std::ifstream in(path, std::ios::binary);
            RequireLarge(static_cast<bool>(in), "file_server_holds: " + step[1] + " was not created");
            std::string content((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            script.HoldNamed(step[1], std::move(content), std::stoll(step[2]));
            return true;
        }

        if (action == "file_server_answer_begin_next" || action == "file_server_answer_piece_next" || action == "file_server_answer_end_next")
        {
            args(1);
            auto& script = FileScriptOf(state, action);
            auto answer = ParseFileServerAnswer(step[1]);
            if (action == "file_server_answer_begin_next")
                script.AnswerBeginNext(std::move(answer));
            else if (action == "file_server_answer_piece_next")
                script.AnswerPieceNext(std::move(answer));
            else
                script.AnswerEndNext(std::move(answer));
            return true;
        }

        // ---- expectations ----

        if (action == "expect_large_file_result")
        {
            // name|outcome|timeout_s
            args(3);
            auto& files = LargeFilesOf(state);
            const auto found = files.handed.find(step[1]);
            RequireLarge(found != files.handed.end(), "expect_large_file_result: " + step[1] + " was not handed over");
            hsm_large_file_t* file = found->second;
            const auto expected = ParseLargeFileOutcome(step[2]);
            const bool settled = PollLargeFiles(state, [&] { return LargeFileResultOf(file).outcome != HSM_LARGE_FILE_PENDING; }, step[3]);
            const auto outcome = LargeFileResultOf(file).outcome;
            RequireLarge(settled && outcome == expected, "expect_large_file_result: " + step[1] + " is " + std::to_string(static_cast<int>(outcome)) +
                                                             ", expected " + step[2] + " (" + std::to_string(static_cast<int>(expected)) +
                                                             "); reason: " + LargeFileReasonOf(file) + "; the server saw " + LargeFileServerLog(state));
            return true;
        }

        if (action == "expect_large_file_pending")
        {
            // name: a second of the case, then the hand-over has not settled.
            args(1);
            auto& files = LargeFilesOf(state);
            const auto found = files.handed.find(step[1]);
            RequireLarge(found != files.handed.end(), "expect_large_file_pending: " + step[1] + " was not handed over");
            LargeFileTick(state);
            const auto outcome = LargeFileResultOf(found->second).outcome;
            RequireLarge(outcome == HSM_LARGE_FILE_PENDING, "expect_large_file_pending: " + step[1] + " settled as " + std::to_string(static_cast<int>(outcome)) +
                                                                ": " + LargeFileReasonOf(found->second));
            return true;
        }

        if (action == "expect_large_file_watch_state")
        {
            // index|state
            args(2);
            auto& files = LargeFilesOf(state);
            const auto index = static_cast<std::size_t>(ToInt(step[1]));
            RequireLarge(index < files.watches.size(), "expect_large_file_watch_state: no watch " + step[1]);
            hsm_large_file_watch_stats_t stats{};
            stats.struct_size = sizeof stats;
            RequireLarge(hsm_large_file_watch_get_stats(files.watches[index], &stats) == HSM_RESULT_OK, "expect_large_file_watch_state: stats");
            RequireLarge(stats.state == ParseLargeFileWatchState(step[2]),
                         "expect_large_file_watch_state: watch " + step[1] + " is " + std::to_string(static_cast<int>(stats.state)) + ", expected " + step[2]);
            return true;
        }

        if (action == "expect_large_file_source")
        {
            // name|present_or_absent
            args(2);
            RequireLarge(step[2] == "present" || step[2] == "absent", "expect_large_file_source: present or absent");
            std::error_code ignored;
            const bool exists = std::filesystem::exists(LargeFilesOf(state).Files() / std::filesystem::u8path(step[1]), ignored);
            RequireLarge(exists == (step[2] == "present"), "expect_large_file_source: " + step[1] + " is " + (exists ? "present" : "absent"));
            return true;
        }

        if (action == "expect_large_files_not_sent")
        {
            // count: the watches' files_not_sent plus the hand-overs that ended refused, given up or missing.
            args(1);
            auto& files = LargeFilesOf(state);
            std::uint64_t count = 0;
            for (auto* watch : files.watches)
            {
                hsm_large_file_watch_stats_t stats{};
                stats.struct_size = sizeof stats;
                hsm_large_file_watch_get_stats(watch, &stats);
                count += stats.files_not_sent;
            }
            for (const auto& handed : files.handed)
            {
                const auto outcome = LargeFileResultOf(handed.second).outcome;
                count += outcome == HSM_LARGE_FILE_REFUSED || outcome == HSM_LARGE_FILE_GIVEN_UP || outcome == HSM_LARGE_FILE_MISSING ? 1 : 0;
            }
            RequireLarge(count == static_cast<std::uint64_t>(ToInt(step[1])), "expect_large_files_not_sent: " + std::to_string(count) + ", expected " + step[1]);
            return true;
        }

        if (action == "expect_file_stored")
        {
            // name|seed|timeout_s: stored and checked by the server, its bytes the seeded content.
            args(3);
            auto& script = FileScriptOf(state, action);
            RequireLarge(PollLargeFiles(state, [&] { return script.StoredCount(step[1]) > 0; }, step[3]), "expect_file_stored: " + step[1] + " was not stored; the server saw " + LargeFileServerLog(state));
            const auto stored = script.StoredFiles();
            const auto found = stored.find(step[1]);
            RequireLarge(found != stored.end(), "expect_file_stored: no bytes of " + step[1]);
            RequireLarge(found->second == LargeFileContent(found->second.size(), static_cast<std::uint32_t>(std::stoul(step[2]))),
                         "expect_file_stored: the bytes of " + step[1] + " (" + std::to_string(found->second.size()) + ") are not the content of seed " + step[2]);
            return true;
        }

        if (action == "expect_file_stored_size")
        {
            // name|bytes|timeout_s: stored and checked by the server, with this many bytes.
            args(3);
            auto& script = FileScriptOf(state, action);
            RequireLarge(PollLargeFiles(state, [&] { return script.StoredCount(step[1]) > 0; }, step[3]), "expect_file_stored_size: " + step[1] + " was not stored; the server saw " + LargeFileServerLog(state));
            const auto stored = script.StoredFiles();
            const auto found = stored.find(step[1]);
            RequireLarge(found != stored.end() && found->second.size() == static_cast<std::size_t>(std::stoll(step[2])),
                         "expect_file_stored_size: " + step[1] + " has " + (found == stored.end() ? std::string("no") : std::to_string(found->second.size())) +
                             " bytes, expected " + step[2]);
            return true;
        }

        if (action == "expect_file_stored_count")
        {
            args(2);
            const int count = FileScriptOf(state, action).StoredCount(step[1]);
            RequireLarge(count == ToInt(step[2]), "expect_file_stored_count: " + step[1] + " stored " + std::to_string(count) + " time(s), expected " + step[2]);
            return true;
        }

        if (action == "expect_routed_file_values_waiting")
        {
            // count|timeout_s: file values the route took that wait for the file connection (polled until equal).
            args(2);
            const auto waiting = [&] { return static_cast<long long>(hsm::collector::large_files::test::RoutedWaiting(state.collector.value)); };
            const long long expected = ToInt(step[1]);
            PollLargeFiles(state, [&] { return waiting() == expected; }, step[2]);
            RequireLarge(waiting() == expected, "expect_routed_file_values_waiting: " + std::to_string(waiting()) + ", expected " + step[1]);
            return true;
        }

        if (action == "expect_file_begins")
        {
            // name|count|timeout_s: polled up to the count, then equal.
            args(3);
            auto& script = FileScriptOf(state, action);
            const auto begins = [&] {
                int count = 0;
                for (const auto& begin : script.Begins())
                    count += begin.name == step[1] ? 1 : 0;
                return count;
            };
            const int expected = ToInt(step[2]);
            PollLargeFiles(state, [&] { return begins() >= expected; }, step[3]);
            RequireLarge(begins() == expected, "expect_file_begins: " + std::to_string(begins()) + " begin(s) of " + step[1] + ", expected " + step[2] +
                                                   "; the server saw " + LargeFileServerLog(state));
            return true;
        }

        if (action == "expect_file_begin_order")
        {
            // name,name,...: the first begin of every file, in order.
            args(1);
            std::vector<std::string> order;
            for (const auto& begin : FileScriptOf(state, action).Begins())
                if (std::find(order.begin(), order.end(), begin.name) == order.end())
                    order.push_back(begin.name);
            std::string text;
            for (const auto& name : order)
                text += (text.empty() ? "" : ",") + name;
            RequireLarge(text == step[1], "expect_file_begin_order: " + text + ", expected " + step[1]);
            return true;
        }

        if (action == "expect_file_begin_field" || action == "expect_file_begin_field_starts" || action == "expect_file_begin_field_absent")
        {
            // index|field|value: a string without its quotes, anything else as its JSON text; _starts: the value
            // starts with the prefix; _absent (index|field): the begin does not carry the field.
            const bool absent = action == "expect_file_begin_field_absent";
            args(absent ? 2 : 3);
            const auto begins = FileScriptOf(state, action).Begins();
            const auto index = static_cast<std::size_t>(ToInt(step[1]));
            RequireLarge(index < begins.size(), action + ": only " + std::to_string(begins.size()) + " begin(s)");
            const auto request = nlohmann::json::parse(begins[index].raw, nullptr, /*allow_exceptions=*/false);
            RequireLarge(request.is_object() && request.contains("body") && request["body"].is_object(), action + ": begin " + step[1] + " has no body: " + begins[index].raw);
            const auto& body = request["body"];
            if (absent)
            {
                RequireLarge(!body.contains(step[2]), action + ": begin " + step[1] + " carries " + step[2] + ": " + begins[index].raw);
                return true;
            }
            RequireLarge(body.contains(step[2]), action + ": begin " + step[1] + " has no field " + step[2] + ": " + begins[index].raw);
            const auto& field = body[step[2]];
            const std::string value = field.is_string() ? field.get<std::string>() : field.dump();
            const bool holds = action == "expect_file_begin_field" ? value == step[3] : value.rfind(step[3], 0) == 0;
            RequireLarge(holds, action + ": " + step[2] + " of begin " + step[1] + " is " + value + ", expected " + step[3]);
            return true;
        }

        if (action == "expect_file_pieces")
        {
            // n0,n1,...: the number of every piece frame received, in order.
            args(1);
            std::string text;
            for (const auto& piece : FileScriptOf(state, action).Pieces())
                text += (text.empty() ? "" : ",") + std::to_string(piece.number);
            RequireLarge(text == step[1], "expect_file_pieces: " + text + ", expected " + step[1] + "; the server saw " + LargeFileServerLog(state));
            return true;
        }

        if (action == "expect_file_discards")
        {
            // count|timeout_s: discards the server took (answered 200), polled up to the count, then equal.
            args(2);
            auto& script = FileScriptOf(state, action);
            const auto taken = [&] {
                int count = 0;
                for (const auto& discard : script.Discards())
                    count += discard.status == 200 ? 1 : 0;
                return count;
            };
            const int expected = ToInt(step[1]);
            PollLargeFiles(state, [&] { return taken() >= expected; }, step[2]);
            RequireLarge(taken() == expected, "expect_file_discards: " + std::to_string(taken()) + ", expected " + step[1] + "; the server saw " +
                                                  LargeFileServerLog(state));
            return true;
        }

        if (action == "expect_file_connections_at_least")
        {
            args(2);
            auto& script = FileScriptOf(state, action);
            const auto expected = static_cast<std::size_t>(ToInt(step[1]));
            RequireLarge(PollLargeFiles(state, [&] { return script.Connections().size() >= expected; }, step[2]), "expect_file_connections_at_least: " + std::to_string(script.Connections().size()) + " file connection(s)");
            return true;
        }

        if (action == "expect_file_close_code")
        {
            // code|timeout_s: the last close frame a file connection of the collector sent carries this code.
            args(2);
            FileScriptOf(state, action);
            auto& server = SessionServer(state);
            const int expected = ToInt(step[1]);
            const auto last = [&] {
                const auto codes = server.SideCloseCodes();
                return codes.empty() ? 0 : codes.back();
            };
            PollLargeFiles(state, [&] { return last() == expected; }, step[2]);
            std::string seen;
            for (const int code : server.SideCloseCodes())
                seen += (seen.empty() ? "" : ",") + std::to_string(code);
            RequireLarge(last() == expected, "expect_file_close_code: the file connections sent [" + seen + "], expected " + step[1] + " last");
            return true;
        }

        if (action == "expect_refused_file_upgrades_at_least")
        {
            args(2);
            FileScriptOf(state, action);
            auto& server = SessionServer(state);
            const int expected = ToInt(step[1]);
            RequireLarge(PollLargeFiles(state, [&] { return server.SideRefusedUpgrades() >= expected; }, step[2]), "expect_refused_file_upgrades_at_least: " + std::to_string(server.SideRefusedUpgrades()) + " refused");
            return true;
        }

        return false;
    }
#endif

    void ExecuteConformanceStep(ConformanceState& state, const std::vector<std::string>& step)
    {
        const auto& action = step[0];

        if (action == "create_collector")
        {
            state.collector = CreateCollector();
            PrepareTableConformanceCollector(*state.tables, state.collector.value, /*with_channel=*/true);
            return;
        }

        if (action == "create_collector_without_table_transport")
        {
            // A collector whose sender cannot carry tables: no table channel (#1846).
            state.collector = CreateCollector();
            PrepareTableConformanceCollector(*state.tables, state.collector.value, /*with_channel=*/false);
            return;
        }

        if (action == "create_collector_with_identity")
        {
            Require(step.size() >= 3, "create_collector_with_identity requires computer name and module");
            auto options = TestOptions();
            const auto computer_name = ExpandTextToken(step[1]);
            const auto module = ExpandTextToken(step[2]);
            options.computer_name = computer_name.c_str();
            options.module = module.c_str();
            state.collector = CreateCollector(options);
            return;
        }

        if (action == "expect_create_collector_rejected")
        {
            Require(step.size() >= 3, "expect_create_collector_rejected requires access key and server address");
            auto options = TestOptions();
            const auto access_key = ExpandTextToken(step[1]);
            const auto server_address = ExpandTextToken(step[2]);
            options.access_key = access_key.c_str();
            options.server_address = server_address.c_str();
            if (step.size() >= 4)
                options.port = ToInt(step[3]);

            hsm_collector_t* collector = nullptr;
            const auto result = hsm_collector_create(&options, &collector);
            if (result == HSM_RESULT_OK)
            {
                hsm_collector_destroy(collector);
                throw std::runtime_error("collector create unexpectedly succeeded");
            }

            Require(collector == nullptr, "rejected collector create returned a handle");
            return;
        }

        if (action == "expect_default_connection_address")
        {
            // #1593: pin the native package default port — hsm::collector::CollectorOptions::port
            // (the wrapper header default; the C ABI itself demands an explicit port) — through the
            // connection address a port-less configuration produces. Everything except the port is
            // configured, so the default must flow into the address exactly as the managed
            // CollectorOptions default does (the corpus runs both drivers through this fixture).
            Require(step.size() >= 2, "expect_default_connection_address requires the expected address");
            hsm::collector::CollectorOptions options;
            options.access_key = "conformance-key";
            options.server_address = "https://localhost";
            const auto expected = ExpandTextToken(step[1]);
            const auto address = hsm::http::MakeEndpoints(
                                     options.server_address, options.port, options.allow_plaintext_transport)
                                     .connection_address;
            if (address != expected)
                throw std::runtime_error(
                    "default connection address mismatch: expected " + expected + ", actual " + address);
            return;
        }

        if (action == "start")
        {
            Require(hsm_collector_start(state.collector.value) == HSM_RESULT_OK, "collector start failed");
            return;
        }

        if (action == "stop")
        {
            Require(hsm_collector_stop(state.collector.value) == HSM_RESULT_OK, "collector stop failed");
            return;
        }

        if (action == "create_int_sensor")
        {
            Require(step.size() >= 2, "create_int_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            state.sensors.push_back(CreateIntSensor(state.collector.value, path.c_str()));
            return;
        }

        if (action == "create_bool_sensor")
        {
            Require(step.size() >= 2, "create_bool_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            state.sensors.push_back(CreateBoolSensor(state.collector.value, path.c_str()));
            return;
        }

        if (action == "create_double_sensor")
        {
            Require(step.size() >= 2, "create_double_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            state.sensors.push_back(CreateDoubleSensor(state.collector.value, path.c_str()));
            return;
        }

        if (action == "create_string_sensor")
        {
            Require(step.size() >= 2, "create_string_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            state.sensors.push_back(CreateStringSensor(state.collector.value, path.c_str()));
            return;
        }

        if (action == "create_enum_sensor")
        {
            Require(step.size() >= 2, "create_enum_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            state.sensors.push_back(CreateEnumSensor(state.collector.value, path.c_str()));
            return;
        }

        // Sensor move (#1724): hsm_sensor_set_previous_paths (0.13.0) before Start, or right after a
        // runtime create — the managed counterpart is the InstantSensorOptions.PreviousPaths property.
        if (action == "create_int_sensor_with_previous_paths")
        {
            Require(step.size() >= 3, "create_int_sensor_with_previous_paths requires path and previous paths");
            const auto path = ExpandTextToken(step[1]);

            std::vector<std::string> previous;
            for (const auto& entry : SplitBy(step[2], ';'))
                previous.push_back(ExpandTextToken(entry));

            std::vector<const char*> raw;
            for (const auto& entry : previous)
                raw.push_back(entry.c_str());

            auto sensor = CreateIntSensor(state.collector.value, path.c_str());
            Require(hsm_sensor_set_previous_paths(sensor.value, raw.data(), raw.size()) == HSM_RESULT_OK,
                    "hsm_sensor_set_previous_paths failed");

            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_int_sensor_with_options")
        {
            Require(step.size() >= 5, "create_int_sensor_with_options requires path, ttl_ms, unit, description");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[4]);

            SensorHandle sensor;
            Require(
                hsm_collector_create_int_sensor_with_options(
                    state.collector.value, path.c_str(),
                    static_cast<int64_t>(std::stoll(step[2])), ToInt(step[3]),
                    description.c_str(), &sensor.value) == HSM_RESULT_OK,
                "sensor create with options failed");

            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_enum_sensor_with_options")
        {
            Require(step.size() >= 4, "create_enum_sensor_with_options requires path, description, options");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[2]);

            // "key:value:color:description;..." — keep the string storage alive across the call.
            std::vector<std::vector<std::string>> parsed;
            for (const auto& part : SplitBy(step[3], ';'))
            {
                auto fields = SplitBy(part, ':');
                Require(fields.size() == 4, "enum option must be key:value:color:description");
                parsed.push_back(std::move(fields));
            }

            std::vector<hsm_enum_option_t> options;
            options.reserve(parsed.size());
            for (const auto& fields : parsed)
                options.push_back(hsm_enum_option_t{
                    ToInt(fields[0]), fields[1].c_str(), ToInt(fields[2]), fields[3].c_str() });

            SensorHandle sensor;
            Require(
                hsm_collector_create_enum_sensor_with_options(
                    state.collector.value, path.c_str(), description.c_str(),
                    options.data(), options.size(), &sensor.value) == HSM_RESULT_OK,
                "enum sensor create with options failed");

            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_enum_sensor_full_options")
        {
            // path|ttl_ms|keep_history_ms|aggregate|grafana|is_computer|description|options —
            // enum options AND the SensorOptions surface in one registration; consumes the staged
            // alerts like create_int_sensor_with_alerts.
            Require(step.size() >= 9, "create_enum_sensor_full_options requires 8 args");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[7]);

            std::vector<std::vector<std::string>> parsed;
            for (const auto& part : SplitBy(step[8], ';'))
            {
                auto fields = SplitBy(part, ':');
                Require(fields.size() == 4, "enum option must be key:value:color:description");
                parsed.push_back(std::move(fields));
            }

            std::vector<hsm_enum_option_t> enum_options;
            enum_options.reserve(parsed.size());
            for (const auto& fields : parsed)
                enum_options.push_back(hsm_enum_option_t{
                    ToInt(fields[0]), fields[1].c_str(), ToInt(fields[2]), fields[3].c_str() });

            auto options = hsm_sensor_options_default();
            options.ttl_ms = static_cast<int64_t>(std::stoll(step[2]));
            options.keep_history_ms = static_cast<int64_t>(std::stoll(step[3]));
            options.aggregate_data = ToInt(step[4]);
            options.enable_grafana = ToInt(step[5]);
            options.is_computer_sensor = ToBool(step[6]);
            options.description = description.c_str();

            SensorHandle sensor;
            Require(
                hsm_collector_create_enum_sensor_with_sensor_options(
                    state.collector.value, path.c_str(), &options,
                    enum_options.data(), enum_options.size(), &sensor.value) == HSM_RESULT_OK,
                "create_enum_sensor_full_options failed");

            for (auto* alert : state.pending_alerts)
                Require(hsm_sensor_attach_alert(sensor.value, alert) == HSM_RESULT_OK, "attach pending alert failed");
            state.pending_alerts.clear();

            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_int_sensor_full_options")
        {
            Require(step.size() >= 13, "create_int_sensor_full_options requires 12 args");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[12]);

            hsm_sensor_options_t options{};
            options.ttl_ms = static_cast<int64_t>(std::stoll(step[2]));
            options.unit = ToInt(step[3]);
            options.description = description.c_str();
            options.keep_history_ms = static_cast<int64_t>(std::stoll(step[4]));
            options.self_destroy_ms = static_cast<int64_t>(std::stoll(step[5]));
            options.display_unit = -1; // instant sensors carry no DisplayUnit
            options.statistics = ToInt(step[6]);
            options.is_singleton = ToInt(step[7]);
            options.aggregate_data = ToInt(step[8]);
            options.enable_grafana = ToInt(step[9]);
            options.is_computer_sensor = ToBool(step[10]);
            options.sensor_location = ToInt(step[11]);
            // Optional trailing DefaultAlertsOptions bitmask (absent => 0, the {}-init default).
            if (step.size() >= 14)
                options.default_alert_options = static_cast<int64_t>(std::stoll(step[13]));

            SensorHandle sensor;
            Require(
                hsm_collector_create_sensor_with_options(state.collector.value, path.c_str(), HSM_SENSOR_TYPE_INT, &options, &sensor.value) == HSM_RESULT_OK,
                "create_int_sensor_full_options failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_service_commands_sensor")
        {
            SensorHandle sensor;
            Require(hsm_collector_create_service_commands_sensor(state.collector.value, &sensor.value) == HSM_RESULT_OK, "service-commands sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_default_sensor")
        {
            Require(step.size() >= 2, "add_default_sensor requires an id name");
            auto params = hsm_default_sensor_params_default();
            if (step.size() >= 3 && !step[2].empty())
                params.disk_letter = step[2].c_str();
            if (step.size() >= 4 && !step[3].empty())
                params.interface_name = step[3].c_str();
            SensorHandle sensor;
            Require(
                hsm_collector_add_default_sensor(state.collector.value, DefaultSensorIdFromName(step[1]), &params, &sensor.value) == HSM_RESULT_OK,
                "add_default_sensor failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_collector_monitoring_sensors")
        {
            Require(
                hsm_collector_add_collector_monitoring_sensors(state.collector.value) == HSM_RESULT_OK,
                "add_collector_monitoring_sensors failed");
            return;
        }

        if (action == "add_queue_diagnostic_sensors")
        {
            Require(
                hsm_collector_add_all_queue_diagnostic_sensors(state.collector.value) == HSM_RESULT_OK,
                "add_queue_diagnostic_sensors failed");
            return;
        }

        if (action == "service_send_custom" || action == "service_send_restart" || action == "service_send_start" ||
            action == "service_send_stop" || action == "service_send_update" || action == "service_send_update_version")
        {
            Require(step.size() >= 3, "service_send_* requires sensor index and initiator");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            auto* sensor = state.sensors[sensor_index].value;

            hsm_result_t result = HSM_RESULT_OK;
            if (action == "service_send_custom")
            {
                const auto command = ExpandTextToken(step[2]);
                const auto initiator = ExpandTextToken(step[3]);
                result = hsm_service_commands_send_custom(sensor, command.c_str(), initiator.c_str());
            }
            else if (action == "service_send_update_version")
            {
                const auto initiator = ExpandTextToken(step[2]);
                const auto new_version = ExpandTextToken(step[3]);
                const bool has_old = step.size() >= 5;
                const auto old_version = has_old ? ExpandTextToken(step[4]) : std::string{};
                result = hsm_service_commands_send_update_version(sensor, initiator.c_str(), new_version.c_str(), has_old ? old_version.c_str() : nullptr);
            }
            else
            {
                const auto initiator = ExpandTextToken(step[2]);
                if (action == "service_send_restart")
                    result = hsm_service_commands_send_restart(sensor, initiator.c_str());
                else if (action == "service_send_start")
                    result = hsm_service_commands_send_start(sensor, initiator.c_str());
                else if (action == "service_send_stop")
                    result = hsm_service_commands_send_stop(sensor, initiator.c_str());
                else
                    result = hsm_service_commands_send_update(sensor, initiator.c_str());
            }
            Require(result == HSM_RESULT_OK, "service_send_* failed");
            return;
        }

        if (action == "create_timespan_sensor")
        {
            Require(step.size() >= 2, "create_timespan_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(hsm_collector_create_timespan_sensor(state.collector.value, path.c_str(), &sensor.value) == HSM_RESULT_OK, "timespan sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_version_sensor")
        {
            Require(step.size() >= 2, "create_version_sensor requires path");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(hsm_collector_create_version_sensor(state.collector.value, path.c_str(), &sensor.value) == HSM_RESULT_OK, "version sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_timespan")
        {
            Require(step.size() >= 5, "add_timespan requires sensor index, ticks, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_timespan(state.sensors[sensor_index].value, static_cast<int64_t>(std::stoll(step[2])), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_timespan failed");
            return;
        }

        if (action == "add_version")
        {
            Require(step.size() >= 5, "add_version requires sensor index, version, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto comment = ExpandTextToken(step[4]);

            // "major.minor[.build[.revision]]" -> components, absent ones become -1.
            const auto parts = SplitBy(step[2], '.');
            Require(parts.size() >= 2, "version requires at least major.minor");
            const int32_t major = ToInt(parts[0]);
            const int32_t minor = ToInt(parts[1]);
            const int32_t build = parts.size() >= 3 ? ToInt(parts[2]) : -1;
            const int32_t revision = parts.size() >= 4 ? ToInt(parts[3]) : -1;
            Require(
                hsm_sensor_add_version(state.sensors[sensor_index].value, major, minor, build, revision, ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_version failed");
            return;
        }

        // ---- Alert builder verbs (numeric enum args; see tests/conformance/README.md) ----
        if (action == "alert_new")
        {
            Require(step.size() >= 2, "alert_new requires kind");
            hsm_alert_kind_t kind = HSM_ALERT_KIND_INSTANT;
            if (step[1] == "bar")
                kind = HSM_ALERT_KIND_BAR;
            else if (step[1] == "ttl")
                kind = HSM_ALERT_KIND_TTL;
            Require(hsm_collector_create_alert(state.collector.value, kind, &state.current_alert) == HSM_RESULT_OK, "alert_new failed");
            return;
        }

        if (action == "alert_condition")
        {
            Require(step.size() >= 5, "alert_condition requires combination, property, operation, target_type[, value]");
            const bool has_value = step.size() >= 6;
            const auto value = has_value ? ExpandTextToken(step[5]) : std::string{};
            Require(
                hsm_alert_add_condition(
                    state.current_alert,
                    static_cast<hsm_alert_combination_t>(ToInt(step[1])),
                    static_cast<hsm_alert_property_t>(ToInt(step[2])),
                    static_cast<hsm_alert_operation_t>(ToInt(step[3])),
                    static_cast<hsm_alert_target_type_t>(ToInt(step[4])),
                    has_value ? value.c_str() : nullptr) == HSM_RESULT_OK,
                "alert_condition failed");
            return;
        }

        if (action == "alert_notification")
        {
            Require(step.size() >= 3, "alert_notification requires template and destination");
            const auto notification_template = ExpandTextToken(step[1]);
            Require(
                hsm_alert_set_notification(state.current_alert, notification_template.c_str(), static_cast<hsm_alert_destination_mode_t>(ToInt(step[2]))) == HSM_RESULT_OK,
                "alert_notification failed");
            return;
        }

        if (action == "alert_icon")
        {
            Require(step.size() >= 2, "alert_icon requires icon");
            Require(hsm_alert_set_icon(state.current_alert, static_cast<hsm_alert_icon_t>(ToInt(step[1]))) == HSM_RESULT_OK, "alert_icon failed");
            return;
        }

        if (action == "alert_sensor_error")
        {
            Require(hsm_alert_set_sensor_error(state.current_alert) == HSM_RESULT_OK, "alert_sensor_error failed");
            return;
        }

        if (action == "alert_confirmation")
        {
            Require(step.size() >= 2, "alert_confirmation requires period ms");
            Require(hsm_alert_set_confirmation_period(state.current_alert, static_cast<int64_t>(std::stoll(step[1]))) == HSM_RESULT_OK, "alert_confirmation failed");
            return;
        }

        if (action == "alert_inactivity")
        {
            Require(step.size() >= 2, "alert_inactivity requires period ms");
            Require(hsm_alert_set_inactivity_period(state.current_alert, static_cast<int64_t>(std::stoll(step[1]))) == HSM_RESULT_OK, "alert_inactivity failed");
            return;
        }

        if (action == "alert_disabled")
        {
            Require(hsm_alert_set_disabled(state.current_alert, true) == HSM_RESULT_OK, "alert_disabled failed");
            return;
        }

        if (action == "alert_stage")
        {
            Require(state.current_alert != nullptr, "alert_stage with no current alert");
            state.pending_alerts.push_back(state.current_alert);
            state.current_alert = nullptr;
            return;
        }

        if (action == "create_int_sensor_with_alerts")
        {
            Require(step.size() >= 5, "create_int_sensor_with_alerts requires path, ttl_ms, unit, description");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[4]);

            SensorHandle sensor;
            Require(
                hsm_collector_create_int_sensor_with_options(
                    state.collector.value, path.c_str(),
                    static_cast<int64_t>(std::stoll(step[2])), ToInt(step[3]),
                    description.c_str(), &sensor.value) == HSM_RESULT_OK,
                "alert sensor create failed");

            for (auto* alert : state.pending_alerts)
                Require(hsm_sensor_attach_alert(sensor.value, alert) == HSM_RESULT_OK, "attach pending alert failed");
            state.pending_alerts.clear();

            state.sensors.push_back(std::move(sensor));
            return;
        }

        // hsm_sensor_set_description (0.10.0); managed counterpart IDescribableSensor.SetDescription (#1482).
        if (action == "set_sensor_description")
        {
            Require(step.size() >= 3, "set_sensor_description requires sensor index and description");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto description = ExpandTextToken(step[2]);
            const char* description_ptr = step[2] == "token:null" ? nullptr : description.c_str();
            Require(hsm_sensor_set_description(state.sensors[sensor_index].value, description_ptr) == HSM_RESULT_OK,
                    "set_sensor_description failed");
            return;
        }

        if (action == "create_last_int_sensor")
        {
            Require(step.size() >= 3, "create_last_int_sensor requires path and default value");
            state.sensors.push_back(CreateLastIntSensor(state.collector.value, step[1].c_str(), ToInt(step[2])));
            return;
        }

        if (action == "create_last_bool_sensor")
        {
            Require(step.size() >= 3, "create_last_bool_sensor requires path and default value");
            state.sensors.push_back(CreateLastBoolSensor(state.collector.value, step[1].c_str(), ToBool(step[2])));
            return;
        }

        if (action == "create_last_double_sensor")
        {
            Require(step.size() >= 3, "create_last_double_sensor requires path and default value");
            state.sensors.push_back(CreateLastDoubleSensor(state.collector.value, step[1].c_str(), ToDouble(step[2])));
            return;
        }

        if (action == "create_last_string_sensor")
        {
            Require(step.size() >= 3, "create_last_string_sensor requires path and default value");
            const auto default_value = ExpandTextToken(step[2]);
            state.sensors.push_back(CreateLastStringSensor(state.collector.value, step[1].c_str(), default_value.c_str()));
            return;
        }

        if (action == "create_int_sensors")
        {
            Require(step.size() >= 3, "create_int_sensors requires count and path prefix");
            const auto count = ToInt(step[1]);

            for (int i = 0; i < count; ++i)
                state.sensors.push_back(CreateIntSensor(state.collector.value, (step[2] + "/" + std::to_string(i)).c_str()));

            return;
        }

        if (action == "create_mixed_instant_sensors")
        {
            Require(step.size() >= 3, "create_mixed_instant_sensors requires count and path prefix");
            const auto count = ToInt(step[1]);

            for (int i = 0; i < count; ++i)
            {
                const auto prefix = step[2] + "/" + std::to_string(i);
                ConformanceState::MixedInstantSet set{};

                set.bool_index = state.sensors.size();
                state.sensors.push_back(CreateBoolSensor(state.collector.value, (prefix + "/bool").c_str()));

                set.int_index = state.sensors.size();
                state.sensors.push_back(CreateIntSensor(state.collector.value, (prefix + "/int").c_str()));

                set.double_index = state.sensors.size();
                state.sensors.push_back(CreateDoubleSensor(state.collector.value, (prefix + "/double").c_str()));

                set.string_index = state.sensors.size();
                state.sensors.push_back(CreateStringSensor(state.collector.value, (prefix + "/string").c_str()));

                set.enum_index = state.sensors.size();
                state.sensors.push_back(CreateEnumSensor(state.collector.value, (prefix + "/enum").c_str()));

                state.mixed_sets.push_back(set);
            }

            return;
        }

        if (action == "expect_create_int_sensor_rejected")
        {
            Require(step.size() >= 2, "expect_create_int_sensor_rejected requires path");
            hsm_sensor_t* sensor = nullptr;
            const auto result = hsm_collector_create_int_sensor(state.collector.value, step[1].c_str(), &sensor);

            if (result == HSM_RESULT_OK)
            {
                hsm_sensor_release(sensor);
                throw std::runtime_error("int sensor create unexpectedly succeeded");
            }

            Require(sensor == nullptr, "rejected int sensor create returned a handle");
            return;
        }

        if (action == "expect_create_last_int_sensor_rejected")
        {
            Require(step.size() >= 3, "expect_create_last_int_sensor_rejected requires path and default value");
            hsm_sensor_t* sensor = nullptr;
            const auto result = hsm_collector_create_last_value_int_sensor(
                state.collector.value,
                step[1].c_str(),
                ToInt(step[2]),
                &sensor);

            if (result == HSM_RESULT_OK)
            {
                hsm_sensor_release(sensor);
                throw std::runtime_error("last int sensor create unexpectedly succeeded");
            }

            Require(sensor == nullptr, "rejected last int sensor create returned a handle");
            return;
        }

        if (action == "expect_create_last_bool_sensor_rejected")
        {
            Require(step.size() >= 3, "expect_create_last_bool_sensor_rejected requires path and default value");
            hsm_sensor_t* sensor = nullptr;
            const auto result = hsm_collector_create_last_value_bool_sensor(
                state.collector.value,
                step[1].c_str(),
                ToBool(step[2]),
                &sensor);

            if (result == HSM_RESULT_OK)
            {
                hsm_sensor_release(sensor);
                throw std::runtime_error("last bool sensor create unexpectedly succeeded");
            }

            Require(sensor == nullptr, "rejected last bool sensor create returned a handle");
            return;
        }

        if (action == "expect_create_last_double_sensor_rejected")
        {
            Require(step.size() >= 3, "expect_create_last_double_sensor_rejected requires path and default value");
            hsm_sensor_t* sensor = nullptr;
            const auto result = hsm_collector_create_last_value_double_sensor(
                state.collector.value,
                step[1].c_str(),
                ToDouble(step[2]),
                &sensor);

            if (result == HSM_RESULT_OK)
            {
                hsm_sensor_release(sensor);
                throw std::runtime_error("last double sensor create unexpectedly succeeded");
            }

            Require(sensor == nullptr, "rejected last double sensor create returned a handle");
            return;
        }

        if (action == "expect_create_last_string_sensor_rejected")
        {
            Require(step.size() >= 3, "expect_create_last_string_sensor_rejected requires path and default value");
            hsm_sensor_t* sensor = nullptr;
            const auto default_value = ExpandTextToken(step[2]);
            const char* default_value_ptr = step[2] == "token:null" ? nullptr : default_value.c_str();
            const auto result = hsm_collector_create_last_value_string_sensor(
                state.collector.value,
                step[1].c_str(),
                default_value_ptr,
                &sensor);

            if (result == HSM_RESULT_OK)
            {
                hsm_sensor_release(sensor);
                throw std::runtime_error("last string sensor create unexpectedly succeeded");
            }

            Require(sensor == nullptr, "rejected last string sensor create returned a handle");
            return;
        }

        if (action == "add_int")
        {
            Require(step.size() >= 5, "add_int requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_int(state.sensors[sensor_index].value, ToInt(step[2]), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_int failed");
            return;
        }

        if (action == "add_bool")
        {
            Require(step.size() >= 5, "add_bool requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_bool(state.sensors[sensor_index].value, ToBool(step[2]), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_bool failed");
            return;
        }

        if (action == "add_double")
        {
            Require(step.size() >= 5, "add_double requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_double(state.sensors[sensor_index].value, ToDouble(step[2]), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_double failed");
            return;
        }

        if (action == "add_string")
        {
            Require(step.size() >= 5, "add_string requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            const auto value = ExpandTextToken(step[2]);
            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_string(state.sensors[sensor_index].value, value.c_str(), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_string failed");
            return;
        }

        if (action == "add_enum")
        {
            Require(step.size() >= 5, "add_enum requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_enum(state.sensors[sensor_index].value, ToInt(step[2]), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_enum failed");
            return;
        }

        if (action == "expect_add_int_rejected")
        {
            Require(step.size() >= 5, "expect_add_int_rejected requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto before = hsm_collector_sent_count(state.collector.value);
            const auto comment = ExpandTextToken(step[4]);

            Require(
                hsm_sensor_add_int(state.sensors[sensor_index].value, ToInt(step[2]), ToRawStatus(step[3]), comment.c_str()) != HSM_RESULT_OK,
                "invalid int add unexpectedly succeeded");
            Require(hsm_collector_sent_count(state.collector.value) == before, "rejected int add should not send");
            return;
        }

        if (action == "expect_add_bool_rejected")
        {
            Require(step.size() >= 5, "expect_add_bool_rejected requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto before = hsm_collector_sent_count(state.collector.value);
            const auto comment = ExpandTextToken(step[4]);

            Require(
                hsm_sensor_add_bool(state.sensors[sensor_index].value, ToBool(step[2]), ToRawStatus(step[3]), comment.c_str()) != HSM_RESULT_OK,
                "invalid bool add unexpectedly succeeded");
            Require(hsm_collector_sent_count(state.collector.value) == before, "rejected bool add should not send");
            return;
        }

        if (action == "expect_add_double_rejected")
        {
            Require(step.size() >= 5, "expect_add_double_rejected requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto before = hsm_collector_sent_count(state.collector.value);
            const auto comment = ExpandTextToken(step[4]);

            Require(
                hsm_sensor_add_double(state.sensors[sensor_index].value, ToDouble(step[2]), ToRawStatus(step[3]), comment.c_str()) !=
                    HSM_RESULT_OK,
                "invalid double add unexpectedly succeeded");
            Require(hsm_collector_sent_count(state.collector.value) == before, "rejected double add should not send");
            return;
        }

        if (action == "expect_add_string_rejected")
        {
            Require(step.size() >= 5, "expect_add_string_rejected requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto before = hsm_collector_sent_count(state.collector.value);
            const auto value = ExpandTextToken(step[2]);
            const auto comment = ExpandTextToken(step[4]);
            const char* value_ptr = step[2] == "token:null" ? nullptr : value.c_str();

            Require(
                hsm_sensor_add_string(state.sensors[sensor_index].value, value_ptr, ToRawStatus(step[3]), comment.c_str()) !=
                    HSM_RESULT_OK,
                "invalid string add unexpectedly succeeded");
            Require(hsm_collector_sent_count(state.collector.value) == before, "rejected string add should not send");
            return;
        }

        if (action == "expect_add_enum_rejected")
        {
            Require(step.size() >= 5, "expect_add_enum_rejected requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto before = hsm_collector_sent_count(state.collector.value);
            const auto comment = ExpandTextToken(step[4]);

            Require(
                hsm_sensor_add_enum(state.sensors[sensor_index].value, ToInt(step[2]), ToRawStatus(step[3]), comment.c_str()) !=
                    HSM_RESULT_OK,
                "invalid enum add unexpectedly succeeded");
            Require(hsm_collector_sent_count(state.collector.value) == before, "rejected enum add should not send");
            return;
        }

        if (action == "dispose_sensor")
        {
            Require(step.size() >= 2, "dispose_sensor requires sensor index");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            hsm_sensor_release(state.sensors[sensor_index].value);
            state.sensors[sensor_index].value = nullptr;
            return;
        }

        if (action == "add_int_sequence")
        {
            Require(step.size() >= 6, "add_int_sequence requires sensor count, values per sensor, start value, status, and comment");
            const auto sensor_count = ToInt(step[1]);
            const auto values_per_sensor = ToInt(step[2]);
            const auto start_value = ToInt(step[3]);
            const auto status = ToStatus(step[4]);
            const auto comment = ExpandTextToken(step[5]);

            Require(sensor_count <= static_cast<int>(state.sensors.size()), "sensor count out of range");

            for (int sensor_index = 0; sensor_index < sensor_count; ++sensor_index)
            {
                for (int value_index = 0; value_index < values_per_sensor; ++value_index)
                {
                    const auto value = start_value + sensor_index * values_per_sensor + value_index;
                    Require(
                        hsm_sensor_add_int(state.sensors[static_cast<size_t>(sensor_index)].value, value, status, comment.c_str()) == HSM_RESULT_OK,
                        "add_int_sequence failed");
                }
            }

            return;
        }

        if (action == "add_int_parallel")
        {
            Require(step.size() >= 6, "add_int_parallel requires worker count, values per worker, sensor count, status, and comment");
            const auto worker_count = ToInt(step[1]);
            const auto values_per_worker = ToInt(step[2]);
            const auto sensor_count = ToInt(step[3]);
            const auto status = ToStatus(step[4]);
            const auto comment = ExpandTextToken(step[5]);

            Require(sensor_count <= static_cast<int>(state.sensors.size()), "sensor count out of range");

            std::vector<std::thread> workers;
            std::exception_ptr first_exception;
            std::mutex exception_mutex;

            for (int worker = 0; worker < worker_count; ++worker)
            {
                workers.emplace_back([&, worker]() {
                    try
                    {
                        for (int value_index = 0; value_index < values_per_worker; ++value_index)
                        {
                            const auto sensor_index = static_cast<size_t>((worker + value_index) % sensor_count);
                            const auto value = worker * values_per_worker + value_index;
                            Require(
                                hsm_sensor_add_int(state.sensors[sensor_index].value, value, status, comment.c_str()) == HSM_RESULT_OK,
                                "add_int_parallel failed");
                        }
                    }
                    catch (...)
                    {
                        std::lock_guard<std::mutex> guard(exception_mutex);
                        if (!first_exception)
                            first_exception = std::current_exception();
                    }
                });
            }

            for (auto& worker : workers)
                worker.join();

            if (first_exception)
                std::rethrow_exception(first_exception);

            return;
        }

        const auto add_mixed_instant_value = [&](size_t set_index, int value, hsm_sensor_status_t status, const std::string& comment) {
            Require(set_index < state.mixed_sets.size(), "mixed set index out of range");
            const auto& set = state.mixed_sets[set_index];
            const auto string_value = "value-" + std::to_string(value);

            Require(
                hsm_sensor_add_bool(state.sensors[set.bool_index].value, value % 2 == 0, status, comment.c_str()) == HSM_RESULT_OK,
                "mixed bool add failed");
            Require(
                hsm_sensor_add_int(state.sensors[set.int_index].value, value, status, comment.c_str()) == HSM_RESULT_OK,
                "mixed int add failed");
            Require(
                hsm_sensor_add_double(state.sensors[set.double_index].value, value + 0.25, status, comment.c_str()) == HSM_RESULT_OK,
                "mixed double add failed");
            Require(
                hsm_sensor_add_string(state.sensors[set.string_index].value, string_value.c_str(), status, comment.c_str()) == HSM_RESULT_OK,
                "mixed string add failed");
            Require(
                hsm_sensor_add_enum(state.sensors[set.enum_index].value, value % 4, status, comment.c_str()) == HSM_RESULT_OK,
                "mixed enum add failed");
        };

        if (action == "add_mixed_instant_sequence")
        {
            Require(step.size() >= 6, "add_mixed_instant_sequence requires set count, values per set, start value, status, and comment");
            const auto set_count = ToInt(step[1]);
            const auto values_per_set = ToInt(step[2]);
            const auto start_value = ToInt(step[3]);
            const auto status = ToStatus(step[4]);
            const auto comment = ExpandTextToken(step[5]);

            Require(set_count <= static_cast<int>(state.mixed_sets.size()), "mixed set count out of range");

            for (int set_index = 0; set_index < set_count; ++set_index)
            {
                for (int value_index = 0; value_index < values_per_set; ++value_index)
                {
                    const auto value = start_value + set_index * values_per_set + value_index;
                    add_mixed_instant_value(static_cast<size_t>(set_index), value, status, comment);
                }
            }

            return;
        }

        if (action == "add_mixed_instant_parallel")
        {
            Require(step.size() >= 6, "add_mixed_instant_parallel requires worker count, values per worker, set count, status, and comment");
            const auto worker_count = ToInt(step[1]);
            const auto values_per_worker = ToInt(step[2]);
            const auto set_count = ToInt(step[3]);
            const auto status = ToStatus(step[4]);
            const auto comment = ExpandTextToken(step[5]);

            Require(set_count <= static_cast<int>(state.mixed_sets.size()), "mixed set count out of range");

            std::vector<std::thread> workers;
            std::exception_ptr first_exception;
            std::mutex exception_mutex;

            for (int worker = 0; worker < worker_count; ++worker)
            {
                workers.emplace_back([&, worker]() {
                    try
                    {
                        for (int value_index = 0; value_index < values_per_worker; ++value_index)
                        {
                            const auto set_index = static_cast<size_t>((worker + value_index) % set_count);
                            const auto value = worker * values_per_worker + value_index;
                            add_mixed_instant_value(set_index, value, status, comment);
                        }
                    }
                    catch (...)
                    {
                        std::lock_guard<std::mutex> guard(exception_mutex);
                        if (!first_exception)
                            first_exception = std::current_exception();
                    }
                });
            }

            for (auto& worker : workers)
                worker.join();

            if (first_exception)
                std::rethrow_exception(first_exception);

            return;
        }

        if (action == "expect_conflicting_mixed_creates_rejected_parallel")
        {
            Require(
                step.size() >= 4,
                "expect_conflicting_mixed_creates_rejected_parallel requires worker count, path count, and path prefix");

            const auto worker_count = ToInt(step[1]);
            const auto path_count = ToInt(step[2]);
            const auto path_prefix = step[3];

            const auto expect_rejected = [](hsm_result_t result, hsm_sensor_t* sensor) {
                if (result == HSM_RESULT_OK)
                {
                    hsm_sensor_release(sensor);
                    throw std::runtime_error("conflicting sensor create succeeded");
                }

                Require(sensor == nullptr, "conflicting sensor create returned a handle");
            };

            std::vector<std::thread> workers;
            std::exception_ptr first_exception;
            std::mutex exception_mutex;

            for (int worker = 0; worker < worker_count; ++worker)
            {
                workers.emplace_back([&, worker]() {
                    try
                    {
                        for (int path_index = worker; path_index < path_count; path_index += worker_count)
                        {
                            const auto path = path_prefix + "/" + std::to_string(path_index);
                            hsm_sensor_t* sensor = nullptr;

                            expect_rejected(
                                hsm_collector_create_bool_sensor(state.collector.value, path.c_str(), &sensor),
                                sensor);

                            sensor = nullptr;
                            expect_rejected(
                                hsm_collector_create_double_sensor(state.collector.value, path.c_str(), &sensor),
                                sensor);

                            sensor = nullptr;
                            expect_rejected(
                                hsm_collector_create_string_sensor(state.collector.value, path.c_str(), &sensor),
                                sensor);

                            sensor = nullptr;
                            expect_rejected(
                                hsm_collector_create_enum_sensor(state.collector.value, path.c_str(), &sensor),
                                sensor);
                        }
                    }
                    catch (...)
                    {
                        std::lock_guard<std::mutex> guard(exception_mutex);
                        if (!first_exception)
                            first_exception = std::current_exception();
                    }
                });
            }

            for (auto& worker : workers)
                worker.join();

            if (first_exception)
                std::rethrow_exception(first_exception);

            return;
        }

        if (action == "repeat_start_stop_add")
        {
            Require(step.size() >= 5, "repeat_start_stop_add requires cycles, sensor index, status, and comment prefix");
            const auto cycles = ToInt(step[1]);
            const auto sensor_index = static_cast<size_t>(ToInt(step[2]));
            const auto status = ToStatus(step[3]);
            const auto comment_prefix = ExpandTextToken(step[4]);

            Require(sensor_index < state.sensors.size(), "sensor index out of range");

            for (int cycle = 0; cycle < cycles; ++cycle)
            {
                Require(hsm_collector_start(state.collector.value) == HSM_RESULT_OK, "repeat start failed");

                const auto comment = comment_prefix + "-" + std::to_string(cycle);
                Require(
                    hsm_sensor_add_int(state.sensors[sensor_index].value, cycle, status, comment.c_str()) == HSM_RESULT_OK,
                    "repeat add failed");

                Require(hsm_collector_stop(state.collector.value) == HSM_RESULT_OK, "repeat stop failed");
            }

            return;
        }

        if (action == "expect_sent_count")
        {
            Require(step.size() >= 2, "expect_sent_count requires count");
            const auto expected = static_cast<size_t>(ToInt(step[1]));
            const auto timeout_ms = step.size() >= 3 ? ToInt(step[2]) * 1000 : 2000;

            Require(
                WaitForSentCountEquals(state.collector.value, expected, timeout_ms),
                ("sent count did not match: expected " + step[1] +
                 ", got " + std::to_string(hsm_collector_sent_count(state.collector.value)))
                    .c_str());
            return;
        }

        if (action == "expect_sent_count_between")
        {
            Require(step.size() >= 4, "expect_sent_count_between requires min, max, and timeout");
            const auto minimum = static_cast<size_t>(ToInt(step[1]));
            const auto maximum = static_cast<size_t>(ToInt(step[2]));

            Require(
                WaitForSentCountAtLeast(state.collector.value, minimum, ToInt(step[3]) * 1000),
                "sent count did not reach the expected minimum");

            const auto count = hsm_collector_sent_count(state.collector.value);
            Require(count <= maximum, ("sent count exceeded the expected maximum: " + std::to_string(count)).c_str());
            return;
        }

        if (action == "dump_payloads_to")
        {
            // Differential-fuzzer support: canonical payload texts, one per line, LF endings
            // (binary mode defeats Windows CRLF translation) — byte-comparable with the C# dump.
            Require(step.size() >= 2, "dump_payloads_to requires a file path");

            std::ofstream output(step[1], std::ios::binary | std::ios::trunc);
            Require(static_cast<bool>(output), "cannot open payload dump file");

            const auto count = hsm_collector_sent_count(state.collector.value);
            for (size_t i = 0; i < count; ++i)
            {
                // The spike's instant wire json carries a UnixTimeMs field the canonical C#
                // text does not have — strip it so the dumps are byte-comparable.
                auto line = SentJson(state.collector.value, i);
                const std::string time_key = ",\"UnixTimeMs\":";
                const auto time_field = line.find(time_key);
                if (time_field != std::string::npos)
                {
                    auto end = time_field + time_key.size();
                    while (end < line.size() && (line[end] == '-' || (line[end] >= '0' && line[end] <= '9')))
                        ++end;
                    line.erase(time_field, end - time_field);
                }

                // A bar's canonical "StdDev" is native-only (owner decision 2026-10-07, #1529): the
                // managed text has no such field, so drop it to keep the dumps byte-comparable.
                const std::string stddev_key = "\"StdDev\":";
                const auto stddev_field = line.find(stddev_key);
                if (stddev_field != std::string::npos)
                {
                    const auto comma = line.find(',', stddev_field);
                    if (comma != std::string::npos)
                        line.erase(stddev_field, comma + 1 - stddev_field);
                }

                output << line << '\n';
            }
            return;
        }

        if (action == "expect_registration_count")
        {
            Require(step.size() >= 2, "expect_registration_count requires count");
            const auto expected = static_cast<size_t>(ToInt(step[1]));
            const auto timeout_ms = step.size() >= 3 ? ToInt(step[2]) * 1000 : 2000;

            Require(
                WaitForRegistrationCountEquals(state.collector.value, expected, timeout_ms),
                ("registration count did not match: expected " + step[1] +
                 ", got " + std::to_string(hsm_collector_registration_count(state.collector.value)))
                    .c_str());
            return;
        }

        if (action == "expect_registration_contains")
        {
            Require(step.size() >= 3, "expect_registration_contains requires index and substring");
            Contains(RegistrationJson(state.collector.value, ResolveRegistrationIndex(state, step[1])), step[2]);
            return;
        }

        // A module's log folder (#2118 part 4). token:null passes a NULL folder.
        if (action == "report_log_folder" || action == "expect_report_log_folder_refused")
        {
            Require(step.size() >= 2, (action + " requires folder").c_str());
            const auto folder = ExpandTextToken(step[1]);
            const char* folder_ptr = step[1] == "token:null" ? nullptr : folder.c_str();
            const auto result = hsm_collector_report_log_folder(state.collector.value, folder_ptr);
            if (action == "report_log_folder")
                Require(result == HSM_RESULT_OK, ("report_log_folder was refused: " + std::string(hsm_collector_last_error(state.collector.value))).c_str());
            else
                Require(result != HSM_RESULT_OK, "report_log_folder was expected to be refused");
            return;
        }

        // The folder with the kinds the module declares (#2118 part 5b): four text tokens per kind
        // (name|mask|start_pattern|vrl), token:null a NULL pointer; none for a call that declares no kind.
        if (action == "report_log_folder_with_kinds" || action == "expect_report_log_folder_with_kinds_refused")
        {
            Require(step.size() >= 2 && (step.size() - 2) % 4 == 0,
                    (action + " requires folder and four args per kind (name|mask|start_pattern|vrl)").c_str());
            std::vector<std::string> texts;
            texts.reserve(step.size() - 1);
            for (size_t i = 1; i < step.size(); ++i)
                texts.push_back(ExpandTextToken(step[i]));
            const auto pointer = [&](size_t i) { return step[i] == "token:null" ? nullptr : texts[i - 1].c_str(); };

            std::vector<hsm_log_kind_t> kinds;
            for (size_t i = 2; i < step.size(); i += 4)
                kinds.push_back(hsm_log_kind_t{ pointer(i), pointer(i + 1), pointer(i + 2), pointer(i + 3) });

            const auto result = hsm_collector_report_log_folder_with_kinds(state.collector.value, pointer(1), kinds.data(), kinds.size());
            if (action == "report_log_folder_with_kinds")
                Require(result == HSM_RESULT_OK,
                        ("report_log_folder_with_kinds was refused: " + std::string(hsm_collector_last_error(state.collector.value))).c_str());
            else
                Require(result != HSM_RESULT_OK, "report_log_folder_with_kinds was expected to be refused");
            return;
        }

        if (action == "expect_log_folder_report_count")
        {
            Require(step.size() >= 2, "expect_log_folder_report_count requires count");
            const auto expected = static_cast<size_t>(ToInt(step[1]));
            const auto timeout_ms = step.size() >= 3 ? ToInt(step[2]) * 1000 : 2000;

            Require(
                WaitForLogFolderReportCountEquals(state.collector.value, expected, timeout_ms),
                ("log folder report count did not match: expected " + step[1] +
                 ", got " + std::to_string(hsm_collector_log_folder_report_count(state.collector.value)))
                    .c_str());
            return;
        }

        if (action == "expect_log_folder_report_contains")
        {
            Require(step.size() >= 3, "expect_log_folder_report_contains requires index and substring");
            Contains(LogFolderReportJson(state.collector.value, ResolveLogFolderReportIndex(state, step[1])), step[2]);
            return;
        }

        if (action == "expect_payload_contains")
        {
            Require(step.size() >= 3, "expect_payload_contains requires index and substring");
            const auto payload = SentJson(state.collector.value, ResolvePayloadIndex(state, step[1]));
            Contains(payload, step[2]);
            return;
        }

        if (action == "expect_payload_not_contains")
        {
            Require(step.size() >= 3, "expect_payload_not_contains requires index and substring");
            const auto payload = SentJson(state.collector.value, ResolvePayloadIndex(state, step[1]));
            NotContains(payload, step[2]);
            return;
        }

        if (action == "expect_comment_length")
        {
            Require(step.size() >= 3, "expect_comment_length requires index and length");
            const auto payload = SentJson(state.collector.value, static_cast<size_t>(ToInt(step[1])));
            const auto comment = CommentFromPayload(payload);
            Require(comment.size() == static_cast<size_t>(ToInt(step[2])), "comment length did not match");
            return;
        }

        if (action == "expect_time_marker_comments")
        {
            Require(step.size() >= 3, "expect_time_marker_comments requires a prefix and a count");
            const auto& prefix = step[1];
            const auto expected = static_cast<size_t>(ToInt(step[2]));
            const auto count = hsm_collector_sent_count(state.collector.value);

            size_t matched = 0;
            for (size_t index = 0; index < count; ++index)
            {
                const auto comment = CommentFromPayload(SentJson(state.collector.value, index));
                if (comment.rfind(prefix + ": ", 0) != 0)
                    continue;

                Require(
                    IsTimeMarkerComment(comment, prefix),
                    ("marker comment is not '" + prefix + ": dd/MM/yyyy HH:mm:ss': " + comment).c_str());
                ++matched;
            }

            Require(
                matched == expected,
                ("expected " + step[2] + " '" + prefix + ":' marker comment(s), got " + std::to_string(matched)).c_str());
            return;
        }

        if (action == "expect_all_payloads_contain")
        {
            Require(step.size() >= 2, "expect_all_payloads_contain requires substring");
            const auto count = hsm_collector_sent_count(state.collector.value);

            for (size_t index = 0; index < count; ++index)
                Contains(SentJson(state.collector.value, index), step[1]);

            return;
        }

        if (action == "expect_payload_value_sequence")
        {
            Require(step.size() >= 4, "expect_payload_value_sequence requires start payload index, count, and start value");
            const auto start_payload_index = static_cast<size_t>(ToInt(step[1]));
            const auto count = ToInt(step[2]);
            const auto start_value = ToInt(step[3]);

            for (int offset = 0; offset < count; ++offset)
            {
                const auto payload = SentJson(state.collector.value, start_payload_index + static_cast<size_t>(offset));
                Contains(payload, "\"Value\":" + std::to_string(start_value + offset));
            }

            return;
        }

        if (action == "expect_payload_type_counts")
        {
            Require(step.size() >= 6, "expect_payload_type_counts requires bool, int, double, string, and enum counts");

            const auto count_type = [&](const std::string& type) {
                auto actual = 0;
                const auto sent_count = hsm_collector_sent_count(state.collector.value);

                for (size_t index = 0; index < sent_count; ++index)
                {
                    if (SentJson(state.collector.value, index).find(type) != std::string::npos)
                        actual++;
                }

                return actual;
            };

            Require(count_type("\"Type\":0,") == ToInt(step[1]), "bool type count did not match");
            Require(count_type("\"Type\":1,") == ToInt(step[2]), "int type count did not match");
            Require(count_type("\"Type\":2,") == ToInt(step[3]), "double type count did not match");
            Require(count_type("\"Type\":3,") == ToInt(step[4]), "string type count did not match");
            Require(count_type("\"Type\":10,") == ToInt(step[5]), "enum type count did not match");
            return;
        }

        if (action == "create_collector_with_limits")
        {
            Require(step.size() >= 4, "create_collector_with_limits requires max queue, max package, and collect period");
            auto options = TestOptions();
            options.max_queue_size = ToInt(step[1]);
            options.max_values_in_package = ToInt(step[2]);
            options.package_collect_period_ms = ToInt(step[3]);
            state.collector = CreateCollector(options);
            return;
        }

        if (action == "create_int_bar_sensor")
        {
            Require(step.size() >= 4, "create_int_bar_sensor requires path, bar period, and post period");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_create_int_bar_sensor(
                    state.collector.value, path.c_str(), std::stoll(step[2]), std::stoll(step[3]), &sensor.value) == HSM_RESULT_OK,
                "int bar sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_double_bar_sensor")
        {
            Require(step.size() >= 5, "create_double_bar_sensor requires path, bar period, post period, and precision");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_create_double_bar_sensor(
                    state.collector.value, path.c_str(), std::stoll(step[2]), std::stoll(step[3]), ToInt(step[4]), &sensor.value) == HSM_RESULT_OK,
                "double bar sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_sampled_double_bar_sensor")
        {
            // #1428: a bar fed by a driver-owned sample source (the n-th sample is n) at bar_tick_ms,
            // posting partial bars every post_period_ms — the metric-driven default-bar machinery with
            // fixture-sized periods, reached through the test hook (the catalog uses 5 min/5 s/15 s).
            Require(step.size() >= 6, "create_sampled_double_bar_sensor requires path, bar period, tick, post period, and precision");
            const auto path = ExpandTextToken(step[1]);
            state.sampled_counters.emplace_back("/" + path, std::make_unique<std::atomic<int>>(0));
            Require(
                hsm_collector_set_metric_source_factory_ex(state.collector.value, &ConformanceMetricFactory, &state) ==
                    HSM_RESULT_OK,
                "installing the sampled-bar source factory failed");

            SensorHandle sensor;
            Require(
                hsm_collector_test_create_sampled_bar_sensor(
                    state.collector.value, path.c_str(), 0, std::stoll(step[2]), std::stoll(step[3]), std::stoll(step[4]),
                    ToInt(step[5]), &sensor.value) == HSM_RESULT_OK,
                "sampled double bar sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_failing_metric_sensor")
        {
            // #1426: a Double value sensor whose metric source fails EVERY read with `message` and
            // stays usable. C# registers a monitoring sensor whose GetValue throws the same message.
            Require(step.size() >= 4, "create_failing_metric_sensor requires path, post period, and message");
            const auto path = ExpandTextToken(step[1]);
            state.failing_sources.emplace_back("/" + path, std::make_unique<std::string>(ExpandTextToken(step[3])));
            Require(
                hsm_collector_set_metric_source_factory_ex(state.collector.value, &ConformanceMetricFactory, &state) ==
                    HSM_RESULT_OK,
                "installing the failing source factory failed");

            SensorHandle sensor;
            Require(
                hsm_collector_create_metric_double_sensor(
                    state.collector.value, path.c_str(), std::stoll(step[2]), &sensor.value) == HSM_RESULT_OK,
                "failing metric sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_disk_prediction_sensor")
        {
            // #1426: the "Free space on disk prediction" machinery with fixture-sized periods (the
            // catalog runs 5 min posts / 30 s sampling / 6 calibration requests).
            Require(
                step.size() >= 7,
                "create_disk_prediction_sensor requires path, calibration requests, post period, refresh period, "
                "start free space, and drain per second");
            const auto path = ExpandTextToken(step[1]);
            state.prediction_sources.emplace_back(
                "/" + path,
                std::make_unique<ScriptedDiskPrediction>(
                    std::stoll(step[2]), std::stoll(step[4]), ToDouble(step[5]), ToDouble(step[6])));
            Require(
                hsm_collector_set_metric_source_factory_ex(state.collector.value, &ConformanceMetricFactory, &state) ==
                    HSM_RESULT_OK,
                "installing the prediction source factory failed");

            SensorHandle sensor;
            Require(
                hsm_collector_test_create_metric_timespan_sensor(
                    state.collector.value, path.c_str(), std::stoll(step[3]), &sensor.value) == HSM_RESULT_OK,
                "disk prediction sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_int_bar_sensor_with_partial_posts")
        {
            // #1428: a push-fed IntBar on the built-in bar schedule (tick roll + partial posts) — the
            // native queue-diagnostic / network-speed bar machinery with fixture-sized periods. No sample
            // source is registered for it, so the collector leaves it push-fed (values via add_bar_int).
            Require(step.size() >= 5, "create_int_bar_sensor_with_partial_posts requires path, bar period, tick, and post period");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_test_create_sampled_bar_sensor(
                    state.collector.value, path.c_str(), 1, std::stoll(step[2]), std::stoll(step[3]), std::stoll(step[4]), 0,
                    &sensor.value) == HSM_RESULT_OK,
                "partial-posting int bar sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_double_bar_sensor_full_options")
        {
            Require(step.size() >= 17, "create_double_bar_sensor_full_options requires 16 args");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[16]);

            hsm_sensor_options_t options = hsm_sensor_options_default();
            options.ttl_ms = static_cast<int64_t>(std::stoll(step[5]));
            options.unit = ToInt(step[6]);
            // step[7] (display_unit) is reserved/ignored for bars (always DisplayUnit:null); fixtures pass -1.
            options.description = description.c_str();
            options.keep_history_ms = static_cast<int64_t>(std::stoll(step[8]));
            options.self_destroy_ms = static_cast<int64_t>(std::stoll(step[9]));
            options.statistics = ToInt(step[10]);
            options.is_singleton = ToInt(step[11]);
            options.aggregate_data = ToInt(step[12]);
            options.enable_grafana = ToInt(step[13]);
            options.is_computer_sensor = ToBool(step[14]);
            options.sensor_location = ToInt(step[15]);
            // Optional trailing DefaultAlertsOptions bitmask (absent => 0).
            if (step.size() >= 18)
                options.default_alert_options = static_cast<int64_t>(std::stoll(step[17]));

            SensorHandle sensor;
            Require(
                hsm_collector_create_double_bar_sensor_with_options(
                    state.collector.value, path.c_str(), std::stoll(step[2]), std::stoll(step[3]), ToInt(step[4]), &options, &sensor.value) ==
                    HSM_RESULT_OK,
                "create_double_bar_sensor_full_options failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_bar_int")
        {
            Require(step.size() >= 3, "add_bar_int requires sensor index and value");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            Require(
                hsm_sensor_add_bar_int(state.sensors[sensor_index].value, ToInt(step[2])) == HSM_RESULT_OK,
                "add_bar_int failed");
            return;
        }

        if (action == "add_bar_double")
        {
            Require(step.size() >= 3, "add_bar_double requires sensor index and value");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            Require(
                hsm_sensor_add_bar_double(state.sensors[sensor_index].value, ToDouble(step[2])) == HSM_RESULT_OK,
                "add_bar_double failed");
            return;
        }

        if (action == "add_bar_int_sequence")
        {
            Require(step.size() >= 5, "add_bar_int_sequence requires sensor index, count, start value, and step");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto count = ToInt(step[2]);
            const auto start_value = ToInt(step[3]);
            const auto value_step = ToInt(step[4]);

            for (int index = 0; index < count; ++index)
                Require(
                    hsm_sensor_add_bar_int(state.sensors[sensor_index].value, start_value + index * value_step) == HSM_RESULT_OK,
                    "add_bar_int_sequence failed");

            return;
        }

        if (action == "add_bar_int_parallel")
        {
            Require(step.size() >= 5, "add_bar_int_parallel requires sensor index, worker count, values per worker, and start value");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto worker_count = ToInt(step[2]);
            const auto values_per_worker = ToInt(step[3]);
            const auto start_value = ToInt(step[4]);

            std::vector<std::thread> workers;
            std::exception_ptr first_exception;
            std::mutex exception_mutex;

            for (int worker = 0; worker < worker_count; ++worker)
            {
                workers.emplace_back([&, worker]() {
                    try
                    {
                        for (int value_index = 0; value_index < values_per_worker; ++value_index)
                        {
                            const auto value = start_value + worker * values_per_worker + value_index;
                            Require(
                                hsm_sensor_add_bar_int(state.sensors[sensor_index].value, value) == HSM_RESULT_OK,
                                "add_bar_int_parallel failed");
                        }
                    }
                    catch (...)
                    {
                        std::lock_guard<std::mutex> guard(exception_mutex);
                        if (!first_exception)
                            first_exception = std::current_exception();
                    }
                });
            }

            for (auto& worker : workers)
                worker.join();

            if (first_exception)
                std::rethrow_exception(first_exception);

            return;
        }

        if (action == "add_int_bar_partial")
        {
            Require(step.size() >= 8, "add_int_bar_partial requires sensor index, min, max, mean, first, last, and count");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            Require(
                hsm_sensor_add_bar_int_partial(
                    state.sensors[sensor_index].value,
                    ToInt(step[2]), ToInt(step[3]), ToInt(step[4]), ToInt(step[5]), ToInt(step[6]), ToInt(step[7])) == HSM_RESULT_OK,
                "add_int_bar_partial failed");
            return;
        }

        if (action == "add_double_bar_partial")
        {
            Require(step.size() >= 8, "add_double_bar_partial requires sensor index, min, max, mean, first, last, and count");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            Require(
                hsm_sensor_add_bar_double_partial(
                    state.sensors[sensor_index].value,
                    ToDouble(step[2]), ToDouble(step[3]), ToDouble(step[4]), ToDouble(step[5]), ToDouble(step[6]), ToInt(step[7])) == HSM_RESULT_OK,
                "add_double_bar_partial failed");
            return;
        }

        if (action == "sleep_ms")
        {
            Require(step.size() >= 2, "sleep_ms requires milliseconds");
            std::this_thread::sleep_for(std::chrono::milliseconds(ToInt(step[1])));
            return;
        }

        if (action == "set_sender_fail_next")
        {
            Require(step.size() >= 2, "set_sender_fail_next requires count");
            hsm_collector_set_send_fail_next(state.collector.value, ToInt(step[1]));
            return;
        }

        if (action == "set_sender_hang")
        {
            hsm_collector_set_send_hang(state.collector.value, true);
            return;
        }

        // (#1480) Wait until a data send is parked in the hang: its package has left the queue.
        if (action == "wait_sender_parked")
        {
            Require(step.size() >= 2, "wait_sender_parked requires a timeout in seconds");
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(ToInt(step[1]));
            while (hsm_collector_test_hung_send_count(state.collector.value) == 0 &&
                   std::chrono::steady_clock::now() < deadline)
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
            Require(hsm_collector_test_hung_send_count(state.collector.value) > 0, "no data send was parked in the hang");
            return;
        }

        // (#1480) Lift the hang: a parked send continues (and consumes a charged fail token), later
        // sends are no longer blocked.
        if (action == "release_sender_hang")
        {
            hsm_collector_set_send_hang(state.collector.value, false);
            return;
        }

        // ---- the stop drain (#1751): stop_drain_contract, stop_drain_registration_contract ----

        // The terminal stop; the handle stays readable until the case ends.
        if (action == "dispose")
        {
            hsm_collector_dispose(state.collector.value);
            return;
        }

        // A send blocks until the stop path cancels it; that cancellation ends the hang.
        if (action == "set_sender_hang_until_cancelled")
        {
            Require(!SendsToRecordingServer(state),
                    "set_sender_hang_until_cancelled is a verb of the in-memory sender; a create_collector_sending_registrations case uses set_sender_mode");
            hsm_collector_test_set_send_hang_until_cancelled(state.collector.value);
            return;
        }

        // What the sender does with every send of every kind from now on: up, down, hung.
        if (action == "set_sender_mode")
        {
            Require(step.size() >= 2, "set_sender_mode requires a mode");
            const auto& mode = step[1];
            Require(mode == "up" || mode == "down" || mode == "hung", ("set_sender_mode: unknown mode '" + mode + "' (up, down, hung)").c_str());
#if defined(HSM_COLLECTOR_HTTP)
            if (state.send_record_server)
            {
                // The sender of the case is a server: down answers 503, hung never answers.
                using Answer = hsm::test::HttpRecordingServer::Answer;
                state.send_record_server->SetAnswer(mode == "up" ? Answer::Ok : (mode == "down" ? Answer::Unavailable : Answer::Never));
                return;
            }
#endif
            hsm_collector_test_set_send_mode(state.collector.value, mode == "up" ? 0 : (mode == "down" ? 1 : 2));
            return;
        }

        // A collector whose registrations reach the sender of the case. The in-memory sender of
        // the native collector is never sent one (a registration is a request of the wire), so
        // the case runs on the HTTP transport against a recording server, in the HTTP build only.
        if (action == "create_collector_sending_registrations")
        {
            Require(step.size() >= 4, "create_collector_sending_registrations requires max values in package, collect period and request timeout");
#if defined(HSM_COLLECTOR_HTTP)
            state.send_record_server = std::make_unique<hsm::test::HttpRecordingServer>();
            Require(state.send_record_server->Port() != 0, "the recording server of the case did not start");

            auto options = TestOptions();
            options.access_key = "conformance-key";
            options.client_name = "conformance-client";
            options.server_address = "http://127.0.0.1";
            options.port = state.send_record_server->Port();
            options.allow_plaintext_transport = true;
            options.max_values_in_package = ToInt(step[1]);
            options.package_collect_period_ms = ToInt(step[2]);
            options.request_timeout_ms = ToInt(step[3]);
            state.collector = CreateCollector(options);
            Require(hsm_collector_use_http_transport(state.collector.value) == HSM_RESULT_OK, "the HTTP transport must install");
            return;
#else
            throw std::runtime_error(
                "create_collector_sending_registrations needs the HTTP build (HSM_COLLECTOR_HTTP): the in-memory sender of the native "
                "collector is never sent a registration");
#endif
        }

        // The sends of one kind the collector has started so far, whatever became of them.
        if (action == "expect_send_attempts")
        {
            Require(step.size() >= 3, "expect_send_attempts requires a kind and a count");
            const auto& kind = ParseSendKind(step[1]);
            Require(kind != "registration" || SendsToRecordingServer(state),
                    "expect_send_attempts|registration: the in-memory sender of the native collector is never sent a registration; "
                    "a case that counts them is created with create_collector_sending_registrations");

            const auto expected = static_cast<std::ptrdiff_t>(ToInt(step[2]));
            const auto started = [&] {
                const auto sends = StartedSends(state);
                return std::count(sends.begin(), sends.end(), kind);
            };

            if (step.size() >= 4)
            {
                const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(ToInt(step[3]));
                while (started() != expected && std::chrono::steady_clock::now() < deadline)
                    std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }

            const auto actual = started();
            Require(actual == expected,
                    ("expected " + step[2] + " " + kind + " send(s) started, got " + std::to_string(actual)).c_str());
            return;
        }

        // Every send the collector has started so far, by kind, in the order of their start.
        if (action == "expect_sends")
        {
            Require(step.size() >= 2, "expect_sends requires the kinds, separated by commas");
            std::vector<std::string> expected;
            std::stringstream kinds(step[1]);
            for (std::string kind; std::getline(kinds, kind, ',');)
                expected.push_back(ParseSendKind(kind));

            const auto actual = StartedSends(state);
            Require(actual == expected, ("expected the sends " + JoinSends(expected) + ", got " + JoinSends(actual)).c_str());
            return;
        }

        // (#1750) Of the registrations the recording server delivered (a POST to /commands it
        // answered 200), the last one of the sensor whose path ends with the suffix: what a server
        // holds of that sensor. The bodies are read with a JSON library, not by hand.
        if (action == "expect_last_delivered_registration")
        {
            Require(step.size() >= 3, "expect_last_delivered_registration requires a path suffix and a description");
            Require(SendsToRecordingServer(state),
                    "expect_last_delivered_registration reads what the server was sent: a case that uses it is created with "
                    "create_collector_sending_registrations");
#if defined(HSM_COLLECTOR_HTTP)
            const auto& suffix = step[1];
            bool found = false;
            std::string description;
            for (const auto& request : state.send_record_server->Requests())
            {
                if (request.path != "/api/sensors/commands" || request.status != 200)
                    continue;

                const auto commands = nlohmann::json::parse(request.body, nullptr, /*allow_exceptions=*/false);
                Require(commands.is_array(), ("a registration request is not a JSON array: " + request.body).c_str());
                for (const auto& command : commands)
                {
                    const auto path = command.find("Path");
                    if (path == command.end() || !path->is_string())
                        continue;
                    const auto& text = path->get_ref<const std::string&>();
                    if (text.size() < suffix.size() || text.compare(text.size() - suffix.size(), suffix.size(), suffix) != 0)
                        continue;

                    found = true;
                    const auto field = command.find("Description");
                    description = field != command.end() && field->is_string() ? field->get<std::string>() : "null";
                }
            }

            Require(found, ("no registration of a path ending with '" + suffix + "' was delivered").c_str());
            Require(description == step[2],
                    ("the last delivered registration of '" + suffix + "' has the description '" + description + "', expected '" +
                     step[2] + "'")
                        .c_str());
#endif
            return;
        }

        if (action == "stop_expect_under_ms")
        {
            Require(step.size() >= 2, "stop_expect_under_ms requires a bound in milliseconds");

            const auto started = std::chrono::steady_clock::now();
            Require(hsm_collector_stop(state.collector.value) == HSM_RESULT_OK, "collector stop failed");
            const auto elapsed_ms = std::chrono::duration_cast<std::chrono::milliseconds>(
                                        std::chrono::steady_clock::now() - started)
                                        .count();

            Require(
                elapsed_ms < ToInt(step[1]),
                ("stop took " + std::to_string(elapsed_ms) + " ms, expected under " + step[1] + " ms").c_str());
            return;
        }

        if (action == "expect_bar_field")
        {
            Require(step.size() >= 4, "expect_bar_field requires payload index, field, and expected value");

            const auto raw_index = ToInt(step[1]);
            const auto sent_count = hsm_collector_sent_count(state.collector.value);
            size_t payload_index;
            if (raw_index < 0)
            {
                Require(static_cast<size_t>(-raw_index) <= sent_count, "negative payload index out of range");
                payload_index = sent_count - static_cast<size_t>(-raw_index);
            }
            else
            {
                payload_index = static_cast<size_t>(raw_index);
            }

            const auto payload = SentJson(state.collector.value, payload_index);
            const auto& field = step[2];

            static const std::map<std::string, std::string> field_keys = {
                { "type", "Type" },
                { "min", "Min" },
                { "max", "Max" },
                { "mean", "Mean" },
                { "stddev", "StdDev" },
                { "first", "First" },
                { "last", "Last" },
                { "count", "Count" },
                { "status", "Status" },
            };

            const auto key = field_keys.find(field);
            Require(key != field_keys.end(), ("unknown bar field: " + field).c_str());

            const auto actual_text = NumberFieldFromPayload(payload, key->second);

            if (field == "type" || field == "count" || field == "status")
            {
                Require(
                    std::stoll(actual_text) == static_cast<long long>(ToInt(step[3])),
                    ("bar field " + field + " mismatch: expected " + step[3] + ", got " + actual_text).c_str());
            }
            else
            {
                // Tolerant numeric compare (relative 1e-9) — sidesteps double formatting
                // differences between the C# and C++ payload texts.
                const auto actual = std::stod(actual_text);
                const auto expected = ToDouble(step[3]);
                const auto tolerance = std::max(1e-12, std::abs(expected) * 1e-9);

                Require(
                    std::abs(actual - expected) <= tolerance,
                    ("bar field " + field + " mismatch: expected " + step[3] + ", got " + actual_text).c_str());
            }

            return;
        }

        if (action == "expect_bar_open_close_aligned")
        {
            Require(step.size() >= 3, "expect_bar_open_close_aligned requires payload index and period");
            const auto payload = SentJson(state.collector.value, static_cast<size_t>(ToInt(step[1])));
            const auto period = std::stoll(step[2]);
            const auto open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));
            const auto close = std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs"));

            Require(close - open == period, "bar close - open should equal the bar period");
            Require(open % period == 0, "bar open time should be aligned to the bar period");
            return;
        }

        if (action == "expect_all_bars_aligned")
        {
            Require(step.size() >= 2, "expect_all_bars_aligned requires period");
            const auto period = std::stoll(step[1]);
            const auto sent_count = hsm_collector_sent_count(state.collector.value);
            size_t bars = 0;

            for (size_t index = 0; index < sent_count; ++index)
            {
                const auto payload = SentJson(state.collector.value, index);
                if (!IsBarPayload(payload))
                    continue;

                ++bars;
                const auto open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));
                const auto close = std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs"));
                Require(close - open == period, "bar close - open should equal the bar period");
                Require(open % period == 0, "bar open time should be aligned to the bar period");
            }

            Require(bars > 0, "expected at least one bar payload");
            return;
        }

        if (action == "expect_bar_open_times_increasing")
        {
            const auto sent_count = hsm_collector_sent_count(state.collector.value);
            long long previous_open = -1;
            bool has_previous = false;

            for (size_t index = 0; index < sent_count; ++index)
            {
                const auto payload = SentJson(state.collector.value, index);
                if (!IsBarPayload(payload))
                    continue;

                const auto open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));

                if (has_previous)
                    Require(previous_open < open, "bar open times should be strictly increasing");

                previous_open = open;
                has_previous = true;
            }

            return;
        }

        if (action == "expect_bar_open_times_nondecreasing")
        {
            const auto bars = BarPayloadsInDeliveryOrder(state.collector.value);
            Require(!bars.empty(), "expected at least one bar payload");
            for (size_t index = 1; index < bars.size(); ++index)
                Require(bars[index - 1].open <= bars[index].open, "bar open times should never decrease in delivery order");
            return;
        }

        if (action == "expect_partial_bars_accumulate")
        {
            // Every payload of one OpenTime is a snapshot of the same bar: same CloseTime and First,
            // Count never shrinking in delivery order.
            const auto bars = BarPayloadsInDeliveryOrder(state.collector.value);
            Require(!bars.empty(), "expected at least one bar payload");
            std::map<long long, BarPayloadFields> latest;
            for (const auto& bar : bars)
            {
                const auto previous = latest.find(bar.open);
                if (previous != latest.end())
                {
                    Require(previous->second.close == bar.close, "partials of one bar should share CloseTime");
                    Require(previous->second.first == bar.first, "partials of one bar should share First");
                    Require(previous->second.count <= bar.count, "partials of one bar should never lose Count");
                }
                latest[bar.open] = bar;
            }
            return;
        }

        if (action == "expect_bar_posts_sharing_open_time_at_least")
        {
            Require(step.size() >= 2, "expect_bar_posts_sharing_open_time_at_least requires a minimum");
            std::map<long long, int> per_open;
            int largest = 0;
            for (const auto& bar : BarPayloadsInDeliveryOrder(state.collector.value))
                largest = (std::max)(largest, ++per_open[bar.open]);
            Require(largest >= ToInt(step[1]), "too few bar posts share one OpenTime");
            return;
        }

        if (action == "expect_distinct_bar_open_times_at_least")
        {
            Require(step.size() >= 2, "expect_distinct_bar_open_times_at_least requires a minimum");
            std::set<long long> opens;
            for (const auto& bar : BarPayloadsInDeliveryOrder(state.collector.value))
                opens.insert(bar.open);
            Require(static_cast<int>(opens.size()) >= ToInt(step[1]), "too few distinct bar OpenTimes");
            return;
        }

        // (#1480) Sum of the values in the bars of one sensor: Mean x Count of the LAST payload of each
        // OpenTime (partial posts are snapshots of one bar), over the bars whose Path ends with the
        // suffix. Exact only when each bar's mean is exact — design the fixture accordingly.
        if (action == "expect_bar_sum")
        {
            Require(step.size() >= 3, "expect_bar_sum requires a path suffix and the expected sum");
            const std::string path_end = step[1] + "\"";
            std::map<long long, double> latest;
            const auto sent_count = hsm_collector_sent_count(state.collector.value);
            for (size_t index = 0; index < sent_count; ++index)
            {
                const auto payload = SentJson(state.collector.value, index);
                if (!IsBarPayload(payload) || payload.find(path_end) == std::string::npos)
                    continue;

                latest[std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"))] =
                    std::stod(NumberFieldFromPayload(payload, "Mean")) *
                    static_cast<double>(std::stoll(NumberFieldFromPayload(payload, "Count")));
            }

            double sum = 0.0;
            for (const auto& bar : latest)
                sum += bar.second;

            Require(
                std::abs(sum - std::stod(step[2])) < 1e-9,
                ("bar sum mismatch for " + step[1] + ": expected " + step[2] + ", got " + std::to_string(sum)).c_str());
            return;
        }

        if (action == "expect_bar_count_total")
        {
            Require(step.size() >= 2, "expect_bar_count_total requires expected total");
            const auto sent_count = hsm_collector_sent_count(state.collector.value);
            long long total = 0;

            for (size_t index = 0; index < sent_count; ++index)
            {
                const auto payload = SentJson(state.collector.value, index);
                if (IsBarPayload(payload))
                    total += std::stoll(NumberFieldFromPayload(payload, "Count"));
            }

            Require(
                total == static_cast<long long>(ToInt(step[1])),
                ("bar count total mismatch: expected " + step[1] + ", got " + std::to_string(total)).c_str());
            return;
        }

        if (action == "expect_each_value_once")
        {
            Require(step.size() >= 3, "expect_each_value_once requires start value and count");
            const auto start_value = ToInt(step[1]);
            const auto count = ToInt(step[2]);
            const auto sent_count = hsm_collector_sent_count(state.collector.value);

            std::vector<long long> values;
            for (size_t index = 0; index < sent_count; ++index)
            {
                const auto payload = SentJson(state.collector.value, index);
                if (payload.find("\"Type\":1,") != std::string::npos)
                    values.push_back(std::stoll(NumberFieldFromPayload(payload, "Value")));
            }

            Require(values.size() == static_cast<size_t>(count), "int payload count should equal the expected value count");

            const std::set<long long> distinct(values.begin(), values.end());
            Require(distinct.size() == values.size(), "values should be delivered without duplicates");

            for (int value = start_value; value < start_value + count; ++value)
                Require(distinct.count(value) == 1, ("missing value: " + std::to_string(value)).c_str());

            return;
        }

        if (action == "create_rate_sensor")
        {
            Require(step.size() >= 3, "create_rate_sensor requires path and post period");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_create_rate_sensor(state.collector.value, path.c_str(), std::stoll(step[2]), &sensor.value) == HSM_RESULT_OK,
                "rate sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_rate_sensor_full_options")
        {
            Require(step.size() >= 15, "create_rate_sensor_full_options requires 14 args");
            const auto path = ExpandTextToken(step[1]);
            const auto description = ExpandTextToken(step[14]);

            hsm_sensor_options_t options = hsm_sensor_options_default();
            options.ttl_ms = static_cast<int64_t>(std::stoll(step[3]));
            options.unit = ToInt(step[4]);         // -1 => rate default OriginalUnit ValueInSecond (3000)
            options.display_unit = ToInt(step[5]); // -1 => rate default DisplayUnit 0 (always emitted)
            options.description = description.c_str();
            options.keep_history_ms = static_cast<int64_t>(std::stoll(step[6]));
            options.self_destroy_ms = static_cast<int64_t>(std::stoll(step[7]));
            options.statistics = ToInt(step[8]);
            options.is_singleton = ToInt(step[9]);
            options.aggregate_data = ToInt(step[10]);
            options.enable_grafana = ToInt(step[11]);
            options.is_computer_sensor = ToBool(step[12]);
            options.sensor_location = ToInt(step[13]);
            // Optional trailing DefaultAlertsOptions bitmask (absent => 0, the default()).
            if (step.size() >= 16)
                options.default_alert_options = static_cast<int64_t>(std::stoll(step[15]));

            SensorHandle sensor;
            Require(
                hsm_collector_create_rate_sensor_with_options(
                    state.collector.value, path.c_str(), std::stoll(step[2]), &options, &sensor.value) == HSM_RESULT_OK,
                "create_rate_sensor_full_options failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_rate")
        {
            Require(step.size() >= 5, "add_rate requires sensor index, value, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_rate(state.sensors[sensor_index].value, ToDouble(step[2]), ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_rate failed");
            return;
        }

        if (action == "add_rate_raw")
        {
            Require(step.size() >= 5, "add_rate_raw requires sensor index, value, raw status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto comment = ExpandTextToken(step[4]);
            Require(
                hsm_sensor_add_rate(state.sensors[sensor_index].value, ToDouble(step[2]), ToRawStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                "add_rate_raw should be a silent no-op");
            return;
        }

        if (action == "create_function_int_sensor")
        {
            Require(step.size() >= 4, "create_function_int_sensor requires path, post period, and constant");
            const auto path = ExpandTextToken(step[1]);
            state.function_constants.push_back(std::unique_ptr<int32_t>(new int32_t(ToInt(step[3]))));
            SensorHandle sensor;
            Require(
                hsm_collector_create_function_int_sensor(
                    state.collector.value,
                    path.c_str(),
                    std::stoll(step[2]),
                    &ConstantIntFunction,
                    state.function_constants.back().get(),
                    &sensor.value) == HSM_RESULT_OK,
                "function sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "create_values_function_int_sum_sensor")
        {
            Require(step.size() >= 4, "create_values_function_int_sum_sensor requires path, post period, and max cache size");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_create_values_function_int_sensor(
                    state.collector.value,
                    path.c_str(),
                    std::stoll(step[2]),
                    ToInt(step[3]),
                    &SumIntValuesFunction,
                    nullptr,
                    &sensor.value) == HSM_RESULT_OK,
                "values function sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_function_value")
        {
            Require(step.size() >= 3, "add_function_value requires sensor index and value");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            Require(
                hsm_sensor_add_function_int(state.sensors[sensor_index].value, ToInt(step[2])) == HSM_RESULT_OK,
                "add_function_value failed");
            return;
        }

        if (action == "create_file_sensor")
        {
            Require(step.size() >= 4, "create_file_sensor requires path, default file name, and extension");
            const auto path = ExpandTextToken(step[1]);
            SensorHandle sensor;
            Require(
                hsm_collector_create_file_sensor(
                    state.collector.value, path.c_str(), step[2].c_str(), step[3].c_str(), &sensor.value) == HSM_RESULT_OK,
                "file sensor create failed");
            state.sensors.push_back(std::move(sensor));
            return;
        }

        if (action == "add_file_value")
        {
            Require(step.size() >= 5, "add_file_value requires sensor index, content, status, and comment");
            const auto sensor_index = static_cast<size_t>(ToInt(step[1]));
            Require(sensor_index < state.sensors.size(), "sensor index out of range");
            const auto content = ExpandTextToken(step[2]);
            const char* content_ptr = step[2] == "token:null" ? nullptr : content.c_str();
            const auto comment = ExpandTextToken(step[4]);
            // On a session too since #1660 step 2b: a file value travels in a `list` frame.
            Require(hsm_sensor_add_file(state.sensors[sensor_index].value, content_ptr, ToStatus(step[3]), comment.c_str()) == HSM_RESULT_OK,
                    "add_file_value failed");
            return;
        }

        if (action == "expect_eventually_payload_contains")
        {
            Require(step.size() >= 3, "expect_eventually_payload_contains requires substring and timeout");
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(ToInt(step[2]));

            while (std::chrono::steady_clock::now() < deadline)
            {
                const auto count = hsm_collector_sent_count(state.collector.value);

                for (size_t index = 0; index < count; ++index)
                    if (SentJson(state.collector.value, index).find(step[1]) != std::string::npos)
                        return;

                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }

            throw std::runtime_error("No payload contained '" + step[1] + "' within the timeout");
        }

        if (action == "expect_eventually_value_above")
        {
            Require(step.size() >= 3, "expect_eventually_value_above requires threshold and timeout");
            const auto threshold = ToDouble(step[1]);
            const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(ToInt(step[2]));

            while (std::chrono::steady_clock::now() < deadline)
            {
                const auto count = hsm_collector_sent_count(state.collector.value);

                for (size_t index = 0; index < count; ++index)
                {
                    double numeric = 0;
                    if (TryNumericValueFromPayload(SentJson(state.collector.value, index), numeric) && numeric > threshold)
                        return;
                }

                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }

            throw std::runtime_error("No payload value above " + step[1] + " within the timeout");
        }

        if (action == "expect_no_new_payloads_for_ms")
        {
            Require(step.size() >= 2, "expect_no_new_payloads_for_ms requires milliseconds");
            const auto baseline = hsm_collector_sent_count(state.collector.value);
            std::this_thread::sleep_for(std::chrono::milliseconds(ToInt(step[1])));
            const auto current = hsm_collector_sent_count(state.collector.value);
            Require(
                current == baseline,
                ("expected no new payloads, baseline " + std::to_string(baseline) + ", got " + std::to_string(current)).c_str());
            return;
        }

        if (action == "enable_top_cpu_sensors")
        {
            // (#1179) count|min_percent|period_ms — Windows-only; no-op on non-Windows so the
            // fixture parses on Linux without an unsupported marker.
            Require(step.size() >= 4, "enable_top_cpu_sensors requires count|min_percent|period_ms");
#ifdef _WIN32
            Require(
                hsm_collector_enable_top_cpu_sensors(
                    state.collector.value,
                    ToInt(step[1]),
                    ToDouble(step[2]),
                    ToInt(step[3])) == HSM_RESULT_OK,
                "enable_top_cpu_sensors failed");
#endif
            return;
        }

        if (action == "enable_network_interface_speed_sensors")
        {
            // (#1189) period_ms — Windows-only; no-op on non-Windows so the fixture parses
            // on Linux without an unsupported marker.
            Require(step.size() >= 2, "enable_network_interface_speed_sensors requires period_ms");
#ifdef _WIN32
            Require(
                hsm_collector_enable_network_interface_speed_sensors(
                    state.collector.value,
                    ToInt(step[1])) == HSM_RESULT_OK,
                "enable_network_interface_speed_sensors failed");
#endif
            return;
        }

        if (action == "enable_tcp_connection_failure_rate_sensor")
        {
            // (#1659 B2) period_ms. Used only by collector/windows/, which runs on Windows.
            Require(step.size() >= 2, "enable_tcp_connection_failure_rate_sensor requires period_ms");
#ifdef _WIN32
            Require(
                hsm_collector_enable_tcp_connection_failure_rate_sensor(
                    state.collector.value,
                    ToInt(step[1])) == HSM_RESULT_OK,
                "enable_tcp_connection_failure_rate_sensor failed");
#endif
            return;
        }

        // ---- the collector session as the transport (#1660 step 3) ----
        // tests/conformance/README.md, "Collector session". The scripted server is the session
        // mode of tests/ws_test_server.hpp; these verbs exist in the HTTP build only, which is
        // the build that has a session transport.
        if (action.rfind("session_server_", 0) == 0 || action.rfind("expect_session_", 0) == 0 || action == "create_collector_on_session" ||
            action == "expect_refused_upgrades_at_least" || action == "expect_no_http_requests" || action == "session_http_request" ||
            action == "expect_directives_received" || action == "expect_directive_received" || action == "stop_waits_before_value_loops_for_list" ||
            action == "log_folder_retry_delays" || action == "log_folder_report_waits_for_the_stop")
        {
#if defined(HSM_COLLECTOR_HTTP)
            auto& server = SessionServer(state);

            if (action == "create_collector_on_session")
            {
                Require(step.size() >= 4, "create_collector_on_session requires max values in package, collect period and request timeout");
                auto options = TestOptions();
                options.access_key = "conformance-key";
                options.client_name = "conformance-client";
                // The plaintext rule of the HTTP transport: an explicit http:// address plus
                // AllowPlaintextTransport; the session then uses ws://.
                options.server_address = "http://127.0.0.1";
                options.port = server.Port();
                options.allow_plaintext_transport = true;
                options.max_values_in_package = ToInt(step[1]);
                options.package_collect_period_ms = ToInt(step[2]);
                options.request_timeout_ms = ToInt(step[3]);
                state.collector = CreateCollector(options);
                Require(hsm_collector_use_session_transport(state.collector.value) == HSM_RESULT_OK, "the session transport must install");
                state.directives = std::make_unique<ConformanceState::DirectiveLog>();
                Require(hsm_collector_set_server_directive_handler(
                            state.collector.value,
                            [](const char* verb, const char* payload, void* user_data) {
                                auto* log = static_cast<ConformanceState::DirectiveLog*>(user_data);
                                std::string directive = verb != nullptr ? verb : "";
                                if (payload != nullptr && *payload != '\0')
                                    directive += std::string(":") + payload;
                                std::lock_guard<std::mutex> guard(log->mutex);
                                log->received.push_back(std::move(directive));
                            },
                            state.directives.get()) == HSM_RESULT_OK,
                        "the directive handler of a session case must install");
#if defined(HSM_COLLECTOR_LARGE_FILES)
                // A large file fixture: the server takes the file connection, not the table connection.
                if (state.large_file_fixture)
                {
                    PrepareLargeFileConformanceSession(state, step);
                    return;
                }
#endif
                // The table verbs on a session collector: the scripted server stands in for the recording
                // channel and takes the table connection (table_connection_contract.hsmtest).
                PrepareTableConformanceSession(*state.tables, state.collector.value, server);
                return;
            }

            if (action == "session_server_push_directive" || action == "session_server_push_frame")
            {
                Require(step.size() >= 2, (action + " requires a text").c_str());
                const std::string frame =
                    action == "session_server_push_frame" ? step[1] : nlohmann::json{ { "op", "directive" }, { "body", step[1] } }.dump();
                Require(server.SendText(frame), (action + ": no session is open").c_str());
                return;
            }

            if (action == "expect_directives_received")
            {
                Require(step.size() >= 3, "expect_directives_received requires a count and a timeout");
                Require(state.directives != nullptr, "expect_directives_received: no collector on a session");
                const size_t expected = static_cast<size_t>(ToInt(step[1]));
                const auto received = [&] {
                    std::lock_guard<std::mutex> guard(state.directives->mutex);
                    return state.directives->received;
                };
                PollSession([&] { return received().size() >= expected; }, step[2]);
                const auto got = received();
                std::string joined;
                for (const auto& directive : got)
                    joined += (joined.empty() ? "" : " | ") + directive;
                Require(got.size() == expected, ("expected " + step[1] + " directive(s) at the host, got " + std::to_string(got.size()) + ": " + joined).c_str());
                return;
            }

            if (action == "expect_directive_received")
            {
                Require(step.size() >= 3, "expect_directive_received requires an index and a directive");
                Require(state.directives != nullptr, "expect_directive_received: no collector on a session");
                const size_t index = static_cast<size_t>(ToInt(step[1]));
                std::vector<std::string> got;
                {
                    std::lock_guard<std::mutex> guard(state.directives->mutex);
                    got = state.directives->received;
                }
                Require(index < got.size(), ("expect_directive_received: only " + std::to_string(got.size()) + " directive(s) arrived").c_str());
                Require(got[index] == step[2], ("directive #" + step[1] + " is '" + got[index] + "', expected '" + step[2] + "'").c_str());
                return;
            }

            if (action == "session_server_hello")
            {
                Require(step.size() >= 3, "session_server_hello requires max frame bytes and heartbeat seconds");
                server.SetHello(ToInt(step[1]), ToInt(step[2]));
                return;
            }

            if (action == "session_server_refuse_upgrades")
            {
                Require(step.size() >= 2, "session_server_refuse_upgrades requires a status");
                server.RefuseUpgradesWith(ToInt(step[1]));
                return;
            }

            if (action == "session_server_accept_upgrades")
            {
                server.RefuseUpgradesWith(0);
                return;
            }

            if (action == "session_server_ack")
            {
                Require(step.size() >= 3, "session_server_ack requires an op and a status");
                Require(step[1] == "list" || step[1] == "commands", ("session_server_ack: unknown op '" + step[1] + "'").c_str());
                Require(ToInt(step[2]) > 0, "session_server_ack: 0 is no status; session_server_stay_silent leaves a request without an ack");
                server.AckOpWith(step[1], ToInt(step[2]));
                return;
            }

            if (action == "session_server_ack_containing")
            {
                Require(step.size() >= 5, "session_server_ack_containing requires an op, a text, a status and a count");
                Require(step[1] == "list" || step[1] == "commands", ("session_server_ack_containing: unknown op '" + step[1] + "'").c_str());
                Require(ToInt(step[3]) > 0, "session_server_ack_containing: 0 is no status");
                Require(step.size() == 5 || (step.size() == 7 && ToInt(step[3]) == 200), "session_server_ack_containing: the per-path error is a path and a text, of a 200");
                // The path and the text of the corpus hold nothing that JSON escapes.
                server.AckContaining(step[1], step[2], ToInt(step[3]), ToInt(step[4]),
                                     step.size() == 7 ? "{\"" + step[5] + "\":\"" + step[6] + "\"}" : "{}");
                return;
            }

            // (#2118) The pauses between the attempts of a log folder report: the first and the longest, in ms.
            if (action == "log_folder_retry_delays")
            {
                Require(step.size() >= 3, "log_folder_retry_delays requires a first and a longest delay in ms");
                hsm_collector_test_set_log_folder_retry(state.collector.value, ToInt(step[1]), ToInt(step[2]));
                return;
            }

            // (#2118) No attempt while the collector runs: the stop drain makes the first one.
            if (action == "log_folder_report_waits_for_the_stop")
            {
                hsm_collector_test_hold_log_folder_report(state.collector.value);
                return;
            }

            if (action == "session_server_stay_silent")
            {
                Require(step.size() >= 2, "session_server_stay_silent requires a count");
                server.StaySilentFor(ToInt(step[1]));
                return;
            }

            if (action == "session_server_stay_silent_on_list")
            {
                // text|count (#2013): the next `count` list frames that contain `text` are recorded and get no ack.
                Require(step.size() >= 3, "session_server_stay_silent_on_list requires a text and a count");
                server.StaySilentOnListContaining(step[1], ToInt(step[2]));
                return;
            }

            if (action == "stop_waits_before_value_loops_for_list")
            {
                // text|timeout_ms (#2013): the next stops, right before they join the worker (which still sends),
                // wait until the server has a list request that contains `text`, at most `timeout_ms`; then a
                // session_server_stay_silent_on_list still armed is lifted.
                Require(step.size() >= 3, "stop_waits_before_value_loops_for_list requires a text and a timeout in ms");
                Require(state.collector.value != nullptr, "stop_waits_before_value_loops_for_list: no collector");
#if defined(HSM_COLLECTOR_LARGE_FILES)
                auto* const scripted = &server;
                const std::string text = step[1];
                const int timeout_ms = ToInt(step[2]);
                hsm::collector::large_files::test::BeforeWorkerStop(state.collector.value, [scripted, text, timeout_ms] {
                    const auto seen = [&] {
                        for (const auto& request : scripted->SessionRequests())
                            if (request.frame.find("\"op\":\"list\"") != std::string::npos && request.frame.find(text) != std::string::npos)
                                return true;
                        return false;
                    };
                    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
                    while (!seen() && std::chrono::steady_clock::now() < deadline)
                        std::this_thread::sleep_for(std::chrono::milliseconds(5));
                    scripted->StaySilentOnListContaining(text, 0);
                });
#else
                // The seam lives with the large file test seams; the one fixture that uses the verb runs in that build.
                Require(false, "stop_waits_before_value_loops_for_list needs the build with large files");
#endif
                return;
            }

            if (action == "session_server_stop_answering_pings")
            {
                server.AnswerSessionPings(false);
                return;
            }

            if (action == "session_server_drop_sessions")
            {
                server.Drop();
                return;
            }

            if (action == "session_server_close_sessions")
            {
                Require(step.size() >= 2, "session_server_close_sessions requires a close code");
                // False when no session is open: there is then nothing to close.
                (void)server.SendClose(static_cast<uint16_t>(ToInt(step[1])));
                return;
            }

            if (action == "session_http_request")
            {
                // The driver's own request, not the collector's: it puts on the server's record
                // what expect_no_http_requests looks for.
                Require(server.SendPlainHttpRequest(),
                        "session_http_request: the scripted server did not answer the request within 10 s. It serves one connection "
                        "at a time and reads a request made during a session only when that session has ended: place the verb "
                        "after stop or while no session is open");
                return;
            }

            if (action == "expect_session_pings_at_least")
            {
                Require(step.size() >= 3, "expect_session_pings_at_least requires a count and a timeout");
                const int expected = ToInt(step[1]);
                Require(PollSession([&] { return server.SessionPings() >= expected; }, step[2]),
                        ("expected at least " + step[1] + " heartbeat(s) from the collector, got " + std::to_string(server.SessionPings())).c_str());
                return;
            }

            if (action == "expect_session_close_code")
            {
                Require(step.size() >= 3, "expect_session_close_code requires a code and a timeout");
                const int expected = ToInt(step[1]);
                Require(PollSession(
                            [&] {
                                const auto codes = server.CloseCodes();
                                return !codes.empty() && codes.back() == expected;
                            },
                            step[2]),
                        ("the last close frame of the collector does not carry " + step[1]).c_str());
                return;
            }

            if (action == "expect_session_count" || action == "expect_session_count_at_least")
            {
                Require(step.size() >= 3, "expect_session_count requires a count and a timeout");
                const int expected = ToInt(step[1]);
                const bool exact = action == "expect_session_count";
                const auto holds = [&] { return exact ? server.Upgrades() == expected : server.Upgrades() >= expected; };
                PollSession(holds, step[2]);
                Require(holds(),
                        ("expected " + std::string(exact ? "" : "at least ") + step[1] + " session(s), got " + std::to_string(server.Upgrades())).c_str());
                return;
            }

            if (action == "expect_refused_upgrades_at_least")
            {
                Require(step.size() >= 3, "expect_refused_upgrades_at_least requires a count and a timeout");
                const int expected = ToInt(step[1]);
                Require(PollSession([&] { return server.RefusedUpgrades() >= expected; }, step[2]),
                        ("expected at least " + step[1] + " refused upgrade(s), got " + std::to_string(server.RefusedUpgrades())).c_str());
                return;
            }

            if (action == "expect_session_ints_once")
            {
                Require(step.size() >= 4, "expect_session_ints_once requires start, count and a timeout");
                const long long first = std::stoll(step[1]);
                const long long count = std::stoll(step[2]);
                const auto all_there = [&] {
                    const auto delivered = SessionDeliveredInts(server);
                    for (long long value = first; value < first + count; ++value)
                        if (std::find(delivered.begin(), delivered.end(), value) == delivered.end())
                            return false;
                    return true;
                };
                // Polled until every value is there; exactly-once is then read off one snapshot.
                PollSession(all_there, step[3]);
                const auto delivered = SessionDeliveredInts(server);
                for (long long value = first; value < first + count; ++value)
                {
                    const auto times = std::count(delivered.begin(), delivered.end(), value);
                    Require(times == 1, ("expected int value " + std::to_string(value) + " delivered once on the session, got " +
                                         std::to_string(times) + " time(s)")
                                            .c_str());
                }
                return;
            }

            if (action == "expect_session_accepted_contains")
            {
                Require(step.size() >= 4, "expect_session_accepted_contains requires an op, a text and a timeout");
                const auto text = ExpandTextToken(step[2]);
                Require(PollSession([&] { return SessionRequestsContaining(server, step[1], text, /*accepted_only=*/true) >= 1; }, step[3]),
                        ("no accepted " + step[1] + " request contains: " + text).c_str());
                return;
            }

            if (action == "expect_session_requests_containing" || action == "expect_session_requests_containing_at_least")
            {
                Require(step.size() >= 5, "expect_session_requests_containing requires an op, a text, a count and a timeout");
                const auto text = ExpandTextToken(step[2]);
                const size_t expected = static_cast<size_t>(ToInt(step[3]));
                const bool exact = action == "expect_session_requests_containing";
                const auto holds = [&] {
                    const size_t count = SessionRequestsContaining(server, step[1], text, /*accepted_only=*/false);
                    return exact ? count == expected : count >= expected;
                };
                PollSession(holds, step[4]);
                Require(holds(), ("expected " + std::string(exact ? "" : "at least ") + step[3] + " " + step[1] + " request(s) containing '" + text +
                                  "', got " + std::to_string(SessionRequestsContaining(server, step[1], text, /*accepted_only=*/false)))
                                     .c_str());
                return;
            }

            if (action == "expect_session_no_request_contains")
            {
                Require(step.size() >= 2, "expect_session_no_request_contains requires a text");
                const auto text = ExpandTextToken(step[1]);
                for (const auto& request : server.SessionRequests())
                    Require(request.frame.find(text) == std::string::npos, ("a request frame contains: " + text).c_str());
                return;
            }

            if (action == "expect_session_frames_fit")
            {
                Require(step.size() >= 2, "expect_session_frames_fit requires a size");
                const size_t limit = static_cast<size_t>(ToInt(step[1]));
                for (const auto& request : server.SessionRequests())
                    Require(request.frame.size() <= limit,
                            ("a frame of " + std::to_string(request.frame.size()) + " bytes is over the limit of " + step[1]).c_str());
                return;
            }

            if (action == "expect_no_http_requests")
            {
                // The fixture serves one connection at a time: a request made while a session is
                // open waits in the listen backlog and is read when the session has ended. So the
                // check waits until no session is open, and then until the accept loop has twice
                // found nothing waiting: by then whatever was in the backlog has been read and
                // counted. No fixed pause decides what is seen.
                Require(PollSession([&] { return !server.Connected(); }, "10"),
                        "expect_no_http_requests: a session is still open; place it after stop or while no session is open");
                const auto idle = server.IdleAcceptPolls();
                Require(PollSession([&] { return server.IdleAcceptPolls() >= idle + 2; }, "10"),
                        "expect_no_http_requests: the scripted server did not come to rest");
                Require(server.PlainHttpRequests() == 0,
                        ("the collector made " + std::to_string(server.PlainHttpRequests()) + " HTTP request(s) beside its upgrades").c_str());
                return;
            }

            if (action == "expect_session_upgrade_header")
            {
                Require(step.size() >= 3, "expect_session_upgrade_header requires a name and a value");
                std::string name = step[1];
                for (auto& c : name)
                    c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
                Require(server.Upgrades() > 0, "expect_session_upgrade_header: no upgrade has been accepted yet");
                const auto actual = hsm::test::ws_detail::HeaderValue(server.AcceptedHandshakeHead(), name);
                Require(actual == step[2], ("the upgrade header " + step[1] + " is '" + actual + "', expected '" + step[2] + "'").c_str());
                return;
            }

            if (action == "expect_session_closed_normally")
            {
                // The last close, not any close: an earlier session of the case may have been ended
                // by the collector for a reason of its own.
                Require(PollSession(
                            [&] {
                                const auto codes = server.CloseCodes();
                                return !codes.empty() && codes.back() == 1000;
                            },
                            "5"),
                        "the collector did not close its last session with 1000");
                return;
            }
#else
            throw std::runtime_error("The collector session verbs need the HTTP build (HSM_COLLECTOR_HTTP): " + action);
#endif
        }

        // Table sensors (#1846, #1848): tests/conformance/collector/table_sensor_contract.hsmtest, and on a
        // session collector table_connection_contract.hsmtest (the verbs live in hsm_table_pipeline_tests.cpp).
        if (ExecuteTableConformanceStep(*state.tables, state.collector.value, step))
            return;

#if defined(HSM_COLLECTOR_HTTP) && defined(HSM_COLLECTOR_LARGE_FILES)
        // Large file values (#1887, ADR-0022): tests/conformance/collector/large_file_contract.hsmtest.
        if (ExecuteLargeFileConformanceStep(state, step))
            return;
#endif

        throw std::runtime_error("Unknown conformance action: " + action);
    }

    void RunConformanceContract(const std::string& path)
    {
        const auto cases = ReadConformanceFile(path);
        Require(!cases.empty(), "conformance fixture should contain cases");
        const bool large_file_fixture = std::filesystem::path(path).filename().string().rfind("large_file_", 0) == 0;

        for (const auto& test_case : cases)
        {
            ConformanceState state;
            state.large_file_fixture = large_file_fixture;

            try
            {
                for (const auto& step : test_case.second)
                    ExecuteConformanceStep(state, step);
            }
            catch (const std::exception& ex)
            {
                throw std::runtime_error("Conformance case '" + test_case.first + "' failed: " + ex.what());
            }
        }
    }

    // Meta-suite ("test the tests", #1094): the fixture carries a deliberately wrong
    // expectation, and a correct driver MUST fail it. The contract run is wrapped in-process
    // so a crash still fails the meta test — a segfault is not "detection".
    void RunConformanceContractExpectFailure(const std::string& path)
    {
        // Drivers abort a fixture on the first failing step, so a second case in a
        // must-fail fixture would never be proven — one mutation per file.
        Require(ReadConformanceFile(path).size() == 1, "meta fixture must contain exactly one case");

        try
        {
            RunConformanceContract(path);
        }
        catch (const std::exception& ex)
        {
            std::cout << "must-fail fixture failed as required: " << ex.what() << '\n';
            return;
        }

        throw std::runtime_error("Must-fail fixture unexpectedly passed: " + path);
    }

    void NativeInvalidArgumentClearsOutParams()
    {
        auto* collector = reinterpret_cast<hsm_collector_t*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_create(nullptr, &collector) == HSM_RESULT_INVALID_ARGUMENT,
            "collector create with null options should fail");
        Require(collector == nullptr, "collector create failure should clear out collector");

        auto* sensor = reinterpret_cast<hsm_sensor_t*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_create_int_sensor(nullptr, "native/api/null-collector", &sensor) == HSM_RESULT_INVALID_ARGUMENT,
            "sensor create with null collector should fail");
        Require(sensor == nullptr, "sensor create failure should clear out sensor");

        const char* json = reinterpret_cast<const char*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_get_sent_json(nullptr, 0, &json) == HSM_RESULT_INVALID_ARGUMENT,
            "sent json with null collector should fail");
        Require(json == nullptr, "sent json failure should clear out json");
    }

    // hsm_collector_create_enum_sensor_with_sensor_options (0.9.0): the argument contract the
    // registration fixtures cannot reach — a NULL options struct and a NULL option array with a
    // non-zero count are rejected and clear the out-param; an empty option set is accepted.
    void NativeEnumSensorWithSensorOptionsValidatesArguments()
    {
        auto collector_options = TestOptions();
        hsm_collector_t* collector = nullptr;
        Require(hsm_collector_create(&collector_options, &collector) == HSM_RESULT_OK, "collector create failed");

        const auto options = hsm_sensor_options_default();
        const hsm_enum_option_t one{ 1, "One", 0, "one" };

        auto* sensor = reinterpret_cast<hsm_sensor_t*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_create_enum_sensor_with_sensor_options(collector, "native/api/enum/null-options", nullptr, &one, 1, &sensor) ==
                HSM_RESULT_INVALID_ARGUMENT,
            "NULL sensor options should be rejected");
        Require(sensor == nullptr, "NULL sensor options should clear out sensor");

        sensor = reinterpret_cast<hsm_sensor_t*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_create_enum_sensor_with_sensor_options(collector, "native/api/enum/null-array", &options, nullptr, 2, &sensor) ==
                HSM_RESULT_INVALID_ARGUMENT,
            "NULL enum options with a non-zero count should be rejected");
        Require(sensor == nullptr, "NULL enum options should clear out sensor");

        Require(
            hsm_collector_create_enum_sensor_with_sensor_options(nullptr, "native/api/enum/null-collector", &options, &one, 1, &sensor) ==
                HSM_RESULT_INVALID_ARGUMENT,
            "NULL collector should be rejected");
        Require(sensor == nullptr, "NULL collector should clear out sensor");

        Require(
            hsm_collector_create_enum_sensor_with_sensor_options(collector, "native/api/enum/empty", &options, nullptr, 0, &sensor) ==
                HSM_RESULT_OK,
            "an empty option set should be accepted");
        Require(sensor != nullptr, "an accepted create should return a handle");

        hsm_sensor_release(sensor);
        hsm_collector_destroy(collector);
    }

    // hsm_sensor_set_description (0.10.0): before Start the new text is what Start registers;
    // while running the run's recorded registration is replaced in place (no second record).
    void NativeSetDescriptionRebuildsTheRegistration()
    {
        CollectorHandle collector = CreateCollector();
        SensorHandle sensor;
        Require(hsm_collector_create_int_sensor_with_options(collector.value, "desc/int", 0, -1, "first", &sensor.value) == HSM_RESULT_OK,
                "create");
        Require(hsm_sensor_set_description(nullptr, "x") == HSM_RESULT_INVALID_ARGUMENT, "NULL sensor rejected");
        Require(hsm_sensor_set_description(sensor.value, "second") == HSM_RESULT_OK, "set before start");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start");
        Require(hsm_collector_registration_count(collector.value) == 1, "one registration at Start");
        const char* json = nullptr;
        Require(hsm_collector_get_registration_json(collector.value, 0, &json) == HSM_RESULT_OK, "read");
        const char* at_start = json; // the raw pointer the ABI handed out, kept across the change
        Require(std::string(at_start).find("\"Description\":\"second\"") != std::string::npos, at_start);

        Require(hsm_sensor_set_description(sensor.value, "third") == HSM_RESULT_OK, "set while running");
        Require(hsm_collector_registration_count(collector.value) == 1, "replaced in place, not appended");
        Require(hsm_collector_get_registration_json(collector.value, 0, &json) == HSM_RESULT_OK, "read");
        Require(std::string(json).find("\"Description\":\"third\"") != std::string::npos, json);
        // The text handed out before the change is still readable through the same pointer
        // (kept, not freed — ASan would flag a use-after-free here).
        Require(std::string(at_start).find("\"Description\":\"second\"") != std::string::npos, "old text intact");

        Require(hsm_sensor_set_description(sensor.value, nullptr) == HSM_RESULT_OK, "clear");
        Require(hsm_collector_get_registration_json(collector.value, 0, &json) == HSM_RESULT_OK, "read");
        Require(std::string(json).find("\"Description\":null") != std::string::npos, json);
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop");
    }

    void NativeAddAfterCollectorDestroyIsRejected()
    {
        auto options = TestOptions();
        hsm_collector_t* collector = nullptr;
        Require(hsm_collector_create(&options, &collector) == HSM_RESULT_OK, "collector create failed");

        hsm_sensor_t* instant = nullptr;
        hsm_sensor_t* last_value = nullptr;

        Require(
            hsm_collector_create_int_sensor(collector, "native/api/destroy/instant", &instant) == HSM_RESULT_OK,
            "instant sensor create failed");
        Require(
            hsm_collector_create_last_value_int_sensor(collector, "native/api/destroy/last", 0, &last_value) == HSM_RESULT_OK,
            "last-value sensor create failed");

        hsm_collector_destroy(collector);

        Require(
            hsm_sensor_add_int(instant, 1, HSM_SENSOR_STATUS_OK, "after-destroy") == HSM_RESULT_INVALID_STATE,
            "instant sensor add after collector destroy should fail");
        Require(
            hsm_sensor_add_int(last_value, 1, HSM_SENSOR_STATUS_OK, "after-destroy") == HSM_RESULT_INVALID_STATE,
            "last-value sensor add after collector destroy should fail");

        hsm_sensor_release(instant);
        hsm_sensor_release(last_value);
    }

    void NativeSentJsonFailureReportsFreshError()
    {
        auto options = TestOptions();
        hsm_collector_t* collector = nullptr;
        Require(hsm_collector_create(&options, &collector) == HSM_RESULT_OK, "collector create failed");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_create_int_sensor(collector, "", &sensor) == HSM_RESULT_INVALID_ARGUMENT,
            "empty sensor path should fail");
        Require(sensor == nullptr, "empty sensor path failure should clear out sensor");

        const auto stale_error = std::string{ hsm_collector_last_error(collector) };
        Require(!stale_error.empty(), "empty sensor path should set last error");

        const char* json = reinterpret_cast<const char*>(static_cast<uintptr_t>(1));
        Require(
            hsm_collector_get_sent_json(collector, 0, &json) == HSM_RESULT_NOT_FOUND,
            "missing sent json should return not found");
        Require(json == nullptr, "missing sent json should clear out json");

        const auto fresh_error = std::string{ hsm_collector_last_error(collector) };
        Require(!fresh_error.empty(), "missing sent json should set last error");
        Require(fresh_error != stale_error, "missing sent json should not leave a stale last error");

        hsm_collector_destroy(collector);
    }

    // hsm_collector_last_error must be readable while ANOTHER thread fails calls that rewrite the
    // message (#1444). Before the fix the C entry point handed out an interior pointer into the
    // collector's own std::string, which a failing call on any other thread could reallocate under
    // the reader — a use-after-free no caller-side lock could prevent. The two messages below have
    // different lengths on purpose, so the storage really is reallocated; the functional assertion
    // is that a reader only ever sees a whole message, and the TSan lane proves the accesses are
    // synchronized.
    void NativeLastErrorIsSafeUnderConcurrentFailures()
    {
        auto collector = CreateCollector();
        std::atomic<bool> stop{ false };

        std::thread failing([&] {
            while (!stop.load(std::memory_order_relaxed))
            {
                const char* json = nullptr;
                hsm_collector_get_sent_json(collector.value, 999999, &json); // "Registration/payload not found."

                hsm_sensor_t* sensor = nullptr;
                hsm_collector_create_int_sensor(collector.value, "", &sensor); // "Sensor path must not be empty."
            }
        });

        for (int read = 0; read < 5000; ++read)
        {
            const char* message = hsm_collector_last_error(collector.value);
            Require(message != nullptr, "last error must never be null");

            const std::string copy{ message };
            Require(
                copy.empty() || copy.back() == '.',
                ("last error must be read as a whole message, got: " + copy).c_str());
        }

        stop.store(true, std::memory_order_relaxed);
        failing.join();
    }

    void NativeWrapperSentJsonMissingThrowsMessage()
    {
        hsm::collector::CollectorOptions options;
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.port = 443;
        options.module = "native-wrapper";
        options.computer_name = "native-host";

        hsm::collector::Collector collector(options);

        try
        {
            (void)collector.SentJson(0);
        }
        catch (const hsm::collector::Error& ex)
        {
            Require(std::string{ ex.what() }.find("not found") != std::string::npos, "wrapper error should explain missing sent value");
            return;
        }

        throw std::runtime_error("wrapper sent json should throw for missing payload");
    }

    void ExpectCollectorCreateRejected(hsm_collector_options_t options)
    {
        auto* collector = reinterpret_cast<hsm_collector_t*>(static_cast<uintptr_t>(1));
        Require(hsm_collector_create(&options, &collector) == HSM_RESULT_INVALID_ARGUMENT, "collector create should fail");
        Require(collector == nullptr, "rejected collector create should clear out collector");
    }

    void NativeCreateRejectsNullServerAddress()
    {
        auto options = TestOptions();
        options.server_address = nullptr;
        ExpectCollectorCreateRejected(options);
    }

    void NativeCreateRejectsBlankServerAddress()
    {
        auto options = TestOptions();
        options.server_address = " \t ";
        ExpectCollectorCreateRejected(options);
    }

    void NativeCreateRejectsNullAccessKey()
    {
        auto options = TestOptions();
        options.access_key = nullptr;
        ExpectCollectorCreateRejected(options);
    }

    void NativeCreateRejectsBlankAccessKey()
    {
        auto options = TestOptions();
        options.access_key = " \r\n ";
        ExpectCollectorCreateRejected(options);
    }

    void NativeSlashOnlyModuleIsOmittedFromPayloadPath()
    {
        auto options = TestOptions();
        options.computer_name = "";
        options.module = "///";
        auto collector = CreateCollector(options);
        const auto sensor = CreateIntSensor(collector.value, "/contract/path/");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "\"Path\":\"contract/path\"");
    }

    void NativeSlashOnlyComputerNameIsOmittedFromPayloadPath()
    {
        auto options = TestOptions();
        options.computer_name = "///";
        options.module = "";
        auto collector = CreateCollector(options);
        const auto sensor = CreateIntSensor(collector.value, "/contract/path/");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "\"Path\":\"contract/path\"");
    }

    void NativeSlashOnlyModuleAndComputerNameAreOmittedFromPayloadPath()
    {
        auto options = TestOptions();
        options.computer_name = "///";
        options.module = "///";
        auto collector = CreateCollector(options);
        const auto sensor = CreateIntSensor(collector.value, "/contract/path/");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "\"Path\":\"contract/path\"");
    }

    void NativeWhitespaceOnlyPathIsRejected()
    {
        auto collector = CreateCollector();
        auto* sensor = reinterpret_cast<hsm_sensor_t*>(static_cast<uintptr_t>(1));

        Require(
            hsm_collector_create_int_sensor(collector.value, " \t ", &sensor) == HSM_RESULT_INVALID_ARGUMENT,
            "whitespace-only sensor path should fail");
        Require(sensor == nullptr, "rejected whitespace-only sensor create should clear out sensor");
    }

    void NativeInstantStringNullValueIsInvalidAndNotSent()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateStringSensor(collector.value, "native/null/string");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_string(sensor.value, nullptr, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_INVALID_ARGUMENT,
            "null string value should fail");
        Require(hsm_collector_sent_count(collector.value) == 0, "null string value should not be sent");
    }

    void NativeLastValueStringNullDefaultIsInvalid()
    {
        auto collector = CreateCollector();
        auto* sensor = reinterpret_cast<hsm_sensor_t*>(static_cast<uintptr_t>(1));

        Require(
            hsm_collector_create_last_value_string_sensor(collector.value, "native/null/default", nullptr, &sensor) ==
                HSM_RESULT_INVALID_ARGUMENT,
            "null last string default should fail");
        Require(sensor == nullptr, "rejected null last string default should clear out sensor");
    }

    void NativeLastValueStringNullUpdateIsInvalidAndPreservesPrevious()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateLastStringSensor(collector.value, "native/null/update", "default");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_string(sensor.value, "live", HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add string failed");
        Require(
            hsm_sensor_add_string(sensor.value, nullptr, HSM_SENSOR_STATUS_ERROR, "bad") == HSM_RESULT_INVALID_ARGUMENT,
            "null last string update should fail");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const auto payload = SentJson(collector.value, 0);
        Contains(payload, "\"Value\":\"live\"");
        NotContains(payload, "\"Value\":\"\"");
    }

    void NativeJsonEscapesControlCharsInStringValue()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateStringSensor(collector.value, "native/json/string");
        const auto value = std::string("a") + static_cast<char>(0x01) + "b";

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_string(sensor.value, value.c_str(), HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add string failed");

        Contains(WaitForFirstPayload(collector.value), "\"Value\":\"a\\u0001b\"");
    }

    void NativeJsonEscapesControlCharsInComment()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateIntSensor(collector.value, "native/json/comment");
        const auto comment = std::string("bad") + static_cast<char>(0x1f) + "comment";

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, comment.c_str()) == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "\"Comment\":\"bad\\u001fcomment\"");
    }

    void NativeJsonEscapesControlCharsInPath()
    {
        auto collector = CreateCollector();
        const auto path = std::string("native/json/") + static_cast<char>(0x02) + "/path";
        const auto sensor = CreateIntSensor(collector.value, path.c_str());

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "native/json/\\u0002/path");
    }

    void NativeJsonEscapesControlCharsInOptionsPathPrefix()
    {
        auto options = TestOptions();
        const auto computer_name = std::string("host") + static_cast<char>(0x03);
        const auto module = std::string("module") + static_cast<char>(0x04);
        options.computer_name = computer_name.c_str();
        options.module = module.c_str();
        auto collector = CreateCollector(options);
        const auto sensor = CreateIntSensor(collector.value, "native/json/options");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int failed");

        Contains(WaitForFirstPayload(collector.value), "host\\u0003/module\\u0004/native/json/options");
    }

    // hsm_sensor_add_file_from_path reads the file, overrides the creation-time name/extension with
    // the file's own stem/extension (mirrors managed FileSensor.SendFile), and posts the content.
    void NativeFileFromPathDerivesNameExtensionAndContent()
    {
        auto collector = CreateCollector();
        hsm_sensor_t* raw = nullptr;
        Require(
            hsm_collector_create_file_sensor(collector.value, "native/file/frompath", "deflt", "txt", &raw) == HSM_RESULT_OK,
            "file sensor create failed");
        SensorHandle sensor{ raw };

        const std::string file_path = "hsm_from_path_unit.log";
        const std::string content = "coefficient changed: 1.5";
        {
            std::ofstream out(file_path, std::ios::binary | std::ios::trunc);
            Require(static_cast<bool>(out), "could not create temp file");
            out << content;
        }

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_file_from_path(sensor.value, file_path.c_str(), HSM_SENSOR_STATUS_OK, "report") == HSM_RESULT_OK,
            "add file from path failed");

        const auto payload = WaitForFirstPayload(collector.value);
        std::remove(file_path.c_str());

        Contains(payload, "\"Name\":\"hsm_from_path_unit\"");
        Contains(payload, "\"Extension\":\"log\"");
        Contains(payload, "\"Value\":\"coefficient changed: 1.5\"");
        Contains(payload, "\"Comment\":\"report\"");
        // The creation-time defaults must be overridden by the file's own name/extension.
        NotContains(payload, "\"Name\":\"deflt\"");
        NotContains(payload, "\"Extension\":\"txt\"");
    }

    void NativeFileFromPathMissingFileReturnsNotFoundAndSendsNothing()
    {
        auto collector = CreateCollector();
        hsm_sensor_t* raw = nullptr;
        Require(
            hsm_collector_create_file_sensor(collector.value, "native/file/missing", "deflt", "txt", &raw) == HSM_RESULT_OK,
            "file sensor create failed");
        SensorHandle sensor{ raw };

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_file_from_path(sensor.value, "hsm_no_such_file_xyz.dat", HSM_SENSOR_STATUS_OK, "") ==
                HSM_RESULT_NOT_FOUND,
            "missing file should return NOT_FOUND");
        Require(hsm_collector_sent_count(collector.value) == 0, "missing file must not enqueue a payload");
    }

    void NativeFileFromPathBeforeStartIsRejectedWithoutReading()
    {
        auto collector = CreateCollector();
        hsm_sensor_t* raw = nullptr;
        Require(
            hsm_collector_create_file_sensor(collector.value, "native/file/prestart", "deflt", "txt", &raw) == HSM_RESULT_OK,
            "file sensor create failed");
        SensorHandle sensor{ raw };

        // No Start(): SendFile short-circuits on !CanAcceptData BEFORE touching the file, so even a
        // nonexistent path returns INVALID_STATE (not NOT_FOUND) and nothing is enqueued.
        Require(
            hsm_sensor_add_file_from_path(sensor.value, "hsm_unused_prestart.dat", HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_INVALID_STATE,
            "SendFile before Start must be rejected");
        Require(hsm_collector_sent_count(collector.value) == 0, "pre-Start SendFile must not enqueue a payload");
    }

    void NativeDoubleNanIsRejectedAndNotSent()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateDoubleSensor(collector.value, "native/double/nan");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_double(sensor.value, std::numeric_limits<double>::quiet_NaN(), HSM_SENSOR_STATUS_OK, "") ==
                HSM_RESULT_INVALID_ARGUMENT,
            "NaN double should fail");
        Require(hsm_collector_sent_count(collector.value) == 0, "NaN double should not be sent");
    }

    void NativeDoublePositiveInfinityIsRejectedAndNotSent()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateDoubleSensor(collector.value, "native/double/positive-infinity");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_double(sensor.value, std::numeric_limits<double>::infinity(), HSM_SENSOR_STATUS_OK, "") ==
                HSM_RESULT_INVALID_ARGUMENT,
            "positive infinity double should fail");
        Require(hsm_collector_sent_count(collector.value) == 0, "positive infinity double should not be sent");
    }

    void NativeDoubleNegativeInfinityIsRejectedAndNotSent()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateDoubleSensor(collector.value, "native/double/negative-infinity");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_double(sensor.value, -std::numeric_limits<double>::infinity(), HSM_SENSOR_STATUS_OK, "") ==
                HSM_RESULT_INVALID_ARGUMENT,
            "negative infinity double should fail");
        Require(hsm_collector_sent_count(collector.value) == 0, "negative infinity double should not be sent");
    }

    void NativeInvalidStatusOnInstantValueIsRejectedAndNotSent()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateIntSensor(collector.value, "native/status/instant");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(
            hsm_sensor_add_int(sensor.value, 1, static_cast<hsm_sensor_status_t>(99), "") == HSM_RESULT_INVALID_ARGUMENT,
            "invalid instant status should fail");
        Require(hsm_collector_sent_count(collector.value) == 0, "invalid instant status should not be sent");
    }

    void NativeInvalidStatusOnLastValuePreservesPreviousSnapshot()
    {
        auto collector = CreateCollector();
        const auto sensor = CreateLastIntSensor(collector.value, "native/status/last", 1);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 2, HSM_SENSOR_STATUS_OK, "good") == HSM_RESULT_OK, "valid last add failed");
        Require(
            hsm_sensor_add_int(sensor.value, 999, static_cast<hsm_sensor_status_t>(99), "bad") ==
                HSM_RESULT_INVALID_ARGUMENT,
            "invalid last status should fail");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const auto payload = SentJson(collector.value, 0);
        Contains(payload, "\"Value\":2");
        Contains(payload, "\"Status\":1");
        NotContains(payload, "\"Value\":999");
    }

    // --- #1095 native core: ABI version, lifecycle state machine, dispose, listeners,
    // TestConnection, MaxSensors cap, options validation, log sink. ---

    void NativeVersionMatchesMacro()
    {
        Require(hsm_collector_version() == HSM_COLLECTOR_VERSION, "version() must match the header macro");
        Require(HSM_COLLECTOR_VERSION_MAJOR == 0 && HSM_COLLECTOR_VERSION_MINOR >= 2, "unexpected ABI version");
    }

    void NativeStatusTracksLifecycle()
    {
        auto collector = CreateCollector();
        Require(hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_STOPPED, "fresh collector should be Stopped");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_RUNNING, "started collector should be Running");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_STOPPED, "stopped collector should be Stopped");
    }

    void NativeDisposeIsTerminalAndIdempotent()
    {
        auto collector = CreateCollector();
        hsm_collector_dispose(collector.value);
        Require(hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_DISPOSED, "disposed collector should be Disposed");
        hsm_collector_dispose(collector.value);
        Require(hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_DISPOSED, "second dispose should be a no-op");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_INVALID_STATE, "start after dispose must be rejected");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_create_int_sensor(collector.value, "after/dispose", &sensor) == HSM_RESULT_INVALID_STATE,
            "registration after dispose must be rejected");
        Require(sensor == nullptr, "rejected registration must return a null handle");
    }

    void NativeDisposeFromRunningStops()
    {
        auto collector = CreateCollector();
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        hsm_collector_dispose(collector.value);
        Require(
            hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_DISPOSED,
            "dispose from running should reach Disposed");
    }

    void NativeLifecycleListenerReceivesTransitions()
    {
        std::vector<hsm_collector_status_t> seen;
        auto collector = CreateCollector();
        Require(
            hsm_collector_add_lifecycle_listener(
                collector.value,
                [](hsm_collector_status_t status, void* user_data) {
                    static_cast<std::vector<hsm_collector_status_t>*>(user_data)->push_back(status);
                },
                &seen) == HSM_RESULT_OK,
            "add listener failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const std::vector<hsm_collector_status_t> expected = {
            HSM_COLLECTOR_STATUS_STARTING,
            HSM_COLLECTOR_STATUS_RUNNING,
            HSM_COLLECTOR_STATUS_STOPPING,
            HSM_COLLECTOR_STATUS_STOPPED
        };
        Require(seen == expected, "listener should observe Starting,Running,Stopping,Stopped in order");
    }

    void NativeLifecycleListenerExceptionIsIsolated()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_add_lifecycle_listener(
                collector.value,
                [](hsm_collector_status_t, void*) { throw std::runtime_error("listener boom"); },
                nullptr) == HSM_RESULT_OK,
            "add listener failed");

        // A throwing listener must neither break the transition nor escape the ABI.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start must survive a throwing listener");
        Require(
            hsm_collector_status(collector.value) == HSM_COLLECTOR_STATUS_RUNNING,
            "collector must still be Running after a throwing listener");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop must survive a throwing listener");
    }

    void NativeTestConnectionReportsReachable()
    {
        auto collector = CreateCollector();
        Require(hsm_collector_test_connection(collector.value) == HSM_RESULT_OK, "test connection should be OK when stopped");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_test_connection(collector.value) == HSM_RESULT_OK, "test connection should be OK while running");
        hsm_collector_dispose(collector.value);
        Require(
            hsm_collector_test_connection(collector.value) == HSM_RESULT_INVALID_STATE,
            "test connection on a disposed collector should report invalid state");
    }

    void NativeMaxSensorsCapRejectsBeyondLimit()
    {
        auto options = TestOptions();
        options.max_sensors = 2;
        auto collector = CreateCollector(options);

        hsm_sensor_t* a = nullptr;
        hsm_sensor_t* b = nullptr;
        hsm_sensor_t* c = nullptr;
        Require(hsm_collector_create_int_sensor(collector.value, "cap/a", &a) == HSM_RESULT_OK, "first sensor should be accepted");
        Require(hsm_collector_create_int_sensor(collector.value, "cap/b", &b) == HSM_RESULT_OK, "second sensor should be accepted");
        Require(
            hsm_collector_create_int_sensor(collector.value, "cap/c", &c) == HSM_RESULT_LIMIT_EXCEEDED,
            "third sensor should hit the MaxSensors cap");
        Require(c == nullptr, "rejected sensor must return a null handle");

        // A duplicate path returns the existing handle and does not count against the cap.
        hsm_sensor_t* a_again = nullptr;
        Require(
            hsm_collector_create_int_sensor(collector.value, "cap/a", &a_again) == HSM_RESULT_OK,
            "duplicate path must stay idempotent under the cap");

        hsm_sensor_release(a);
        hsm_sensor_release(b);
        hsm_sensor_release(a_again);
    }

    void NativeCreateRejectsNegativeOptionFields()
    {
        {
            auto options = TestOptions();
            options.max_queue_size = -1;
            ExpectCollectorCreateRejected(options);
        }
        {
            auto options = TestOptions();
            options.exception_deduplicator_window_ms = -5;
            ExpectCollectorCreateRejected(options);
        }
        {
            auto options = TestOptions();
            options.max_sensors = -10;
            ExpectCollectorCreateRejected(options);
        }
    }

    void NativeLoggerSinkCanBeSetAndCleared()
    {
        int calls = 0;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_logger(
                collector.value,
                [](hsm_log_level_t, const char*, void* user_data) { ++*static_cast<int*>(user_data); },
                &calls) == HSM_RESULT_OK,
            "set logger failed");
        Require(hsm_collector_set_logger(collector.value, nullptr, nullptr) == HSM_RESULT_OK, "clearing logger failed");
        // Lifecycle still works with a logger attached and then detached.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    void NativeSchedulerClockSeamDrivesPeriodicPosts()
    {
        auto collector = CreateCollector();
        // Install a virtual clock BEFORE start so both the scheduler wait and the sensor
        // due-checks read it (issue #1095 §13 injectable clock seam).
        hsm_collector_test_install_manual_clock(collector.value, 1000000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_create_function_int_sensor(
                collector.value, "seam/func", 100, [](void*) -> int32_t { return 7; }, nullptr, &sensor) == HSM_RESULT_OK,
            "create function sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // The first post fires immediately on start (next_post == clock base).
        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "first periodic post should fire immediately on start");
        const auto first = hsm_collector_sent_count(collector.value);

        // Real time passing must NOT advance the virtual clock: no further posts appear.
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
        Require(hsm_collector_sent_count(collector.value) == first, "frozen virtual clock: real time must not drive posts");

        // Advancing virtual time past one period makes exactly one more post due.
        hsm_collector_test_advance_clock_ms(collector.value, 150);
        Require(
            WaitForSentCountAtLeast(collector.value, first + 1, 2000),
            "advancing the virtual clock should drive the next post");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // Fake metric-source factory for the live-reader plumbing test (#1164): every read returns 42.0
    // (OK). `fail_next` forces the next read to return ERROR once (exercises dispose+recreate);
    // `decline` makes the factory return 0 (a declined recreate). `creates`/`reads` count factory and
    // read calls so the test can poll the async scheduler deterministically.
    struct FakeMetricFactoryState
    {
        std::atomic<int> creates{ 0 };
        std::atomic<int> reads{ 0 };
        std::atomic<bool> fail_next{ false };
        std::atomic<bool> decline{ false };
    };

    inline hsm_metric_read_t FakeMetricRead(void* user_data, double* out_value)
    {
        auto* state = static_cast<FakeMetricFactoryState*>(user_data);
        ++state->reads;
        if (state->fail_next.exchange(false))
            return HSM_METRIC_READ_ERROR;
        *out_value = 42.0;
        return HSM_METRIC_READ_OK;
    }

    inline void FakeMetricDispose(void*) {}

    inline int FakeMetricFactory(
        void* factory_user_data, const char* /*sensor_path*/, hsm_metric_read_fn* out_read,
        hsm_metric_dispose_fn* out_dispose, void** out_source_user_data)
    {
        auto* state = static_cast<FakeMetricFactoryState*>(factory_user_data);
        if (state->decline.load())
            return 0; // declined recreate -> CreateMetricSource returns null
        ++state->creates;
        *out_read = &FakeMetricRead;
        *out_dispose = &FakeMetricDispose;
        *out_source_user_data = factory_user_data; // share state across recreates
        return 1;
    }

    // Poll an atomic counter up to timeout_ms (the scheduler drives reads/creates on its own thread).
    inline bool WaitForAtomicAtLeast(std::atomic<int>& counter, int target, int timeout_ms)
    {
        for (int waited = 0; waited < timeout_ms && counter.load() < target; waited += 10)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        return counter.load() >= target;
    }

    // #1164: a default DoubleBar sensor (Total CPU) bound to a metric source at Start samples its
    // reader at a sub-period tick into a 5-min bar and posts partial snapshots of it (real
    // Min/Max/Mean/Count, #1428). An ERROR read posts nothing and recreates the source; a
    // DECLINED recreate parks the sensor (no silent NO_VALUE forever). The manual clock drives cadence
    // deterministically; reads/creates are polled because the scheduler runs on its own thread.
    void NativeMetricSourceDrivesDefaultBarSensor()
    {
        FakeMetricFactoryState fake;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory(collector.value, &FakeMetricFactory, &fake) == HSM_RESULT_OK,
            "set metric-source factory failed");
        hsm_collector_test_install_manual_clock(collector.value, 1000000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_TOTAL_CPU, nullptr, &sensor) == HSM_RESULT_OK,
            "add Total CPU default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // First sample fires on Start and goes into the open 5-min bar — nothing is posted yet: partial
        // posts are aligned to wall-clock multiples of the 15 s post period, and the clock base
        // (1 000 000 ms) is 10 s into such a period, so the first post is due 5 s after Start (#1428).
        Require(WaitForAtomicAtLeast(fake.reads, 1, 2000), "first metric sample should fire on Start");
        Require(fake.creates.load() == 1, "factory should create the source once at Start");
        Require(hsm_collector_sent_count(collector.value) == 0, "no partial post before the first aligned post time");

        // +5 s: the second 5 s sample and the first aligned post fall due together; the sample is taken
        // first, so the partial bar carries both.
        hsm_collector_test_advance_clock_ms(collector.value, 5000);
        Require(WaitForAtomicAtLeast(fake.reads, 2, 2000), "each sample tick should read the source");
        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "the partial bar should post at the aligned post time");

        const char* json = nullptr;
        Require(hsm_collector_get_sent_json(collector.value, 0, &json) == HSM_RESULT_OK, "sent payload lookup failed");
        const std::string payload = json;
        Contains(payload, "\"Type\":5");  // DoubleBar
        Contains(payload, "\"Mean\":42"); // every sample read 42
        Contains(payload, "\"Min\":42");
        Contains(payload, "\"Max\":42");
        Contains(payload, "\"Count\":1"); // the Start read only primed the source; the +5 s read is the first sample
        Require(
            std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs")) - std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs")) == 300000,
            "a default bar spans the catalog bar period (5 min), not the post period");

        // ERROR read -> nothing posted, source disposed + recreated (poll the recreate).
        const auto after_first = hsm_collector_sent_count(collector.value);
        const int creates_before = fake.creates.load();
        fake.fail_next.store(true);
        hsm_collector_test_advance_clock_ms(collector.value, 5000);
        Require(
            WaitForAtomicAtLeast(fake.creates, creates_before + 1, 2000),
            "an ERROR read must recreate the source via the factory");
        Require(hsm_collector_sent_count(collector.value) == after_first, "an ERROR read must post nothing");

        // DECLINED recreate: ERROR read + a factory that now returns 0 -> the sensor stops driving
        // (parked) instead of looping on NO_VALUE forever. No further reads occur after it parks.
        const int reads_before_park = fake.reads.load();
        fake.decline.store(true);
        fake.fail_next.store(true);
        hsm_collector_test_advance_clock_ms(collector.value, 5000);
        Require(WaitForAtomicAtLeast(fake.reads, reads_before_park + 1, 2000), "the parking ERROR read should fire");
        std::this_thread::sleep_for(std::chrono::milliseconds(300));
        const int reads_parked = fake.reads.load();
        hsm_collector_test_advance_clock_ms(collector.value, 60000);
        std::this_thread::sleep_for(std::chrono::milliseconds(300));
        Require(fake.reads.load() == reads_parked, "a declined recreate must park the sensor (no further reads)");
        Require(hsm_collector_sent_count(collector.value) == after_first, "a parked metric sensor posts nothing further");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // #1164 value-source plugin: a CUSTOM Double sensor created via create_metric_double_sensor is
    // bound to the installed factory at Start and posts the read value as a Double (the crypto-quote
    // plugin path, exercised here with the deterministic fake factory).
    // ---- Typed metric sources + read-failure reporting (#1426) --------------------------------

    // A typed source whose every read fails and stays usable — the /proc case.
    struct FailingMetricState
    {
        std::atomic<int> reads{ 0 };
        std::atomic<int> creates{ 0 };
    };

    inline hsm_metric_read_t FailingMetricRead(void* user_data, hsm_metric_sample_t* sample)
    {
        ++static_cast<FailingMetricState*>(user_data)->reads;
        sample->error = "procfs is unreadable";
        return HSM_METRIC_READ_SAMPLE_ERROR;
    }

    inline void FailingMetricDispose(void*) {}

    inline int FailingMetricFactory(void* factory_user_data, const char* /*sensor_path*/, hsm_metric_source_t* out_source)
    {
        auto* state = static_cast<FailingMetricState*>(factory_user_data);
        ++state->creates;
        out_source->read_sample = &FailingMetricRead;
        out_source->dispose = &FailingMetricDispose;
        out_source->user_data = state;
        return 1;
    }

    // A read failure that leaves the source usable must be REPORTED — on the `.module/Collector
    // errors` sensor and as one Error-status value on the sensor itself (managed BuildSensorValue's
    // catch arm) — and must NOT recreate the source, so a stateful reader keeps its baseline.
    void NativeMetricSampleErrorIsReported()
    {
        FailingMetricState fake;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory_ex(collector.value, &FailingMetricFactory, &fake) == HSM_RESULT_OK,
            "set typed metric-source factory failed");
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_COLLECTOR_ERRORS, nullptr, nullptr) ==
                HSM_RESULT_OK,
            "registering the collector-errors sensor failed");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_create_metric_double_sensor(collector.value, "plugin/broken", 100, &sensor) == HSM_RESULT_OK,
            "create metric double sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // The failing read posts an Error value AND an error line, so two payloads per tick.
        Require(WaitForSentCountAtLeast(collector.value, 2, 3000), "a failing read should post");

        bool saw_error_value = false;
        bool saw_error_report = false;
        const size_t count = hsm_collector_sent_count(collector.value);
        for (size_t i = 0; i < count; ++i)
        {
            const std::string payload = SentJson(collector.value, i);

            if (payload.find("plugin/broken") != std::string::npos &&
                payload.find("\"Status\":3") != std::string::npos &&
                payload.find("\"Comment\":\"procfs is unreadable\"") != std::string::npos)
                saw_error_value = true;

            if (payload.find("Collector errors") != std::string::npos &&
                payload.find("Sensor: ") != std::string::npos &&
                payload.find("procfs is unreadable") != std::string::npos)
                saw_error_report = true;
        }

        Require(saw_error_value, "the sensor should post one Error-status value carrying the failure message");
        Require(saw_error_report, "the failure should reach the .module/Collector errors sensor");
        Require(fake.creates.load() == 1, "a sample failure must NOT recreate the source");
        Require(fake.reads.load() >= 1, "the source should have been read");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // A typed source can carry a TimeSpan, a status and a comment — what the disk-space prediction
    // needs and what the double-only seam could not express.
    struct TimeSpanMetricState
    {
        std::atomic<int> reads{ 0 };
        std::atomic<int> refreshes{ 0 };
    };

    inline hsm_metric_read_t TimeSpanMetricRead(void* user_data, hsm_metric_sample_t* sample)
    {
        ++static_cast<TimeSpanMetricState*>(user_data)->reads;
        sample->kind = HSM_METRIC_VALUE_TIMESPAN_MS;
        sample->timespan_ms = 3723000; // 1:02:03
        sample->status = HSM_SENSOR_STATUS_OFF_TIME;
        sample->comment = "still calibrating";
        return HSM_METRIC_READ_OK;
    }

    inline hsm_metric_read_t TimeSpanMetricRefresh(void* user_data, hsm_metric_sample_t* /*sample*/)
    {
        ++static_cast<TimeSpanMetricState*>(user_data)->refreshes;
        return HSM_METRIC_READ_NO_VALUE;
    }

    inline void TimeSpanMetricDispose(void*) {}

    inline int TimeSpanMetricFactory(void* factory_user_data, const char* /*sensor_path*/, hsm_metric_source_t* out_source)
    {
        out_source->read_sample = &TimeSpanMetricRead;
        out_source->refresh = &TimeSpanMetricRefresh;
        out_source->refresh_period_ms = 20;
        out_source->dispose = &TimeSpanMetricDispose;
        out_source->user_data = factory_user_data;
        return 1;
    }

    void NativeMetricTimeSpanSourcePostsTypedValue()
    {
        TimeSpanMetricState fake;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory_ex(collector.value, &TimeSpanMetricFactory, &fake) == HSM_RESULT_OK,
            "set typed metric-source factory failed");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_test_create_metric_timespan_sensor(collector.value, "plugin/prediction", 400, &sensor) ==
                HSM_RESULT_OK,
            "create metric timespan sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "the typed source should post on Start");

        const std::string payload = SentJson(collector.value, 0);
        Contains(payload, "\"Type\":7"); // TimeSpan
        Contains(payload, "\"Value\":\"01:02:03\"");
        Contains(payload, "\"Status\":0");
        Contains(payload, "\"Comment\":\"still calibrating\"");

        // The auxiliary tick runs on ITS OWN cadence (20 ms here vs a 400 ms post), which is what
        // lets the prediction sample free space far more often than it posts.
        for (int i = 0; i < 200 && fake.refreshes.load() < 5; ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        Require(
            fake.refreshes.load() > fake.reads.load(),
            "the refresh tick must run more often than the post tick");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // ---- Disk-space prediction math (#1426, reworked in #1445) --------------------------------
    // The SAME scripted free-space series as the managed unit tests
    // (FreeDiskSpacePredictionTests in HSMDataCollector.Tests) with the SAME expected numbers, so
    // the two collectors are pinned to one set of values rather than to each other's opinion
    // (repo rule #10). All figures are MiB-aligned so the rendered drain rate is an exact short
    // decimal that both collectors' formatters agree on.
    namespace disk_prediction_series
    {
        constexpr double kSeedFreeSpace = 52428800000.0;  // 50 000 MiB
        constexpr double kDrainPerInterval = 314572800.0; // 300 MiB per 10 min interval = 0.5 MiB/sec
        constexpr double kIntervalSeconds = 600.0;
        constexpr int64_t kCeilingMs = 31536000000LL; // 365 days

        // The host from the #1445 report in its own numbers: 51 GB free, draining ~1.3 GB/h. Decimal
        // GB and a rate that is not a round MiB figure, on purpose - these two series check the
        // retuned window against the real thing rather than against a convenient one.
        constexpr double kDemoFreeSpace = 51000000000.0;
        constexpr double kDemoDrainPerInterval = 216666666.0; // per 10 min = 1.3 GB/h

        // Mirrors the managed PredictionProbe: a seeded sampler plus a free-space cursor.
        struct Probe
        {
            explicit Probe(int64_t calibration_requests, double start_free_space = kSeedFreeSpace)
                : prediction(calibration_requests), free_space(start_free_space)
            {
                prediction.Sample(free_space, 0.0); // the Start seed, no calibration credit
            }

            void Sample(double next_free_space)
            {
                free_space = next_free_space;
                prediction.Sample(free_space, kIntervalSeconds);
            }

            void DrainSteadily(int intervals) { Drain(intervals, kDrainPerInterval); }

            void Drain(int intervals, double per_interval)
            {
                for (int i = 0; i < intervals; ++i)
                    Sample(free_space - per_interval);
            }

            void Idle(int intervals)
            {
                for (int i = 0; i < intervals; ++i)
                    Sample(free_space);
            }

            hsm::collector::DiskPredictionPost Post() { return prediction.NextPost(free_space); }

            hsm::collector::DiskSpacePrediction prediction;
            double free_space;
        };

        inline bool StartsWith(const std::string& text, const char* prefix)
        {
            return text.rfind(prefix, 0) == 0;
        }
    } // namespace disk_prediction_series

    void NativeDiskPredictionCalibratesThenPredicts()
    {
        using namespace disk_prediction_series;

        Probe probe(3);

        // Three 10-minute intervals, 300 MiB consumed each: a steady 0.5 MiB/sec.
        probe.DrainSteadily(3);

        const auto post = probe.Post();

        // 49 100 MiB left at 0.5 MiB/sec = 98 200 s.
        Require(post.value_ms == 98200000, "unexpected steady-drain prediction");
        Require(post.status == 1, "a real estimate carries Ok");
        Require(post.comment == "Free space decreases by 1800.0 Mbytes/hour.", "unexpected steady-drain comment");
    }

    void NativeDiskPredictionDecaysWhenDrainStops()
    {
        using namespace disk_prediction_series;

        Probe probe(3);
        probe.DrainSteadily(3);

        const auto draining = probe.Post();

        probe.Idle(10); // the burst is over: ten flat intervals (100 minutes)

        const auto relaxed = probe.Post();

        // The estimate must move AWAY from doom as the burst ages out of the EMA. Before #1445 only
        // positive samples were folded in, so this was bit-for-bit the previous estimate.
        Require(relaxed.value_ms > draining.value_ms, "the estimate must decay while the disk is idle");

        // 0.5 MiB/sec * (36/37)^10 = 0.38017 MiB/sec over 49 100 MiB. The rate halves every 4.22 h,
        // so 100 minutes of idling is worth about a third of the estimate - the deliberate price of
        // a six-hour window.
        Require(relaxed.value_ms == 129152769, "unexpected decayed prediction");
        Require(relaxed.status == 1, "a decayed estimate is still a real estimate");

        // 0.38017 MiB/sec is 1368.611775 MiB/hour. The whole mantissa is pinned since #1460: the
        // comment rounds the rate to six decimals with integer arithmetic, so managed net472,
        // managed net8.0 and this collector all render it identically.
        Require(
            relaxed.comment == "Free space decreases by 1368.611775 Mbytes/hour.",
            ("unexpected decayed-drain comment: " + relaxed.comment).c_str());
    }

    void NativeDiskPredictionReportsGrowthWhenSpaceIsFreed()
    {
        using namespace disk_prediction_series;

        Probe probe(1);

        // 300 MiB freed over one 10-minute interval seeds the EMA at -0.5 MiB/sec. Unreachable
        // before #1445.
        probe.Sample(kSeedFreeSpace + kDrainPerInterval);

        const auto post = probe.Post();

        Require(post.value_ms == kCeilingMs, "a growing disk posts the ceiling");
        Require(post.status == 0, "a growing disk posts OffTime");
        Require(
            post.comment == "Free space increases by 1800.0 Mbytes/hour. Value cannot be calculated.",
            "unexpected growth comment");
    }

    void NativeDiskPredictionRelaxesWhenFreeSpaceFlaps()
    {
        using namespace disk_prediction_series;

        Probe probe(1);

        // One 300 MiB write, then ten intervals alternating 300 MiB freed / 300 MiB written.
        probe.Sample(kSeedFreeSpace - kDrainPerInterval);

        const auto first = probe.Post();

        for (int i = 0; i < 10; ++i)
            probe.Sample(i % 2 == 0 ? kSeedFreeSpace : kSeedFreeSpace - kDrainPerInterval);

        const auto last = probe.Post();

        Require(first.value_ms == 99400000, "unexpected first flapping prediction");
        Require(last.value_ms == 130168963, "unexpected last flapping prediction");
        Require(last.status == 1, "a flapping disk still reports a real estimate");

        // A disk that writes as much as it frees must not converge on an alarming estimate.
        Require(last.value_ms > first.value_ms, "flapping must relax the estimate");
    }

    void NativeDiskPredictionReportsNoDrainOnIdleDisk()
    {
        using namespace disk_prediction_series;

        Probe probe(3);
        probe.Idle(5);

        const auto post = probe.Post();

        // An explicit state, not a stale number and not zero.
        Require(post.value_ms == kCeilingMs, "an idle disk posts the ceiling");
        Require(post.status == 0, "an idle disk posts OffTime");
        Require(
            post.comment == "Free space is not decreasing. Value cannot be calculated.",
            "unexpected idle-disk comment");
    }

    void NativeDiskPredictionClampsAbsurdlySlowDrain()
    {
        using namespace disk_prediction_series;

        Probe probe(1, 2000000000000000000.0);

        // 1 KiB/sec over two exabytes of free space: ~62 million years, which managed
        // TimeSpan.FromSeconds cannot represent at all (it threw before #1445).
        probe.Sample(2000000000000000000.0 - 614400.0);

        const auto post = probe.Post();

        Require(post.value_ms == kCeilingMs, "an unrepresentable prediction is clamped to the ceiling");
        Require(post.status == 0, "a clamped prediction posts OffTime");
        Require(
            post.comment == "Free space decreases by 3.515625 Mbytes/hour. More than 365 days left.",
            "unexpected clamped-drain comment");
    }

    void NativeDiskPredictionCalibrationCountsMeasurements()
    {
        using namespace disk_prediction_series;

        Probe probe(3);
        probe.DrainSteadily(2);

        // Three posts in a row without a single new measurement: the counter must not move. Before
        // #1445 it advanced per POST, so a 5 min post cadence finished a "3 measurement"
        // calibration without ever having taken three measurements.
        for (int i = 0; i < 3; ++i)
        {
            const auto calibrating = probe.Post();

            Require(
                calibrating.comment == "Calibration request (2/3). Value cannot be calculated yet.",
                "the calibration counter must follow the sampling clock, not the post clock");
            Require(calibrating.status == 0, "a calibration post carries OffTime");

            // And never zero, which an alert reads as "the disk is full NOW".
            Require(calibrating.value_ms == kCeilingMs, "a calibration post carries the ceiling, not zero");
        }

        probe.DrainSteadily(1);

        const auto predicting = probe.Post();

        Require(predicting.status == 1, "the third measurement ends calibration");
        Require(
            StartsWith(predicting.comment, "Free space decreases by "),
            "the first post after calibration reports the drain speed");
    }

    // The #1445 report's own series: 51 GB free, losing ~1.3 GB/h, where the minute-scale window
    // reported a four-fold swing between adjacent posts while free space was actually growing. The
    // managed FreeDiskSpacePredictionTests run the same two series and assert the same numbers.
    void NativeDiskPredictionMatchesTheReportedHost()
    {
        using namespace disk_prediction_series;

        Probe probe(3, kDemoFreeSpace);

        // Calibration is three measurements, so the first estimate lands 30 minutes after Start.
        probe.Drain(3, kDemoDrainPerInterval);

        const auto first_estimate = probe.Post();

        Require(first_estimate.status == 1, "the first estimate carries Ok");
        Require(first_estimate.value_ms == 139430770, "unexpected first estimate"); // 1.61 days

        // Four more hours of the same drain: the rate is unchanged, so the estimate is just the
        // countdown of the free space that is actually gone.
        probe.Drain(21, kDemoDrainPerInterval);

        const auto later = probe.Post();

        Require(later.value_ms == 126830770, "unexpected estimate four hours in"); // 1.47 days
    }

    void NativeDiskPredictionBarelyMovesOnATenMinuteBurst()
    {
        using namespace disk_prediction_series;

        Probe probe(3, kDemoFreeSpace);
        probe.Drain(24, kDemoDrainPerInterval);

        const auto steady = probe.Post();

        // One 10-minute interval at FOUR TIMES the drain - the size of swing the reported host
        // showed between adjacent posts. A single sample moves the estimate by at most the
        // smoothing factor (2.7 %) of the distance to what it just measured.
        probe.Drain(1, kDemoDrainPerInterval * 4.0);

        const auto after_burst = probe.Post();

        Require(after_burst.value_ms == 115098462, "unexpected estimate after the burst");
        Require(after_burst.status == 1, "a burst does not change the state");

        const double swing = 1.0 - static_cast<double>(after_burst.value_ms) / static_cast<double>(steady.value_ms);
        Require(swing < 0.10, "a 10-minute burst must not move the estimate by a tenth");
    }

    void NativeMetricSourceDrivesCustomDoubleSensor()
    {
        FakeMetricFactoryState fake;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory(collector.value, &FakeMetricFactory, &fake) == HSM_RESULT_OK,
            "set metric-source factory failed");
        hsm_collector_test_install_manual_clock(collector.value, 1000000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_create_metric_double_sensor(collector.value, "plugin/quote", 2000, &sensor) == HSM_RESULT_OK,
            "create metric double sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "the bound plugin source should post on Start");
        Require(fake.creates.load() == 1, "factory should create the source once at Start");

        const char* json = nullptr;
        Require(hsm_collector_get_sent_json(collector.value, 0, &json) == HSM_RESULT_OK, "sent payload lookup failed");
        const std::string payload = json;
        Contains(payload, "\"Type\":2"); // Double
        Contains(payload, "\"Value\":42");
        Contains(payload, "plugin/quote"); // path tail (the collector prefixes computer/module)

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // #1428: a counting metric source (the n-th read returns n) so the partial-bar tests can pin
    // First/Last/Min/Max/Mean/Count exactly. Shared across recreates, like FakeMetricFactoryState.
    struct CountingMetricState
    {
        std::atomic<int> reads{ 0 };
    };

    inline hsm_metric_read_t CountingMetricRead(void* user_data, double* out_value)
    {
        auto* state = static_cast<CountingMetricState*>(user_data);
        *out_value = static_cast<double>(++state->reads);
        return HSM_METRIC_READ_OK;
    }

    inline int CountingMetricFactory(
        void* factory_user_data, const char* /*sensor_path*/, hsm_metric_read_fn* out_read,
        hsm_metric_dispose_fn* out_dispose, void** out_source_user_data)
    {
        *out_read = &CountingMetricRead;
        *out_dispose = &FakeMetricDispose;
        *out_source_user_data = factory_user_data;
        return 1;
    }

    // A unix-ms instant on a 5-min boundary (1 700 000 100 000 = 5 666 667 x 300 000), so the
    // expected OpenTime/CloseTime of every window is a literal. The tests start 1 s into the window,
    // which keeps every 5 s sample tick off the 15 s post grid and off the window boundary.
    constexpr int64_t kBarWindowStartMs = 1700000100000;

    struct MetricBarExpect
    {
        int64_t open_ms;
        int count;
        double first;
        double last;
    };

    void RequireMetricBarPayload(const std::string& payload, const MetricBarExpect& expect, const char* what)
    {
        const auto fail = [&](const char* field) {
            return std::string(what) + ": unexpected " + field + "\nActual: " + payload;
        };
        Require(std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs")) == expect.open_ms, fail("OpenTimeMs").c_str());
        Require(std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs")) == expect.open_ms + 300000, fail("CloseTimeMs").c_str());
        Require(std::stoi(NumberFieldFromPayload(payload, "Count")) == expect.count, fail("Count").c_str());
        Require(std::stod(NumberFieldFromPayload(payload, "First")) == expect.first, fail("First").c_str());
        Require(std::stod(NumberFieldFromPayload(payload, "Min")) == expect.first, fail("Min").c_str());
        Require(std::stod(NumberFieldFromPayload(payload, "Last")) == expect.last, fail("Last").c_str());
        Require(std::stod(NumberFieldFromPayload(payload, "Max")) == expect.last, fail("Max").c_str());
        // Samples are consecutive integers, so the mean is the midpoint (exact at precision 2).
        Require(std::stod(NumberFieldFromPayload(payload, "Mean")) == (expect.first + expect.last) / 2.0, fail("Mean").c_str());
    }

    // Drives a manual-clock Total CPU bar through one whole 5-min window and into the next, one
    // scheduler event at a time (a 5 s sample or a 15 s post), and returns the collector for asserts.
    // Expected values are derived from managed BarMonitoringSensorBase, step by step:
    //   start at W+1 s: read 1 only primes the source (managed collect loop starts one tick later),
    //   bar [W, W+5 min)
    //   post at W+15 s·j (j = 1..19): partial, OpenTime W, Count 3j-1 (samples 2.. at W+6 s+5 s·k)
    //   post at W+300 s: CloseTime == now is NOT past (strict <), so the old bar posts again, Count 59
    //   sample at W+301 s: CloseTime < now -> the closed bar is published (Count 59) and a new bar
    //   [W+5 min, W+10 min) opens with sample 61
    //   post at W+315 s: partial of the new bar, Count 3 (61..63)
    void WalkMetricBarThroughOneWindow(hsm_collector_t* collector, CountingMetricState& counting, int64_t until_offset_ms)
    {
        int64_t now_offset = 1000;
        int samples = 1;
        size_t posts = 0;
        Require(WaitForAtomicAtLeast(counting.reads, 1, 2000), "the first sample should fire on Start");

        int64_t next_sample = 6000;
        int64_t next_post = 15000;
        while ((std::min)(next_sample, next_post) <= until_offset_ms)
        {
            if (next_sample < next_post)
            {
                hsm_collector_test_advance_clock_ms(collector, next_sample - now_offset);
                now_offset = next_sample;
                ++samples;
                Require(WaitForAtomicAtLeast(counting.reads, samples, 2000), "each 5 s tick should take one sample");
                if (now_offset == 301000)
                {
                    // The roll publishes the closed window's bar.
                    ++posts;
                    Require(WaitForSentCountAtLeast(collector, posts, 2000), "the roll should publish the closed bar");
                }
                next_sample += 5000;
            }
            else
            {
                hsm_collector_test_advance_clock_ms(collector, next_post - now_offset);
                now_offset = next_post;
                ++posts;
                Require(WaitForSentCountAtLeast(collector, posts, 2000), "each 15 s post should publish one partial bar");
                next_post += 15000;
            }
        }

        // No stray posts beyond the ones the walk accounted for.
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
        Require(hsm_collector_sent_count(collector) == posts, "the walk must account for every posted bar");
    }

    // #1428: every partial post inside one 5-min window carries the same OpenTime/CloseTime while
    // Count/Last/Max/Mean grow — the server overwrites these in memory and stores ONE bar per window.
    void NativeMetricBarPartialPostsKeepOpenTime()
    {
        CountingMetricState counting;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory(collector.value, &CountingMetricFactory, &counting) == HSM_RESULT_OK,
            "set metric-source factory failed");
        hsm_collector_test_install_manual_clock(collector.value, kBarWindowStartMs + 1000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_TOTAL_CPU, nullptr, &sensor) == HSM_RESULT_OK,
            "add Total CPU default sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        WalkMetricBarThroughOneWindow(collector.value, counting, 45000);

        Require(hsm_collector_sent_count(collector.value) == 3, "three 15 s posts in the first 45 s");
        for (int j = 1; j <= 3; ++j)
        {
            RequireMetricBarPayload(
                SentJson(collector.value, static_cast<size_t>(j - 1)),
                { kBarWindowStartMs, 3 * j - 1, 2.0, 3.0 * j },
                "partial post inside the first window");
        }

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // #1428: at the window boundary the closed bar is published once more (the roll on the next
    // sample tick) and the following posts carry the NEW OpenTime, restarting Count from the first
    // sample of the new window. Exact values follow managed CheckCurrentBar (strict CloseTime < now).
    void NativeMetricBarRollsOverAtWindowBoundary()
    {
        CountingMetricState counting;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory(collector.value, &CountingMetricFactory, &counting) == HSM_RESULT_OK,
            "set metric-source factory failed");
        hsm_collector_test_install_manual_clock(collector.value, kBarWindowStartMs + 1000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_TOTAL_CPU, nullptr, &sensor) == HSM_RESULT_OK,
            "add Total CPU default sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        WalkMetricBarThroughOneWindow(collector.value, counting, 315000);

        // 19 partials (j = 1..19) + the post at the boundary + the roll + the first partial after it.
        Require(hsm_collector_sent_count(collector.value) == 22, "one window of posts, the roll, and one post of the next");
        for (int j = 1; j <= 19; ++j)
        {
            RequireMetricBarPayload(
                SentJson(collector.value, static_cast<size_t>(j - 1)),
                { kBarWindowStartMs, 3 * j - 1, 2.0, 3.0 * j },
                "partial post inside the first window");
        }
        RequireMetricBarPayload(SentJson(collector.value, 19), { kBarWindowStartMs, 59, 2.0, 60.0 }, "post at the boundary instant");
        RequireMetricBarPayload(SentJson(collector.value, 20), { kBarWindowStartMs, 59, 2.0, 60.0 }, "closed bar published by the roll");
        RequireMetricBarPayload(
            SentJson(collector.value, 21), { kBarWindowStartMs + 300000, 3, 61.0, 63.0 }, "first partial of the next window");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // #1428 (PR #1107 contract, now for metric bars too): Stop flushes the in-progress partial bar,
    // and re-opens it so a stop -> start -> stop cycle does not resend the already-flushed samples.
    void NativeMetricBarFlushesPartialOnStop()
    {
        CountingMetricState counting;
        auto collector = CreateCollector();
        Require(
            hsm_collector_set_metric_source_factory(collector.value, &CountingMetricFactory, &counting) == HSM_RESULT_OK,
            "set metric-source factory failed");
        hsm_collector_test_install_manual_clock(collector.value, kBarWindowStartMs + 1000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_FREE_RAM_MEMORY, nullptr, &sensor) == HSM_RESULT_OK,
            "add Free RAM default sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Read 1 at Start only primes the source (managed: first sample one BarTickPeriod after Start).
        Require(WaitForAtomicAtLeast(counting.reads, 1, 2000), "the priming read should fire on Start");
        hsm_collector_test_advance_clock_ms(collector.value, 5000);
        Require(WaitForAtomicAtLeast(counting.reads, 2, 2000), "the first sample should fire at +5 s");
        Require(hsm_collector_sent_count(collector.value) == 0, "no post before the first aligned 15 s post time");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(hsm_collector_sent_count(collector.value) == 1, "Stop must flush the partial bar exactly once");
        RequireMetricBarPayload(SentJson(collector.value, 0), { kBarWindowStartMs, 1, 2.0, 2.0 }, "stop flush");

        // Restart in the same window: the bar was re-opened empty, so the next flush carries only the
        // new run's sample (read 4; read 3 primed the rebound source), not the one already flushed.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
        Require(WaitForAtomicAtLeast(counting.reads, 3, 2000), "the restart should prime immediately");
        hsm_collector_test_advance_clock_ms(collector.value, 5000);
        Require(WaitForAtomicAtLeast(counting.reads, 4, 2000), "the restart's first sample should fire at +5 s");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");
        Require(hsm_collector_sent_count(collector.value) == 2, "the second stop flushes the second run only");
        RequireMetricBarPayload(SentJson(collector.value, 1), { kBarWindowStartMs, 1, 4.0, 4.0 }, "second stop flush");

        hsm_sensor_release(sensor);
    }

    // #1428 (parity audit follow-up): a PUSH-fed built-in bar — the queue diagnostics
    // (`.module/Collector queue stats/...`), which no metric source drives — follows managed
    // PublicBarMonitoringSensor: partial posts every 15 s with a stable OpenTime over the 5-min
    // window, a roll on the 5 s tick (no further value needed to publish the closed bar), and the stop
    // flush. Before, it published only on roll-on-add / stop, i.e. at most once per 5 min.
    void NativeBuiltInPushBarPostsPartials()
    {
        auto collector = CreateCollector();
        hsm_collector_test_install_manual_clock(collector.value, kBarWindowStartMs + 1000);

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_QUEUE_PACKAGE_VALUES_COUNT, nullptr, &sensor) == HSM_RESULT_OK,
            "add Items count in package default sensor failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        const auto field = [&](size_t index, const char* name) {
            return std::stoll(NumberFieldFromPayload(SentJson(collector.value, index), name));
        };

        Require(hsm_sensor_add_bar_int(sensor, 5) == HSM_RESULT_OK, "add 5 failed");
        Require(hsm_sensor_add_bar_int(sensor, 7) == HSM_RESULT_OK, "add 7 failed");
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        Require(hsm_collector_sent_count(collector.value) == 0, "nothing posts before the first aligned 15 s post time");

        // W+15 s: first partial of [W, W+5 min).
        hsm_collector_test_advance_clock_ms(collector.value, 14000);
        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "the push-fed bar should post a partial at W+15 s");
        Require(field(0, "OpenTimeMs") == kBarWindowStartMs && field(0, "CloseTimeMs") == kBarWindowStartMs + 300000,
                "the partial spans the 5-min window");
        Require(field(0, "Count") == 2 && field(0, "Min") == 5 && field(0, "Max") == 7, "first partial aggregates 5, 7");

        // W+30 s: same OpenTime, Count grown.
        Require(hsm_sensor_add_bar_int(sensor, 9) == HSM_RESULT_OK, "add 9 failed");
        hsm_collector_test_advance_clock_ms(collector.value, 15000);
        Require(WaitForSentCountAtLeast(collector.value, 2, 2000), "the push-fed bar should post a partial at W+30 s");
        Require(field(1, "OpenTimeMs") == kBarWindowStartMs && field(1, "Count") == 3 && field(1, "Max") == 9,
                "second partial keeps the OpenTime and accumulates");

        // Jump past the window: the tick rolls and publishes the closed bar with no new value; the
        // post that falls due in the same call sees the fresh, empty bar and posts nothing.
        hsm_collector_test_advance_clock_ms(collector.value, 271000); // W+301 s
        Require(WaitForSentCountAtLeast(collector.value, 3, 2000), "the tick should publish the closed bar");
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        Require(hsm_collector_sent_count(collector.value) == 3, "an empty new bar posts nothing");
        Require(field(2, "OpenTimeMs") == kBarWindowStartMs && field(2, "Count") == 3, "the roll publishes the closed window");

        // A value in the new window, then Stop: flushed as a partial of [W+5 min, W+10 min).
        Require(hsm_sensor_add_bar_int(sensor, 11) == HSM_RESULT_OK, "add 11 failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(hsm_collector_sent_count(collector.value) == 4, "Stop flushes the new window's partial");
        Require(field(3, "OpenTimeMs") == kBarWindowStartMs + 300000 && field(3, "Count") == 1 && field(3, "First") == 11,
                "stop flush of the next window");

        hsm_sensor_release(sensor);
    }

    // #1428 review round 3: the two publishers of one push-fed bar - roll-on-add on a caller thread
    // and the scheduler's tick roll / partial post - must be totally ordered, or the wire can carry a
    // partial of window W+1 before the closed bar of W. The server persists on a NEW OpenTime, so that
    // reordering reorders stored bars. Race-shaped by construction (a fast pusher against a 10 ms post
    // cadence over 100 ms windows); the assertion is the invariant, not a timing.
    void NativeBuiltInPushBarPublishesAreOrdered()
    {
        auto collector = CreateCollector();

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_test_create_sampled_bar_sensor(collector.value, "race/push/ordered", 1, 100, 10, 10, 0, &sensor) ==
                HSM_RESULT_OK,
            "create push-fed bar failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        std::atomic<bool> stop{ false };
        std::atomic<int> pushed{ 0 };
        std::thread pusher([&] {
            while (!stop.load())
            {
                hsm_sensor_add_bar_int(sensor, ++pushed);
                std::this_thread::sleep_for(std::chrono::microseconds(200));
            }
        });

        std::this_thread::sleep_for(std::chrono::milliseconds(2000));
        stop.store(true);
        pusher.join();
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        // Delivery order must never step back to an older window, and within one window every posted
        // snapshot must be at least as complete as the previous one.
        long long previous_open = -1;
        std::map<long long, int> last_count;
        const auto count = hsm_collector_sent_count(collector.value);
        Require(count > 0, "the push-fed bar should have published");
        for (std::size_t index = 0; index < count; ++index)
        {
            const auto payload = SentJson(collector.value, index);
            const auto open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));
            const auto bar_count = std::stoi(NumberFieldFromPayload(payload, "Count"));

            Require(open >= previous_open, ("a partial of a newer window overtook an older bar: " + payload).c_str());
            previous_open = open;

            const auto seen = last_count.find(open);
            Require(
                seen == last_count.end() || seen->second <= bar_count,
                ("a stale snapshot of one window was published after a fuller one: " + payload).c_str());
            last_count[open] = bar_count;
        }

        hsm_sensor_release(sensor);
    }

    // Real-time bar-shape check for the live platform factories (#1428): every Total CPU payload is a
    // partial of an aligned 5-min bar, and posts inside one window share its OpenTime. Waits for
    // `posts` Total CPU payloads (15 s apart) — set HSM_LIVE_BAR_POSTS=22 to watch past a whole window.
    // Clamped to >= 3: two posts may straddle a window boundary and share no OpenTime; three span 30 s,
    // so at most one boundary, and some window holds two of them.
    void RequireLiveTotalCpuPartialPosts(hsm_collector_t* collector)
    {
        int posts = 3;
#if defined(_MSC_VER)
        char* env = nullptr;
        size_t env_len = 0;
        if (_dupenv_s(&env, &env_len, "HSM_LIVE_BAR_POSTS") == 0 && env != nullptr)
        {
            posts = (std::max)(3, std::atoi(env));
            std::free(env);
        }
#else
        if (const char* env = std::getenv("HSM_LIVE_BAR_POSTS"))
            posts = (std::max)(3, std::atoi(env));
#endif

        const auto count_cpu = [&](std::vector<std::string>& out) {
            out.clear();
            const auto count = hsm_collector_sent_count(collector);
            for (std::size_t i = 0; i < count; ++i)
            {
                auto payload = SentJson(collector, i);
                if (payload.find("/Total CPU\"") != std::string::npos)
                    out.push_back(std::move(payload));
            }
        };

        std::vector<std::string> cpu;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(20 + 15 * posts);
        do
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            count_cpu(cpu);
        } while (static_cast<int>(cpu.size()) < posts && std::chrono::steady_clock::now() < deadline);
        Require(static_cast<int>(cpu.size()) >= posts, "Total CPU should post a partial bar every 15 s");

        std::map<long long, int> posts_per_open;
        long long previous_open = 0;
        for (const auto& payload : cpu)
        {
            Contains(payload, "\"Type\":5"); // DoubleBar
            const auto open = std::stoll(NumberFieldFromPayload(payload, "OpenTimeMs"));
            const auto close = std::stoll(NumberFieldFromPayload(payload, "CloseTimeMs"));
            Require(close - open == 300000, "a live Total CPU bar spans 5 min, not the 15 s post period");
            Require(open % 300000 == 0, "a live Total CPU bar is aligned to the 5-min grid");
            Require(open >= previous_open, "live bar OpenTimes never go backwards");
            previous_open = open;
            ++posts_per_open[open];
        }

        // 15 s posts over a 5-min grid: a run of N posts spans at most ceil(N/20)+1 windows, so some
        // window saw several posts sharing its OpenTime.
        int largest = 0;
        for (const auto& entry : posts_per_open)
            largest = (std::max)(largest, entry.second);
        Require(largest >= 2, "several 15 s posts must share one 5-min OpenTime");
        std::printf("live Total CPU: %zu posts over %zu window(s), up to %d sharing one OpenTime\n",
                    cpu.size(), posts_per_open.size(), largest);
    }

#if defined(_WIN32)
    // #1164 Windows smoke: the real PDH factory drives a live Total CPU reading. Uses real time. The
    // bar aggregates 5 s samples into a 5-min bar and posts a partial of it on the 15 s wall-clock
    // grid, so the first DoubleBar lands within one post period — the timeout allows a slow runner.
    void NativeWindowsMetricSourcesProduceLiveValue()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_windows_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Windows metric sources should succeed on Windows");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_TOTAL_CPU, nullptr, &sensor) == HSM_RESULT_OK,
            "add Total CPU default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Several 15 s partial posts of one aligned 5-min PDH bar (#1428).
        RequireLiveTotalCpuPartialPosts(collector.value);

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // Mirror of NativeLinuxFreeDiskBindsOnlyTheUnixRow (#1426 review): the Windows disk readers bind
    // by DRIVE LETTER, so they must bind ONLY a row whose name carries one as a standalone token.
    // The letter-LESS Unix rows are registerable on a Windows host (the catalog ids are
    // platform-agnostic) and end in "on disk" — parsing the 'n' of "on" would bind them to N:, which
    // either reports an unrelated volume under a label naming the root filesystem or fails on every
    // post period. Driven through the factory seam, so the binding decision itself is asserted.
    void NativeWindowsDiskBindsOnlyLetteredRows()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_windows_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Windows metric sources should succeed on Windows");

        double values[2] = { 0.0, 0.0 };
        int32_t recreated = 0;

        // The lettered rows bind AND read: C: exists on every Windows runner.
        Require(
            hsm_collector_test_drive_metric_source(
                collector.value, "host/.computer/Disks monitoring/Free space on C disk", 2, values, &recreated) == 2,
            "a lettered free-disk row must bind to that drive");
        Require(
            hsm_collector_test_drive_metric_source(
                collector.value, "host/.computer/Disks monitoring/Free space on C disk prediction", 2, values,
                &recreated) == 2,
            "a lettered prediction row must bind to that drive");
        Require(
            values[0] == 31536000000.0 && values[1] == 31536000000.0,
            "the opening prediction reads are calibration posts, which carry the 365-day ceiling "
            "rather than zero (#1445)");

        // Free space is posted in WHOLE megabytes, like managed WindowsDiskInfo.FreeSpaceMb (an
        // integer division of the byte count). The native source used to post the fraction, so the
        // same sensor read 51234.87109375 here and 51234 from the managed collector on the same
        // host — a rule #10 divergence on one sensor path.
        double free_space[2] = { 0.0, 0.0 };
        Require(
            hsm_collector_test_drive_metric_source(
                collector.value, "host/.computer/Disks monitoring/Free space on C disk", 2, free_space,
                &recreated) == 2,
            "the lettered free-disk row must read twice");
        for (const double reading : free_space)
        {
            Require(reading > 0.0, "a live free-space read must be positive");
            Require(
                reading == std::floor(reading),
                ("free space must be posted in whole megabytes, got: " +
                 std::to_string(static_cast<long long>(reading * 1000.0)) + " (x1000)")
                    .c_str());
        }

        // The letter-less rows are asserted on the BINDING DECISION, not on how many samples they
        // produced. A count assertion cannot fail on a runner without an N: drive: the mis-bound row
        // reads nothing there either, and since #1426 a failing disk read answers SAMPLE_ERROR —
        // which keeps the source, so it does not move the recreate counter either. Both weaker forms
        // were observed passing against the unfixed parser on an N:-less machine.
        Require(
            hsm_collector_test_metric_source_binds(
                collector.value, "host/.computer/Disks monitoring/Free space on disk") == 0,
            "the letter-less Unix free-disk row must be declined, not bound to drive N:");
        Require(
            hsm_collector_test_metric_source_binds(
                collector.value, "host/.computer/Disks monitoring/Free space on disk prediction") == 0,
            "the letter-less Unix prediction row must be declined, not bound to drive N:");
        Require(
            hsm_collector_test_metric_source_binds(
                collector.value, "host/.computer/Disks monitoring/Active time on disk") == 0,
            "a letter-less LogicalDisk row must be declined too");

        // The same seam confirms the lettered rows really are bound, so the assertions above are a
        // genuine contrast rather than a source that declines everything.
        Require(
            hsm_collector_test_metric_source_binds(
                collector.value, "host/.computer/Disks monitoring/Free space on C disk") == 1,
            "a lettered free-disk row must bind");
    }

    // #1164 Windows smoke: a Process default sensor binds to THIS process's PDH instance (the PID-
    // resolved "<exe>" / "<exe>#N"), so the per-process counter path resolves and a DoubleBar is
    // produced. Exercises CurrentProcessInstance's enumeration + ID-Process match end to end.
    void NativeWindowsProcessMetricResolvesCurrentProcess()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_windows_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Windows metric sources should succeed on Windows");

        hsm_sensor_t* sensor = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_PROCESS_CPU, nullptr, &sensor) == HSM_RESULT_OK,
            "add Process CPU default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(
            WaitForSentCountAtLeast(collector.value, 1, 30000),
            "the PID-resolved Process counter should drive a live post");

        const char* json = nullptr;
        Require(hsm_collector_get_sent_json(collector.value, 0, &json) == HSM_RESULT_OK, "sent payload lookup failed");
        Contains(std::string(json), "\"Type\":5"); // DoubleBar

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(sensor);
    }

    // #1414: the Linux factory is not available on Windows and must say so rather than silently
    // installing nothing (the symmetric counterpart of the Linux-side assertion below).
    void NativeLinuxMetricSourcesRejectedOffLinux()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_linux_metric_sources(collector.value) == HSM_RESULT_INVALID_STATE,
            "installing Linux metric sources off Linux must return INVALID_STATE");
    }

    // #1189 follow-up guard against registered-but-empty host sensors. The "Windows OS info" sensors
    // were registered (so registration conformance stayed green) yet never produced values, because
    // the periodic value path is double-only while they are TimeSpan/Version. They are now driven by
    // the WindowsInfoSampler that AddAllComputerSensors starts. Assert they actually emit — if a
    // future change leaves a host sensor registered without a reader, this fails loudly instead of
    // silently shipping an empty sensor. Deterministic: polls for the values rather than fixed-sleep.
    void NativeWindowsInfoSensorsEmitValues()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_add_all_computer_sensors(collector.value) == HSM_RESULT_OK,
            "add all computer sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(30000);
        bool found = false;
        while (!found && std::chrono::steady_clock::now() < deadline)
        {
            std::string all;
            const size_t count = hsm_collector_sent_count(collector.value);
            for (size_t i = 0; i < count; ++i)
            {
                const char* json = nullptr;
                if (hsm_collector_get_sent_json(collector.value, i, &json) == HSM_RESULT_OK && json != nullptr)
                    all += json;
            }
            found = all.find("Last restart") != std::string::npos &&
                    all.find("Install date") != std::string::npos &&
                    all.find("Version & patch") != std::string::npos;
            if (!found)
                std::this_thread::sleep_for(std::chrono::milliseconds(50));
        }

        Require(found,
                "Windows OS-info sensors (Last restart/Install date/Version & patch) must emit values, "
                "not register empty");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // Live service-status sampler (wrapper-parity gap #2): an always-running service posts Running (4)
    // to ".module/Service status". RpcSs (Remote Procedure Call) is a critical service that is always
    // running on any Windows host, including CI runners.
    void NativeServiceStatusSensorEmitsRunningForCriticalService()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_enable_service_status_monitoring(collector.value, "RpcSs", 50) == HSM_RESULT_OK,
            "enable service status failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(10000);
        bool found = false;
        while (!found && std::chrono::steady_clock::now() < deadline)
        {
            const size_t count = hsm_collector_sent_count(collector.value);
            for (size_t i = 0; i < count && !found; ++i)
            {
                const char* json = nullptr;
                if (hsm_collector_get_sent_json(collector.value, i, &json) == HSM_RESULT_OK && json != nullptr)
                {
                    const std::string payload(json);
                    if (payload.find("Service status") != std::string::npos && payload.find("\"Value\":4") != std::string::npos)
                        found = true;
                }
            }
            if (!found)
                std::this_thread::sleep_for(std::chrono::milliseconds(25));
        }

        Require(found, "service status sensor must post Running (4) for the always-running RpcSs service");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // A missing service posts -1 with Error and the "Service not found!" comment (managed parity).
    void NativeServiceStatusSensorReportsMissingService()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_enable_service_status_monitoring(collector.value, "HsmNoSuchService_ZZZ", 50) == HSM_RESULT_OK,
            "enable service status failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(10000);
        bool found = false;
        while (!found && std::chrono::steady_clock::now() < deadline)
        {
            const size_t count = hsm_collector_sent_count(collector.value);
            for (size_t i = 0; i < count && !found; ++i)
            {
                const char* json = nullptr;
                if (hsm_collector_get_sent_json(collector.value, i, &json) == HSM_RESULT_OK && json != nullptr)
                {
                    const std::string payload(json);
                    if (payload.find("Service not found!") != std::string::npos)
                        found = true;
                }
            }
            if (!found)
                std::this_thread::sleep_for(std::chrono::milliseconds(25));
        }

        Require(found, "missing service must post -1 with the \"Service not found!\" comment");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }
#endif

#if defined(__linux__)
    // #1414 Linux smoke: the real /proc + statvfs factory drives live values for the whole Unix
    // computer set. Uses real time. Total CPU is a DoubleBar aggregating 5 s samples into a 15 s post
    // window, so the first bar lands ~one window in; free disk space is an instant Double posted at
    // its own period. The guard this test exists for is the one #1189 exposed on Windows — a sensor
    // that registers but never produces a value.
    void NativeLinuxMetricSourcesProduceLiveValue()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_linux_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Linux metric sources should succeed on Linux");

        hsm_sensor_t* cpu = nullptr;
        hsm_sensor_t* ram = nullptr;
        hsm_sensor_t* disk = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_TOTAL_CPU, nullptr, &cpu) == HSM_RESULT_OK,
            "add Total CPU default sensor failed");
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_FREE_RAM_MEMORY, nullptr, &ram) == HSM_RESULT_OK,
            "add Free RAM default sensor failed");
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_UNIX_FREE_DISK_SPACE, nullptr, &disk) == HSM_RESULT_OK,
            "add Unix free-disk-space default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // The free-disk sensor is an instant Double and posts on its first tick; the two bars need a
        // full post window. Poll generously so a slow runner does not flake.
        Require(
            WaitForSentCountAtLeast(collector.value, 3, 40000),
            "the Linux /proc factory should drive live posts for CPU, RAM and free disk space");

        bool saw_cpu_bar = false;
        bool saw_ram_bar = false;
        bool saw_disk_value = false;
        const auto count = hsm_collector_sent_count(collector.value);
        for (std::size_t i = 0; i < count; ++i)
        {
            const auto payload = SentJson(collector.value, i);
            if (payload.find("/Total CPU\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":5"); // DoubleBar
                saw_cpu_bar = true;
            }
            else if (payload.find("/Free RAM memory\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":5");
                saw_ram_bar = true;
            }
            else if (payload.find("/Free space on disk\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":2"); // Double
                saw_disk_value = true;
            }
        }

        Require(saw_cpu_bar, "Total CPU must produce a live bar from /proc/stat");
        Require(saw_ram_bar, "Free RAM memory must produce a live bar from /proc/meminfo");
        Require(saw_disk_value, "Free space on disk must produce a live value from statvfs");

        // Total CPU keeps posting every 15 s as partials of one aligned 5-min bar (#1428).
        RequireLiveTotalCpuPartialPosts(collector.value);

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(cpu);
        hsm_sensor_release(ram);
        hsm_sensor_release(disk);
    }

    // #1414 review finding: the Linux free-disk reader always reads the ROOT mount, so it must bind
    // ONLY the letter-less Unix rows. A letter-bearing Windows row ("Free space on D disk") is still
    // registerable here via add_default_sensor, and must stay registration-only rather than report
    // the root filesystem under a label naming another volume. The letter-less PREDICTION row binds
    // since #1426 (the seam now carries a TimeSpan). Driven through the factory seam, so the binding
    // decision itself is asserted.
    void NativeLinuxFreeDiskBindsOnlyTheUnixRow()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_linux_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Linux metric sources should succeed on Linux");

        double values[2] = { 0.0, 0.0 };
        int32_t recreated = 0;
        Require(
            hsm_collector_test_drive_metric_source(collector.value, "host/.computer/Disks monitoring/Free space on disk", 2, values, &recreated) == 2,
            "the letter-less Unix free-disk row must bind to statvfs and read twice");
        Require(values[0] >= 0.0 && values[0] == std::floor(values[0]), "free disk space must be whole megabytes (managed integer truncation)");

        Require(
            hsm_collector_test_drive_metric_source(collector.value, "host/.computer/Disks monitoring/Free space on D disk", 2, values, &recreated) == 0,
            "a letter-bearing Windows row must be declined, not bound to the root mount");
        Require(
            hsm_collector_test_drive_metric_source(collector.value, "host/.computer/Disks monitoring/Free space on disk prediction", 2, values, &recreated) == 2,
            "the letter-less prediction row must bind now that the seam carries a TimeSpan (#1426)");
        Require(
            values[0] == 31536000000.0 && values[1] == 31536000000.0,
            "the opening prediction reads are calibration posts, which carry the 365-day ceiling "
            "rather than zero (#1445)");
        Require(
            hsm_collector_test_drive_metric_source(collector.value, "host/.computer/Disks monitoring/Free space on D disk prediction", 2, values, &recreated) == 0,
            "a letter-bearing prediction row must be declined, not bound to the root mount");
    }

    // #1426: the Unix prediction row is no longer registration-only — with the real statvfs reader
    // behind it, the sensor posts a TimeSpan on Start (a calibration post, since the drain speed
    // needs two samples of its own 30 s loop before it can predict anything).
    void NativeLinuxDiskPredictionProducesLiveValue()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_linux_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Linux metric sources should succeed on Linux");

        hsm_sensor_t* prediction = nullptr;
        Require(
            hsm_collector_add_default_sensor(
                collector.value, HSM_DEFAULT_UNIX_FREE_DISK_SPACE_PREDICTION, nullptr, &prediction) == HSM_RESULT_OK,
            "add Unix free-disk prediction default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitForSentCountAtLeast(collector.value, 1, 5000), "the prediction sensor should post on Start");

        const std::string payload = SentJson(collector.value, 0);
        Contains(payload, "\"Type\":7"); // TimeSpan
        Contains(payload, "Free space on disk prediction");
        Contains(payload, "\"Value\":\"365.00:00:00\""); // the ceiling, not zero (#1445)
        Contains(payload, "\"Status\":0");               // OffTime while calibrating
        Contains(payload, "Calibration request (");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(prediction);
    }

    // #1414: all three process sensors bind to THIS process's /proc/self files and emit real bars —
    // CPU (stat utime+stime delta), memory (stat rss x page size) and thread count (task/ entries).
    void NativeLinuxProcessMetricsProduceLiveValue()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_install_linux_metric_sources(collector.value) == HSM_RESULT_OK,
            "installing Linux metric sources should succeed on Linux");

        hsm_sensor_t* cpu = nullptr;
        hsm_sensor_t* memory = nullptr;
        hsm_sensor_t* threads = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_PROCESS_CPU, nullptr, &cpu) == HSM_RESULT_OK,
            "add Process CPU default sensor failed");
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_PROCESS_MEMORY, nullptr, &memory) == HSM_RESULT_OK,
            "add Process memory default sensor failed");
        Require(
            hsm_collector_add_default_sensor(collector.value, HSM_DEFAULT_PROCESS_THREAD_COUNT, nullptr, &threads) == HSM_RESULT_OK,
            "add Process thread count default sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(
            WaitForSentCountAtLeast(collector.value, 3, 40000),
            "the /proc/self readers should drive live CPU, memory and thread-count posts");

        bool saw_cpu = false;
        bool saw_memory = false;
        bool saw_threads = false;
        const auto count = hsm_collector_sent_count(collector.value);
        for (std::size_t i = 0; i < count; ++i)
        {
            const auto payload = SentJson(collector.value, i);
            if (payload.find("/Process CPU\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":5"); // DoubleBar
                saw_cpu = true;
            }
            else if (payload.find("/Process memory\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":5");
                // A live process has a nonzero RSS: guard against a reader that "succeeds" with 0 MB.
                Require(payload.find("\"Max\":0,") == std::string::npos, "the live process RSS must be positive");
                saw_memory = true;
            }
            else if (payload.find("/Process thread count\"") != std::string::npos)
            {
                Contains(payload, "\"Type\":5");
                // A running collector always has at least its own threads alive.
                Require(payload.find("\"Min\":0,") == std::string::npos, "the live thread count must be positive");
                saw_threads = true;
            }
        }

        Require(saw_cpu, "Process CPU must produce a live bar from /proc/self/stat");
        Require(saw_memory, "Process memory must produce a live bar from /proc/self/stat rss");
        Require(saw_threads, "Process thread count must produce a live bar from /proc/self/task");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(cpu);
        hsm_sensor_release(memory);
        hsm_sensor_release(threads);
    }
#endif // __linux__

    // Service alive heartbeat must emit a VALUE, not sit registered-but-empty (#1198 follow-up).
    // Cross-platform: the heartbeat is OS-independent. add_all_module_sensors wires both the
    // collector-monitoring group (Service alive) and the queue-diagnostics group.
    void NativeCollectorSelfMonitoringEmits()
    {
        auto collector = CreateCollector();
        Require(
            hsm_collector_add_all_module_sensors(collector.value, "1.0.0.0") == HSM_RESULT_OK,
            "add all module sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(5000);
        bool found = false;
        while (!found && std::chrono::steady_clock::now() < deadline)
        {
            const size_t count = hsm_collector_sent_count(collector.value);
            for (size_t i = 0; i < count && !found; ++i)
            {
                const char* json = nullptr;
                if (hsm_collector_get_sent_json(collector.value, i, &json) == HSM_RESULT_OK && json != nullptr &&
                    std::string(json).find("Service alive") != std::string::npos)
                    found = true;
            }
            if (!found)
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }

        Require(found, "Service alive heartbeat must emit a value, not register empty");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // A collector whose heartbeat/dispatch period outlives the test: exactly one Service alive beat
    // per run (the one posted immediately on Start), and everything queued is delivered by the stop
    // drain. Lets the marker tests below count posts without sleeping on wall-clock ticks.
    CollectorHandle CreateMarkerCollector()
    {
        auto options = TestOptions();
        options.package_collect_period_ms = 60000;
        return CreateCollector(options);
    }

    // The heartbeat opens a collector's life with `false` — the start marker managed CollectorAlive
    // posts from its first tick — and reports `true` from every later beat. The flag lives on the
    // sensor in managed, so a Stop/Start cycle does NOT re-arm it (#1433).
    void NativeServiceAliveMarksTheFirstBeat()
    {
        auto collector = CreateMarkerCollector();

        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        auto beats = PayloadsForPath(collector.value, "/Service alive\"");
        Require(beats.size() == 1, "the first run must post exactly one Service alive beat");
        Contains(beats[0], "\"Value\":false");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");

        beats = PayloadsForPath(collector.value, "/Service alive\"");
        Require(beats.size() == 2, "the restart must post exactly one more Service alive beat");
        Contains(beats[1], "\"Value\":true");
    }

    // Package content size must report a REAL package as a non-zero reading (#1459). It used to be
    // measured in MB, and a bar renders at 2-decimal precision, so a 2 KB package was 0.002 MB ->
    // "0.00": the sensor could not report anything but zero whatever the traffic. In KB the same
    // package reads ~2.1. The bar is flushed by the graceful stop, so no wall-clock wait is needed.
    void NativePackageContentSizeReportsKilobytes()
    {
        auto collector = CreateCollector(); // package_collect_period_ms = 20

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        auto sensor = CreateIntSensor(collector.value, "contract/queue/size");
        for (int value = 0; value < 20; ++value)
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");

        // Wait for at least one package to be dispatched, which is what feeds the stats bar.
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_sent_count(collector.value) == 0 && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto sizes = PayloadsForPath(collector.value, "/Package content size\"");
        Require(!sizes.empty(), "the package-size bar must be flushed on stop");
        Require(
            sizes.back().find("\"Mean\":0,") == std::string::npos,
            ("a dispatched package must not read as zero: " + sizes.back()).c_str());
    }

    // A collector whose worker never dispatches on its own (1 h collect period) and whose send queue
    // stamps on a manual clock, with the queue-stat group registered and started. Only a file payload
    // — push-driven, its enqueue kicks the worker — makes it build a package, so the test decides the
    // package time exactly.
    CollectorHandle StartQueueWaitCollector(SensorHandle& values, SensorHandle& files)
    {
        auto options = TestOptions();
        options.package_collect_period_ms = 3600000;
        auto collector = CreateCollector(options);
        hsm_collector_test_install_manual_clock(collector.value, 1000000);

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        values = CreateIntSensor(collector.value, "contract/queue/wait");
        Require(
            hsm_collector_create_file_sensor(collector.value, "contract/queue/kick", "kick", "txt", &files.value) ==
                HSM_RESULT_OK,
            "file sensor create failed");

        return collector;
    }

    void WaitForSentCount(hsm_collector_t* collector, size_t count)
    {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_sent_count(collector) < count && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));

        Require(hsm_collector_sent_count(collector) >= count, "the package was not dispatched");
    }

    // ".module/Collector queue stats/Package process time" is the average time, in seconds, the
    // package's values waited in the send queue before the package was collected — managed
    // PackageInfo.AvrTimeInQueue (#1480). It used to be the HTTP send duration (~0 here). Values
    // enqueued at t=0 and t=3 s and packaged at t=4 s waited 4 s and 1 s: one bar sample of 2.5. The
    // file enqueued at t=4 s rides in the same package but is not averaged (the managed file queue
    // never feeds this sensor) — counting it would read (4 + 1 + 0) / 3.
    void NativePackageProcessTimeIsTheAverageQueueWait()
    {
        CollectorHandle collector; // declared first so the sensor handles are released before it
        SensorHandle values;
        SensorHandle files;
        collector = StartQueueWaitCollector(values, files);

        Require(hsm_sensor_add_int(values.value, 1, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        hsm_collector_test_advance_clock_ms(collector.value, 3000);
        Require(hsm_sensor_add_int(values.value, 2, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        hsm_collector_test_advance_clock_ms(collector.value, 1000);
        Require(hsm_sensor_add_file(files.value, "kick", HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add file failed");

        WaitForSentCount(collector.value, 3);
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto bars = PayloadsForPath(collector.value, "/Package process time\"");
        Require(!bars.empty(), "the process-time bar must be flushed on stop");
        Contains(bars.back(), "\"Min\":2.5,\"Max\":2.5,\"Mean\":2.5,");
        Contains(bars.back(), "\"Count\":1,");
    }

    // A failed send puts the values back with the stamp they FIRST entered the queue with, as managed
    // keeps QueueItem.BuildDate across a retry, so the wait the failure cost shows in the sensor. The
    // value is enqueued at t=0, the failing package is built no earlier than t=2 s, the successful one
    // at t=5 s: the one sample is 5.0 — a stamp reset on re-enqueue would read 3.0 (or 0).
    void NativePackageProcessTimeKeepsTheFirstEnqueueAcrossARetry()
    {
        CollectorHandle collector; // declared first so the sensor handles are released before it
        SensorHandle values;
        SensorHandle files;
        collector = StartQueueWaitCollector(values, files);
        hsm_collector_set_send_fail_next(collector.value, 1);

        Require(hsm_sensor_add_int(values.value, 1, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        hsm_collector_test_advance_clock_ms(collector.value, 2000);
        Require(hsm_sensor_add_file(files.value, "kick", HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add file failed");
        hsm_collector_test_advance_clock_ms(collector.value, 3000);

        // The first dispatch consumes the injected failure whenever it runs; keep kicking (files are
        // not averaged) until a package is delivered. The clock no longer moves, so that package is
        // built at t=5 s whichever kick it came from.
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_sent_count(collector.value) == 0 && std::chrono::steady_clock::now() < deadline)
        {
            Require(hsm_sensor_add_file(files.value, "kick", HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add file failed");
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        Require(hsm_collector_sent_count(collector.value) > 0, "the retried package was not delivered");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto bars = PayloadsForPath(collector.value, "/Package process time\"");
        Require(!bars.empty(), "the process-time bar must be flushed on stop");
        Contains(bars.back(), "\"Min\":5,\"Max\":5,\"Mean\":5,");
        Contains(bars.back(), "\"Count\":1,");
    }

    // A failed batch put back into a FULL queue is dropped (the #1088 backstop), and every dropped
    // value is counted in ".module/Collector queue stats/Queue overflow" — managed ReEnqueueItem reports
    // each one through ReportRequeueEviction. Native used to drop them without a trace (#1480).
    // Deterministic: the worker only dispatches on a file kick (1 h collect period); the test waits
    // until that batch is parked in the injected transport hang (so it has left the queue), fills the
    // queue to capacity, and lifts the hang into an injected failure, so all 3 retried values find the
    // queue full. The self-monitor's cycle is also 1 h, so the count reaches the bar through Stop's
    // final fold — which is part of the fix: without it, drops of the last partial cycle were lost.
    void NativeRequeueDropAtCapacityCountsAsOverflow()
    {
        CollectorHandle collector; // declared first so the sensor handles are released before it
        SensorHandle values;
        SensorHandle files;

        auto options = TestOptions();
        options.max_queue_size = 5;
        options.package_collect_period_ms = 3600000;
        collector = CreateCollector(options);

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        values = CreateIntSensor(collector.value, "contract/queue/requeue");
        Require(
            hsm_collector_create_file_sensor(collector.value, "contract/queue/kick", "kick", "txt", &files.value) ==
                HSM_RESULT_OK,
            "file sensor create failed");

        hsm_collector_set_send_hang(collector.value, true);
        hsm_collector_set_send_fail_next(collector.value, 1);

        Require(hsm_sensor_add_int(values.value, 1, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        Require(hsm_sensor_add_int(values.value, 2, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        Require(hsm_sensor_add_file(files.value, "kick", HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add file failed");

        auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_test_hung_send_count(collector.value) == 0 && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        Require(hsm_collector_test_hung_send_count(collector.value) == 1, "the batch never reached the transport");

        // The queue is empty now; fill it exactly to capacity (no eviction on this path).
        for (int value = 10; value < 15; ++value)
            Require(hsm_sensor_add_int(values.value, value, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        Require(hsm_collector_test_requeue_dropped_total(collector.value) == 0, "nothing may be dropped before the send fails");

        hsm_collector_set_send_hang(collector.value, false);

        deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_test_requeue_dropped_total(collector.value) < 3 && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        Require(hsm_collector_test_requeue_dropped_total(collector.value) == 3, "the 3 retried values must be dropped");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto overflow = PayloadsForPath(collector.value, "/Queue overflow\"");
        Require(!overflow.empty(), "the dropped retries must reach the Queue overflow bar");
        Contains(overflow.back(), "\"Min\":3,\"Max\":3,\"Mean\":3,");
        Contains(overflow.back(), "\"Count\":1,");
    }

    // A value lost AFTER Stop's final Queue overflow fold — here an eviction caused by the stop flush's
    // own enqueue of a bar into a full queue — is logged, and the next run does not report it as one of
    // its own drops (#1480 review: it used to ride into the next run's first collect cycle). The 1 h
    // collect period keeps the worker and the self-monitor out of the timeline, so the only fold is
    // Stop's and the eviction deterministically comes after it.
    void NativeLateStopDropIsLoggedAndNotInheritedByTheNextRun()
    {
        CollectorHandle collector; // declared first so the sensor handles are released before it
        SensorHandle values;
        SensorHandle bar;
        std::vector<std::string> infos;

        auto options = TestOptions();
        options.max_queue_size = 5;
        options.package_collect_period_ms = 3600000;
        collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                if (level == HSM_LOG_LEVEL_INFO)
                    static_cast<std::vector<std::string>*>(user_data)->emplace_back(message);
            },
            &infos);

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        values = CreateIntSensor(collector.value, "contract/queue/late");
        Require(
            hsm_collector_create_int_bar_sensor(collector.value, "contract/queue/late-bar", 300000, 0, &bar.value) ==
                HSM_RESULT_OK,
            "bar sensor create failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        for (int value = 0; value < 5; ++value)
            Require(hsm_sensor_add_int(values.value, value, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        Require(hsm_sensor_add_bar_int(bar.value, 7) == HSM_RESULT_OK, "add bar failed");

        // Stop folds (nothing to report yet), then flushes the non-empty bar into the full queue,
        // evicting one queued value after the fold.
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        bool logged = false;
        for (const auto& message : infos)
            logged = logged || message.find("1 value(s) dropped from the full send queue after the final Queue overflow report") !=
                                   std::string::npos;
        Require(logged, "the late drop must be logged");

        // A second run with no loss of its own: its Queue overflow bar must stay empty.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");

        Require(
            PayloadsForPath(collector.value, "/Queue overflow\"").empty(),
            "the next run must not report the previous run's late drop");
    }

    // Without the queue diagnostics group nothing folds the overflow counter, so the Stop line carries
    // the whole run's drops and must not claim a report was made (#1508): it names the run, says the
    // sensor is missing, and is logged at Error. The 1 h collect period keeps the worker out of the
    // timeline, so the evictions are exactly the two values past capacity.
    void NativeStopOverflowLogWithoutTheQueueSensorNamesTheRun()
    {
        struct Line
        {
            hsm_log_level_t level;
            std::string message;
        };

        CollectorHandle collector; // declared first so the sensor handle is released before it
        SensorHandle values;
        std::vector<Line> lines;

        auto options = TestOptions();
        options.max_queue_size = 5;
        options.package_collect_period_ms = 3600000;
        collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                static_cast<std::vector<Line>*>(user_data)->push_back(Line{ level, message });
            },
            &lines);

        values = CreateIntSensor(collector.value, "contract/queue/no-diagnostics");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        for (int value = 0; value < 7; ++value)
            Require(hsm_sensor_add_int(values.value, value, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        int run_lines = 0;
        for (const auto& line : lines)
        {
            Require(
                line.message.find("after the final Queue overflow report") == std::string::npos,
                "no Queue overflow report was made, so the line must not claim one");
            if (line.message.find("2 value(s) dropped from the full send queue during this run (Queue overflow "
                                  "sensor not registered)") != std::string::npos)
            {
                Require(line.level == HSM_LOG_LEVEL_ERROR, "the run's only drop report must be logged at Error");
                ++run_lines;
            }
        }
        Require(run_lines == 1, "the run's drops must be logged once, naming the missing sensor");
    }

    // The four queue-stat rows register the managed descriptions, composed from the collector options
    // the same way (#1480) — here the production defaults, which the conformance harness does not use.
    // The periods go through the managed ToReadableView rules (plural above 1, zero parts skipped).
    void NativeQueueStatDescriptionsMatchManaged()
    {
        auto options = TestOptions();
        options.max_queue_size = 20000;
        options.max_values_in_package = 1000;
        options.package_collect_period_ms = 3723000; // 1 h 2 min 3 s
        auto collector = CreateCollector(options);

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        std::string all;
        for (size_t index = 0; index < hsm_collector_registration_count(collector.value); ++index)
            all += RegistrationJson(collector.value, index) + "\n";

        const std::string bar = "Bar period is 5 minutes with updates every 5 seconds.";
        Contains(all, "\"Description\":\"The sensor sends the amount of data that was removed from the queue during the overflow process. " +
                          bar + "  \\nCollector max queue size = **20000**, collect period = **1 hour 2 minutes 3 seconds**.\"");
        Contains(all, "\"Description\":\"The sensor sends information about the number of values in each collected package. " + bar +
                          " Package max values count = **1000**.\"");
        Contains(all, "\"Description\":\"The sensor sends, for each sent package, the average time in seconds its values waited in the "
                      "send queue before the package was collected. " +
                          bar + " Package collect period = **1 hour 2 minutes 3 seconds**.\"");
        Contains(all, "\"Description\":\"The sensor sends information about the package body size. " + bar + "\"");
    }

    // The heartbeat follows the SENSOR's post period (15 s), not the collector's package-collect
    // period (#1437) — managed drives CollectorAlive from PostDataPeriod. The collector below
    // collects every 20 ms: before the fix that produced a beat every 20 ms (and, the other way
    // round, a collect period raised above the sensor's 1 min TTL starved the beat until the
    // server called a healthy collector dead). One second is 15x below the beat period, so the
    // immediate Start beat must still be the only one.
    void NativeServiceAliveBeatsOnItsOwnPeriod()
    {
        auto collector = CreateCollector(); // package_collect_period_ms = 20

        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        std::this_thread::sleep_for(std::chrono::milliseconds(1000));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto beats = PayloadsForPath(collector.value, "/Service alive\"");
        Require(
            beats.size() == 1,
            ("the beat must follow the sensor period, not the collect period; beats: " +
             std::to_string(beats.size()))
                .c_str());
    }

    // Registering the module group from a LIFECYCLE LISTENER must not wedge the collector. A
    // listener runs with the op lock held and is allowed to add sensors (only Start/Stop/Dispose
    // are forbidden), so arming the self-monitor loop from the capture path must not take that
    // lock — doing so self-deadlocks Start on the listener's own thread.
    void NativeSelfMonitoringGroupFromListenerDoesNotDeadlock()
    {
        auto collector = CreateCollector();

        struct ListenerState
        {
            hsm_collector_t* collector = nullptr;
            std::atomic<int> added{ 0 };
        } listener_state;
        listener_state.collector = collector.value;

        const auto listener = [](hsm_collector_status_t status, void* user_data) {
            auto* state = static_cast<ListenerState*>(user_data);
            // Both a Running and a Stopped callback register: the first runs inside Start, the
            // second inside Stop, and both held the op lock.
            if (status == HSM_COLLECTOR_STATUS_RUNNING || status == HSM_COLLECTOR_STATUS_STOPPED)
            {
                if (hsm_collector_add_all_module_sensors(state->collector, "1.0.0.0") == HSM_RESULT_OK)
                    state->added.fetch_add(1, std::memory_order_relaxed);
            }
        };

        Require(
            hsm_collector_add_lifecycle_listener(collector.value, listener, &listener_state) == HSM_RESULT_OK,
            "add lifecycle listener failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        Require(
            listener_state.added.load(std::memory_order_relaxed) >= 2,
            "the listener must have registered the group from inside Start and Stop");
    }

    // A handle published while the loop is ALREADY sleeping must beat at once, not when the
    // current deadline expires. With only the queue group armed at Start the loop sleeps out a
    // whole package-collect period, so on a host that raised that period — the very configuration
    // behind #1437 — a late heartbeat would stay silent past its 1 min TTL.
    void NativeLateHeartbeatHandleWakesTheSleepingLoop()
    {
        auto collector = CreateMarkerCollector(); // package_collect_period_ms = 60000

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Let the loop run its first tick and settle into the 60 s sleep.
        std::this_thread::sleep_for(std::chrono::milliseconds(100));

        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");

        // Far below the collect period: only a wake can deliver a beat this soon.
        std::this_thread::sleep_for(std::chrono::milliseconds(500));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        Require(
            !PayloadsForPath(collector.value, "/Service alive\"").empty(),
            "a handle published mid-sleep must beat without waiting out the collect period");
    }

    // A self-monitoring group registered AFTER Start must still beat. The self-monitor loop is
    // armed at Start, and before #1453 nothing armed it later, so a host that registered the
    // collector-monitoring group on a running collector — which the API allows — got a heartbeat
    // that never posted a value for the rest of the run, and a server that flipped its 1 min TTL
    // to Timeout on a perfectly healthy collector.
    void NativeSelfMonitoringAddedAfterStartArmsTheHeartbeat()
    {
        auto collector = CreateCollector();

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        bool beat = false;
        while (!beat && std::chrono::steady_clock::now() < deadline)
        {
            beat = !PayloadsForPath(collector.value, "/Service alive\"").empty();
            if (!beat)
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }

        Require(beat, "a group registered after Start must arm the heartbeat");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // Registering the collector-monitoring group AFTER Start is allowed, and it publishes the
    // heartbeat handle from the CALLER's thread while the self-monitor thread is already reading
    // it — the data race #1453 (caught by the TSan lane, not by a functional assertion). The queue
    // group is added first so the self-monitor thread is up and ticking on the 20 ms collect period
    // before the late registration lands; the repeated re-registration widens the window so the
    // sanitizer sees the two accesses in one run. The functional half of the assertion is that a
    // late handle still beats: the heartbeat must not stay empty because it was wired after Start.
    void NativeSelfMonitorHandlePublishedAfterStartIsSynchronized()
    {
        auto collector = CreateCollector();

        Require(
            hsm_collector_add_all_queue_diagnostic_sensors(collector.value) == HSM_RESULT_OK,
            "add queue diagnostic sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Re-registration is idempotent and hands back the group's existing handle, so every call
        // republishes it while the self-monitor loop reads it.
        for (int attempt = 0; attempt < 50; ++attempt)
        {
            Require(
                hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
                "add collector monitoring sensors failed");
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }

        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        bool beat = false;
        while (!beat && std::chrono::steady_clock::now() < deadline)
        {
            beat = !PayloadsForPath(collector.value, "/Service alive\"").empty();
            if (!beat)
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }

        Require(beat, "a heartbeat registered after Start must still beat");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // ".module/Collector version" marks BOTH ends of every run: a "Start: dd/MM/yyyy HH:mm:ss"
    // comment on Start and a "Stop: dd/MM/yyyy HH:mm:ss" comment on Stop, exactly like managed
    // ProductVersionSensor.StartAsync/StopAsync. The Start instant is the sensor's creation time and
    // is replayed unchanged by a restart; the Stop instant is the moment of the stop (#1433).
    void NativeVersionSensorMarksStartAndStop()
    {
        auto collector = CreateMarkerCollector();

        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        auto versions = PayloadsForPath(collector.value, "/Collector version\"");
        Require(versions.size() == 2, "a run must post the collector version on Start and on Stop");

        const auto start_comment = CommentFromPayload(versions[0]);
        const auto stop_comment = CommentFromPayload(versions[1]);

        Require(
            IsTimeMarkerComment(start_comment, "Start"),
            ("Start comment must be 'Start: dd/MM/yyyy HH:mm:ss', got: " + start_comment).c_str());
        Require(
            IsTimeMarkerComment(stop_comment, "Stop"),
            ("Stop comment must be 'Stop: dd/MM/yyyy HH:mm:ss', got: " + stop_comment).c_str());

        Contains(versions[0], HSM_COLLECTOR_VERSION_STRING);
        Contains(versions[1], HSM_COLLECTOR_VERSION_STRING);

        // A restart replays the pair, and the Start instant is the one stamped at registration.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");

        versions = PayloadsForPath(collector.value, "/Collector version\"");
        Require(versions.size() == 4, "a restart must post the Start/Stop pair again");
        Require(CommentFromPayload(versions[2]) == start_comment, "the restart must replay the original Start instant");
        Require(IsTimeMarkerComment(CommentFromPayload(versions[3]), "Stop"), "the second Stop comment lost its shape");
    }

    // Registering the collector-monitoring group a second time must NOT produce a second "Start:"
    // marker for the same run: the group's own comment documents re-registration as idempotent, and
    // a host that calls both AddAllModuleSensors() and AddCollectorMonitoringSensors() takes exactly
    // that path. Emission is claimed per run, so whichever of Start() and the live Add gets there
    // first wins and the other skips (#1433).
    void NativeVersionMarkerIsEmittedOncePerRun()
    {
        auto collector = CreateMarkerCollector();

        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Re-register while RUNNING — the pre-Start registration already owns this run's marker.
        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "re-adding the collector monitoring group failed");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto versions = PayloadsForPath(collector.value, "/Collector version\"");
        Require(
            versions.size() == 2,
            ("a run must post exactly one Start and one Stop marker, got " + std::to_string(versions.size())).c_str());
        Require(IsTimeMarkerComment(CommentFromPayload(versions[0]), "Start"), "first marker should be the Start marker");
        Require(IsTimeMarkerComment(CommentFromPayload(versions[1]), "Stop"), "second marker should be the Stop marker");
    }

    // The Info lines of Start that name the server the collector sends to (#2006), one per Start.
    std::vector<std::string> SendAddressLines(const std::vector<std::pair<hsm_log_level_t, std::string>>& logs)
    {
        static const std::string prefix = "The collector sends to ";
        std::vector<std::string> lines;
        for (const auto& entry : logs)
            if (entry.first == HSM_LOG_LEVEL_INFO && entry.second.compare(0, prefix.size(), prefix) == 0)
                lines.push_back(entry.second);
        return lines;
    }

    // #2006: the address line of Start carries no userinfo. A userinfo without a password stays in
    // the address MakeEndpoints builds (the host is cut at its first ':' only), so the line drops it.
    void NativeAddressWithoutUserinfo()
    {
        Require(
            hsm::http::MakeEndpoints("https://token@hsm.example.com", 4433, false).connection_address == "https://token@hsm.example.com:4433/api/sensors",
            "premise: a userinfo without a password stays in the address MakeEndpoints builds");
        Require(
            hsm::http::WithoutUserinfo("https://token@hsm.example.com:4433/api/sensors") == "https://hsm.example.com:4433/api/sensors",
            "the userinfo is dropped from the address");
        Require(
            hsm::http::WithoutUserinfo("https://a:b@c@hsm.example.com/api/sensors") == "https://hsm.example.com/api/sensors",
            "everything up to the last '@' of the authority is the userinfo");
        Require(
            hsm::http::WithoutUserinfo("https://hsm.example.com:4433/api/sensors") == "https://hsm.example.com:4433/api/sensors",
            "an address without userinfo is returned as it is");
        Require(hsm::http::WithoutUserinfo("hsm.example.com") == "hsm.example.com", "an address without a scheme is returned as it is");

        // A userinfo with a password loses the password on the way: the host MakeEndpoints builds is cut
        // at its first ':', to the user. Pinned for the line, whatever becomes of that cut later.
        const auto with_password = hsm::http::WithoutUserinfo(
            hsm::http::MakeEndpoints("https://user:password@hsm.example.com", 4433, false).connection_address);
        Require(with_password.find("password") == std::string::npos, "a password never reaches the line");
    }

#if defined(HSM_COLLECTOR_HTTP)
    // #2006: Start says which server the collector sends to and over which transport: one Info line
    // per Start, written before anything is sent. No server answers here, and the lines are read
    // back after the stops, so the address was not learned from a connection.
    std::vector<std::string> SendAddressLinesOfStarts(hsm_result_t (*install)(hsm_collector_t*), int starts, const char* server_address = "hsm.example.com")
    {
        auto options = TestOptions();
        options.server_address = server_address;
        options.port = 4433;
        options.package_collect_period_ms = 200;
        options.request_timeout_ms = 1000;

        std::vector<std::pair<hsm_log_level_t, std::string>> logs;
        auto collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                static_cast<std::vector<std::pair<hsm_log_level_t, std::string>>*>(user_data)->emplace_back(level, message);
            },
            &logs);
        Require(install(collector.value) == HSM_RESULT_OK, "the transport must install on a stopped collector");

        for (int i = 0; i < starts; ++i)
        {
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        }

        return SendAddressLines(logs);
    }

    void NativeHttpStartSaysTheServerAddress()
    {
        const auto lines = SendAddressLinesOfStarts(&hsm_collector_use_http_transport, 2);

        Require(lines.size() == 2, ("two Starts say the address twice, got " + std::to_string(lines.size())).c_str());
        for (const auto& line : lines)
            Require(
                line == "The collector sends to https://hsm.example.com:4433/api/sensors over HTTP.",
                ("the HTTP transport names the address and itself, got: " + line).c_str());
    }

    void NativeSessionStartSaysTheServerAddress()
    {
        const auto lines = SendAddressLinesOfStarts(&hsm_collector_use_session_transport, 1);

        Require(lines.size() == 1, ("one Start says the address once, got " + std::to_string(lines.size())).c_str());
        Require(
            lines[0] == "The collector sends to https://hsm.example.com:4433/api/sensors over the collector session.",
            ("the session transport names the address and itself, got: " + lines[0]).c_str());
    }

    // #2006: no credential in the line. A server address of the form https://token@host keeps its
    // userinfo in the address the requests use, and the line drops it.
    void NativeHttpStartLineCarriesNoUserinfo()
    {
        const auto lines = SendAddressLinesOfStarts(&hsm_collector_use_http_transport, 1, "https://token@hsm.example.com");

        Require(lines.size() == 1, ("one Start says the address once, got " + std::to_string(lines.size())).c_str());
        Require(
            lines[0] == "The collector sends to https://hsm.example.com:4433/api/sensors over HTTP.",
            ("the userinfo is not in the line, got: " + lines[0]).c_str());
    }
#endif

    // A group added for the FIRST time on an already-running collector still marks that run — the
    // managed dynamic-add path starts the sensor immediately, so its Start value must not wait for
    // the next restart.
    void NativeVersionMarkerAddedWhileRunningMarksThatRun()
    {
        auto collector = CreateMarkerCollector();

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(
            hsm_collector_add_collector_monitoring_sensors(collector.value) == HSM_RESULT_OK,
            "add collector monitoring sensors failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto versions = PayloadsForPath(collector.value, "/Collector version\"");
        Require(
            versions.size() == 2,
            ("a live add must mark the running run once, got " + std::to_string(versions.size())).c_str());
        Require(IsTimeMarkerComment(CommentFromPayload(versions[0]), "Start"), "live add should post the Start marker");
        Require(IsTimeMarkerComment(CommentFromPayload(versions[1]), "Stop"), "the stop should post the Stop marker");
    }

    void NativeSchedulerOnErrorIsolatesThrowingCallback()
    {
        auto collector = CreateCollector();
        // A function sensor whose callback throws must not kill the scheduler loop; a second
        // healthy function sensor must keep posting (onError contract, issue #1095 §13).
        hsm_sensor_t* boom = nullptr;
        hsm_sensor_t* ok = nullptr;
        Require(
            hsm_collector_create_function_int_sensor(
                collector.value, "sched/boom", 20, [](void*) -> int32_t { throw std::runtime_error("boom"); }, nullptr,
                &boom) == HSM_RESULT_OK,
            "create throwing sensor failed");
        Require(
            hsm_collector_create_function_int_sensor(
                collector.value, "sched/ok", 20, [](void*) -> int32_t { return 1; }, nullptr, &ok) == HSM_RESULT_OK,
            "create healthy sensor failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(
            WaitForSentCountAtLeast(collector.value, 3, 3000),
            "healthy sensor must keep posting despite a throwing callback on every tick");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        hsm_sensor_release(boom);
        hsm_sensor_release(ok);
    }

    void NativeLoggerDeduplicatesRepeatedErrorsWithinWindow()
    {
        std::vector<std::string> logs;
        auto options = TestOptions();
        options.exception_deduplicator_window_ms = 3600000; // 1 h: nothing expires during the test
        auto collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t, const char* message, void* ud) {
                static_cast<std::vector<std::string>*>(ud)->emplace_back(message);
            },
            &logs);

        for (int i = 0; i < 5; ++i)
            hsm_collector_test_log_error(collector.value, "disk full");

        Require(logs.size() == 1, "repeated errors within the window must collapse to a single log line");
        Require(logs[0] == "disk full", "the first occurrence is logged verbatim");
    }

    void NativeLoggerZeroWindowLogsEveryError()
    {
        std::vector<std::string> logs;
        auto options = TestOptions();
        options.exception_deduplicator_window_ms = 0; // log immediately, no dedup (managed zero-window contract)
        auto collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t, const char* message, void* ud) {
                static_cast<std::vector<std::string>*>(ud)->emplace_back(message);
            },
            &logs);

        for (int i = 0; i < 3; ++i)
            hsm_collector_test_log_error(collector.value, "blip");

        Require(logs.size() == 3, "a zero window logs every error immediately with no deduplication");
    }

    void NativeLoggingEmitsLifecycleEvents()
    {
        std::vector<std::pair<hsm_log_level_t, std::string>> logs;
        auto collector = CreateCollector();
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                static_cast<std::vector<std::pair<hsm_log_level_t, std::string>>*>(user_data)->emplace_back(level, message);
            },
            &logs);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        const auto has_info = [&](const std::string& needle) {
            for (const auto& entry : logs)
                if (entry.first == HSM_LOG_LEVEL_INFO && entry.second.find(needle) != std::string::npos)
                    return true;
            return false;
        };
        // The line carries the collector's version, as the managed collector's does (#2006).
        const std::string versioned = std::string("DataCollector (v. ") + HSM_COLLECTOR_VERSION_STRING + ") -> ";
        Require(has_info(versioned + "Starting"), "Start should log the Starting lifecycle transition at Info, with the collector's version");
        Require(has_info(versioned + "Running"), "Start should log the Running lifecycle transition at Info, with the collector's version");
        Require(has_info(versioned + "Stopping"), "Stop should log the Stopping lifecycle transition at Info, with the collector's version");
        Require(has_info(versioned + "Stopped"), "Stop should log the Stopped lifecycle transition at Info, with the collector's version");
    }

    // #2006: the address line of Start comes from the installed transport. The recording sender
    // of this build has none, so a Start here says nothing about a server.
    void NativeStartSaysNoAddressWithoutATransport()
    {
        std::vector<std::pair<hsm_log_level_t, std::string>> logs;
        auto collector = CreateCollector();
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                static_cast<std::vector<std::pair<hsm_log_level_t, std::string>>*>(user_data)->emplace_back(level, message);
            },
            &logs);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        Require(SendAddressLines(logs).empty(), "a collector without a transport has no server address to say at Start");
    }

    void NativeFileLoggerWritesToDatedFile()
    {
        const std::filesystem::path dir = std::filesystem::temp_directory_path() / "hsm_filelog_smoke";
        std::filesystem::remove_all(dir);

        {
            auto collector = CreateCollector();
            Require(
                hsm_collector_enable_file_logging(collector.value, dir.string().c_str(), HSM_LOG_LEVEL_INFO) == HSM_RESULT_OK,
                "enable file logging failed");
            hsm_collector_test_log_error(collector.value, "file-logger-smoke-line");
            // The collector is destroyed here: the file logger drains its queue and joins, so the file
            // is fully written by the time we read it below (no sleep needed).
        }

        std::string content;
        bool found = false;
        for (const auto& entry : std::filesystem::directory_iterator(dir))
        {
            const std::string name = entry.path().filename().string();
            if (name.rfind("DataCollector_", 0) == 0 && name.find("_error_") == std::string::npos)
            {
                std::ifstream in(entry.path());
                std::stringstream ss;
                ss << in.rdbuf();
                content = ss.str();
                found = true;
                break;
            }
        }
        std::filesystem::remove_all(dir);

        Require(found, "a DataCollector_<date>.txt file should have been written");
        Require(content.find("file-logger-smoke-line") != std::string::npos, "the logged message is not in the file");
        Require(content.find("ERROR") != std::string::npos, "the level tag is missing from the file line");
    }

    void NativeLifecycleListenerCanRegisterAnotherListener()
    {
        auto collector = CreateCollector();
        // A listener that registers another listener from within its callback must not deadlock
        // on the lifecycle lock, nor corrupt the listener vector mid-iteration (snapshot-then-invoke).
        hsm_collector_add_lifecycle_listener(
            collector.value,
            [](hsm_collector_status_t, void* ud) {
                hsm_collector_add_lifecycle_listener(
                    static_cast<hsm_collector_t*>(ud), [](hsm_collector_status_t, void*) {}, nullptr);
            },
            collector.value);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start must not deadlock when a listener adds a listener");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop must not deadlock when a listener adds a listener");
    }

    // --- #1096 real-wire serialization (§15): byte-identical to net8 System.Text.Json. ---

    void NativeWireIsoFromUnixMsMatchesNet()
    {
        Require(std::string(hsm_collector_test_iso_from_unix_ms(0)) == "1970-01-01T00:00:00Z", "epoch ISO");
        Require(std::string(hsm_collector_test_iso_from_unix_ms(1000)) == "1970-01-01T00:00:01Z", "whole-second ISO drops the fraction");
        Require(std::string(hsm_collector_test_iso_from_unix_ms(1500)) == "1970-01-01T00:00:01.5Z", "500ms trims to .5");
        Require(std::string(hsm_collector_test_iso_from_unix_ms(123)) == "1970-01-01T00:00:00.123Z", "123ms keeps three digits");
        Require(std::string(hsm_collector_test_iso_from_unix_ms(50)) == "1970-01-01T00:00:00.05Z", "50ms trims to .05");

        // Pre-epoch (negative) input via the manual-clock seam: floored division must keep millis in
        // [0,999] and floor the second, not truncate toward zero. -500ms == 1969-12-31T23:59:59.5Z.
        Require(std::string(hsm_collector_test_iso_from_unix_ms(-500)) == "1969-12-31T23:59:59.5Z", "negative ms floors correctly");
        Require(std::string(hsm_collector_test_iso_from_unix_ms(-1000)) == "1969-12-31T23:59:59Z", "negative whole second");
    }

    void NativeWireValueJsonMatchesNetByteLayout()
    {
        // Matches the observed net8 byte layout: Type, Value, Comment, Time, Status, Key, Path;
        // Comment null emitted as `null`; Key always null; Time ISO-8601 Z.
        Require(
            std::string(hsm_collector_test_wire_value_json(
                1, "42", "", 1 /*comment null*/, 1 /*Ok*/, 0, "p/int")) == "{\"Type\":1,\"Value\":42,\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/int\"}",
            "int wire value layout");

        Require(
            std::string(hsm_collector_test_wire_value_json(
                3, "\"hi\"", "note", 0 /*comment present*/, 2 /*Warning*/, 1500, "p/s")) == "{\"Type\":3,\"Value\":\"hi\",\"Comment\":\"note\",\"Time\":\"1970-01-01T00:00:01.5Z\",\"Status\":2,\"Key\":null,\"Path\":\"p/s\"}",
            "string wire value layout with comment + fractional time");

        // bool (Type 0) and double (Type 2) — the most drift-prone value DTOs, cross-locked by
        // WireFormatGoldenLockTests.Double_bool_and_doublebar_dtos_match_the_native_golden_bytes.
        Require(
            std::string(hsm_collector_test_wire_value_json(
                0, "true", "", 1, 1, 0, "p/b")) == "{\"Type\":0,\"Value\":true,\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/b\"}",
            "bool wire value layout");
        Require(
            std::string(hsm_collector_test_wire_value_json(
                2, "0.1", "", 1, 1, 0, "p/d")) == "{\"Type\":2,\"Value\":0.1,\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/d\"}",
            "double wire value layout");

        // String escaping must equal System.Text.Json's default encoder byte-for-byte: < > & ' + "
        // and non-ASCII as \uXXXX (uppercase), \\ for backslash, \t for tab — the quote is ",
        // NOT \". The tricky string sits in Comment (which BuildWireValueJson escapes via EscapeJson,
        // the same function used on string Values). Mirrors WireFormatGoldenLockTests escaping case.
        // Input bytes: a < b > c & d ' e + f " g \ h U+00E9(C3 A9) U+2603(E2 98 83) <tab> j
        Require(
            std::string(hsm_collector_test_wire_value_json(
                3, "\"hi\"", "a<b>c&d'e+f\"g\\h\xC3\xA9\xE2\x98\x83\tj", 0, 1, 0, "p/esc")) ==
                "{\"Type\":3,\"Value\":\"hi\",\"Comment\":\"a\\u003Cb\\u003Ec\\u0026d\\u0027e\\u002Bf\\u0022g\\\\h\\u00E9\\u2603\\tj\","
                "\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/esc\"}",
            "string escaping matches the System.Text.Json default encoder");
    }

    void NativeWireBarJsonMatchesNetByteLayout()
    {
        // int bar: min1 max5 sum15 count5 -> mean nearbyint(3); open epoch, close +2s.
        // Samples 1..5 have M2 = 10 -> population StdDev sqrt(2) = 1.414.. -> 1.41 (int bars round
        // StdDev to a fixed 2 digits). Cross-locked by WireFormatGoldenLockTests (#1509): these bytes
        // are the server DTO's; the managed collector's bar is the same minus "StdDev" (#1529).
        Require(
            std::string(hsm_collector_test_wire_bar_json(
                1, 1, 5, 15, 1, 5, 5, 2, 10, 0, 0, 2000, 0, "p/ib")) == "{\"Type\":4,\"StdDev\":1.41,\"Min\":1,\"Max\":5,\"Mean\":3,\"FirstValue\":1,\"LastValue\":5,\"Percentiles\":null,"
                                                                        "\"OpenTime\":\"1970-01-01T00:00:00Z\",\"CloseTime\":\"1970-01-01T00:00:02Z\",\"Count\":5,"
                                                                        "\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/ib\"}",
            "int bar wire layout");

        // int-bar Mean rounding must match C# `(int)Math.Round(_totalSum / Count)`
        // (MonitoringBar.cs:128), which is round-HALF-TO-EVEN. nearbyint in the default FE mode is
        // also half-to-even, so 2.5 -> 2 and 3.5 -> 4 on BOTH sides. (Round-away-from-zero would
        // give 3 and 4 and break parity.) Pins the half-way cases the all-integer case can't.
        Require(
            std::string(hsm_collector_test_wire_bar_json(1, 2, 3, 5, 2, 3, 2, 2, 0.5, 0, 0, 2000, 0, "p/ib")).find("\"Mean\":2,") != std::string::npos,
            "int bar mean 2.5 rounds half-to-even -> 2");
        Require(
            std::string(hsm_collector_test_wire_bar_json(1, 3, 4, 7, 3, 4, 2, 2, 0.5, 0, 0, 2000, 0, "p/ib")).find("\"Mean\":4,") != std::string::npos,
            "int bar mean 3.5 rounds half-to-even -> 4");

        // double bar (Type 5): sum13/count4 -> mean 3.25; min/max/first/last carry one decimal.
        // M2 = 9 over 4 samples -> StdDev sqrt(2.25) = 1.5.
        // Cross-locked by WireFormatGoldenLockTests double-bar case.
        Require(
            std::string(hsm_collector_test_wire_bar_json(
                0, 1.5, 5.5, 13.0, 1.5, 5.5, 4, 2, 9, 0, 0, 2000, 0, "p/db")) == "{\"Type\":5,\"StdDev\":1.5,\"Min\":1.5,\"Max\":5.5,\"Mean\":3.25,\"FirstValue\":1.5,\"LastValue\":5.5,\"Percentiles\":null,"
                                                                                 "\"OpenTime\":\"1970-01-01T00:00:00Z\",\"CloseTime\":\"1970-01-01T00:00:02Z\",\"Count\":4,"
                                                                                 "\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/db\"}",
            "double bar wire layout");

        // An unknown StdDev (a bar fed with pre-aggregated partials) goes on the wire as null,
        // like the C# DTO's double? -- never as 0 (#1509).
        Require(
            std::string(hsm_collector_test_wire_bar_json(1, 1, 5, 15, 1, 5, 5, 2, 0, 1, 0, 2000, 0, "p/ib")).find("{\"Type\":4,\"StdDev\":null,\"Min\":1,") != std::string::npos,
            "unknown StdDev is null on the wire");
        // A single-sample bar has StdDev 0.
        Require(
            std::string(hsm_collector_test_wire_bar_json(0, 2.5, 2.5, 2.5, 2.5, 2.5, 1, 2, 0, 0, 0, 2000, 0, "p/db")).find("\"StdDev\":0,") != std::string::npos,
            "single-sample StdDev is 0");

        // An M2 that overflowed (samples around 1e200) is unknown, not a non-finite number, and the
        // rest of the bar still serializes; a Mean whose sum overflowed goes out as the quoted named
        // literal the managed serializer writes (AllowNamedFloatingPointLiterals), never a throw.
        const std::string overflowed(hsm_collector_test_wire_bar_json(
            0, 1e200, 2e200, 3e200, 1e200, 2e200, 2, 2, std::numeric_limits<double>::infinity(), 0, 0, 2000, 0, "p/db"));
        Require(overflowed.find("{\"Type\":5,\"StdDev\":null,\"Min\":1E+200,\"Max\":2E+200,\"Mean\":1.5E+200,") == 0,
                ("overflowed StdDev is null and the bar still posts: " + overflowed).c_str());
        const std::string sum_overflow(hsm_collector_test_wire_bar_json(
            0, 1.7e308, 1.7e308, std::numeric_limits<double>::infinity(), 1.7e308, 1.7e308, 2, 2, 0, 0, 0, 2000, 0, "p/db"));
        Require(sum_overflow.find("\"Max\":1.7E+308,\"Mean\":\"Infinity\",") != std::string::npos,
                ("overflowed Mean is the quoted named literal: " + sum_overflow).c_str());
    }

    void NativeDoubleFormatHandlesNonFinite()
    {
        // Never throws (the exponent parse used to: std::stoi on "nf"), and matches .NET's invariant
        // "R" text for non-finite values.
        Require(hsm::collector::DoubleToInvariantString(std::numeric_limits<double>::quiet_NaN()) == "NaN", "NaN text");
        Require(hsm::collector::DoubleToInvariantString(std::numeric_limits<double>::infinity()) == "Infinity", "+inf text");
        Require(hsm::collector::DoubleToInvariantString(-std::numeric_limits<double>::infinity()) == "-Infinity", "-inf text");
        Require(hsm::collector::DoubleToInvariantString(1.7976931348623157e308) == "1.7976931348623157E+308", "DBL_MAX text");
    }

    // .NET 8 double.ToString("R") (= System.Text.Json) layout around both notation switches (#1528):
    // fixed for decimal exponents -4..16, scientific outside. Expected strings observed on .NET 8.
    void NativeDoubleFormatMatchesNetCoreLayout()
    {
        const std::pair<double, const char*> cases[] = {
            { 1e14, "100000000000000" },
            { 1e15, "1000000000000000" },
            { 1.5e15, "1500000000000000" },
            { 1234567890123456.8, "1234567890123456.8" },
            { 12345678901234568.0, "12345678901234568" },
            { 1e16, "10000000000000000" },
            { 9.999999999999998e16, "99999999999999980" },
            { 1e17, "1E+17" },
            { 123456789012345680.0, "1.2345678901234568E+17" },
            { -1e16, "-10000000000000000" },
            { 0.0001, "0.0001" },
            { 0.00012345678901234567, "0.00012345678901234567" },
            { 0.00001, "1E-05" },
            { 5e-324, "5E-324" },
            { 0.30000000000000004, "0.30000000000000004" },
        };
        for (const auto& entry : cases)
        {
            const std::string text = hsm::collector::DoubleToInvariantString(entry.first);
            Require(text == entry.second, ("expected " + std::string(entry.second) + ", got " + text).c_str());
        }
    }

    void NativeWireFileJsonMatchesNetByteLayout()
    {
        // "hi" serializes as the byte array [104,105]; Extension/Name precede Value.
        Require(
            std::string(hsm_collector_test_wire_file_json("txt", "n", "hi", "", 1, 1, 0, "p/f")) == "{\"Type\":6,\"Extension\":\"txt\",\"Name\":\"n\",\"Value\":[104,105],\"Comment\":null,"
                                                                                                    "\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/f\"}",
            "file wire layout (List<byte> numeric array)");
    }

#if defined(HSM_COLLECTOR_HTTP)
    void NativeHttpTransportPostsToCaptureServer()
    {
        hsm::test::HttpCaptureServer server(200);
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string url = "http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/list";
        const std::string body = "[{\"Type\":1,\"Value\":42,\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/int\"}]";

        const auto response = transport.Post(
            url,
            body,
            { hsm::http::HttpHeader{ "Key", "test-key" },
              hsm::http::HttpHeader{ "ClientName", "test-client" },
              hsm::http::HttpHeader{ "Content-Type", "application/json" } });

        Require(response.transport_ok, ("transport must reach the local capture server: " + response.error).c_str());
        Require(response.IsSuccess(), "expected a 2xx from the capture server");

        for (int i = 0; i < 200 && !server.Request().received.load(std::memory_order_acquire); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));

        const auto& request = server.Request();
        Require(request.received.load(std::memory_order_acquire), "the capture server must have received the request");
        Require(request.method == "POST", "method must be POST");
        Require(request.path == "/api/sensors/list", "path must be the list endpoint");
        Contains(request.headers, "Key: test-key");
        Contains(request.headers, "ClientName: test-client");
        Require(request.body == body, "captured body must be the exact wire bytes sent");
    }

    // #1653: the kept handle is retired once it is older than the connection lifetime, so the
    // next request opens a new connection and resolves the server name again. A lifetime of two
    // seconds stands in for the real five minutes: long next to two loopback requests even on a
    // slow or instrumented lane, so the first half of the test cannot outlive it by accident.
    void NativeHttpTransportRetiresConnectionAfterItsLifetime()
    {
        hsm::test::HttpKeepAliveServer server;
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false, std::chrono::milliseconds(2000));

        const std::string url = "http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/list";
        const std::vector<hsm::http::HttpHeader> headers{ hsm::http::HttpHeader{ "Content-Type", "application/json" } };

        Require(transport.Post(url, "[1]", headers).IsSuccess(), "the first POST must succeed");
        Require(transport.Post(url, "[2]", headers).IsSuccess(), "the second POST must succeed");
        Require(server.Connections() == 1, "within its lifetime the handle and its connection are reused");

        std::this_thread::sleep_for(std::chrono::milliseconds(2500)); // past the lifetime

        Require(transport.Post(url, "[3]", headers).IsSuccess(), "the POST after the lifetime must succeed");
        Require(server.Connections() == 2, "a handle past its lifetime must be retired: the next request opens a new connection");
        Require(server.Requests().size() == 3, "all three requests must have reached the server");
    }

    // #1653: sequential requests through one transport ride ONE kept connection. Before the fix
    // every request used a fresh easy handle, i.e. a fresh TCP (and, in production, TLS) handshake
    // per send. The trailing GET also proves the pooled handle is reset between requests: without
    // the reset it would repeat the previous POST.
    void NativeHttpTransportReusesConnection()
    {
        hsm::test::HttpKeepAliveServer server;
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string base = "http://127.0.0.1:" + std::to_string(server.Port());
        const std::vector<hsm::http::HttpHeader> headers{ hsm::http::HttpHeader{ "Content-Type", "application/json" } };

        for (int i = 0; i < 5; ++i)
        {
            const auto response = transport.Post(base + "/api/sensors/list", "[" + std::to_string(i) + "]", headers);
            Require(response.IsSuccess(), ("kept-connection POST must succeed: " + response.error).c_str());
        }

        const auto probe = transport.Get(base + "/api/sensors/testConnection", {});
        Require(probe.IsSuccess(), ("GET on the reused handle must succeed: " + probe.error).c_str());

        const auto requests = server.Requests();
        Require(requests.size() == 6, "the server must have seen all six requests");
        for (size_t i = 0; i < 5; ++i)
            Require(requests[i].body == "[" + std::to_string(i) + "]", "each POST must carry its own body");
        Require(requests[5].path == "/api/sensors/testConnection", "the last request must be the GET");
        Require(requests[5].body.empty(), "the GET must not repeat the previous POST body");
        Require(server.Connections() == 1, "sequential requests must reuse one connection");
    }

    // Bounded wait for the keep-alive server to have closed every connection it accepted.
    bool WaitForNoOpenConnections(const hsm::test::HttpKeepAliveServer& server)
    {
        for (int i = 0; i < 400 && server.OpenConnections() != 0; ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        return server.OpenConnections() == 0;
    }

    // #1653: concurrent callers each get a handle of their own (an easy handle is never shared),
    // and once the burst is over the one kept handle carries sequential sends on its connection.
    void NativeHttpTransportConcurrentPostsThenReuse()
    {
        hsm::test::HttpKeepAliveServer server;
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string url = "http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/list";
        constexpr int kPostsPerThread = 20;
        std::atomic<int> failures{ 0 };

        const auto run = [&] {
            for (int i = 0; i < kPostsPerThread; ++i)
                if (!transport.Post(url, "[]", {}).IsSuccess())
                    failures.fetch_add(1);
        };
        std::thread first(run);
        std::thread second(run);
        first.join();
        second.join();

        Require(failures.load() == 0, "every concurrent POST must succeed");
        Require(server.Requests().size() == 2 * kPostsPerThread, "the server must have seen every POST");

        const int after_burst = server.Connections();
        for (int i = 0; i < 5; ++i)
            Require(transport.Post(url, "[]", {}).IsSuccess(), "a POST after the burst must succeed");
        Require(server.Connections() == after_burst, "sends after the burst must reuse the kept connection");
    }

    // #1432 + #1653: a send started while Cancel() is set never leaves the process, even though a
    // kept connection is ready to carry it, and the kept connection is still usable afterwards.
    void NativeHttpTransportCancelledSendNeverLeaves()
    {
        hsm::test::HttpKeepAliveServer server;
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string url = "http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/list";

        Require(transport.Post(url, "[1]", {}).IsSuccess(), "the first POST must succeed");

        transport.Cancel();
        Require(!transport.Post(url, "[2]", {}).transport_ok, "a POST started while cancelled must be aborted");
        transport.ResetCancel();

        const auto response = transport.Post(url, "[3]", {});
        Require(response.IsSuccess(), ("the POST after ResetCancel must succeed: " + response.error).c_str());

        // Requests on one connection are recorded in order, so [3] being recorded means [2] would
        // have been recorded before it had it been written.
        const auto requests = server.Requests();
        Require(requests.size() == 2, "the cancelled POST must not reach the server");
        Require(requests[0].body == "[1]" && requests[1].body == "[3]", "only the two live POSTs must arrive");
        Require(server.Connections() == 1, "the kept connection must survive a refused send");
    }

    // #1653: a send that fails mid-flight (here: the server hangs past the request timeout) must not
    // poison the next one. The handle is dropped and the following send connects afresh.
    void NativeHttpTransportRecoversAfterTimeout()
    {
        hsm::test::HttpKeepAliveServer server(/*drop_after_response=*/false, "/hang");
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string base = "http://127.0.0.1:" + std::to_string(server.Port());

        Require(transport.Post(base + "/api/sensors/list", "[1]", {}).IsSuccess(), "the first POST must succeed");

        const auto hung = transport.Post(base + "/hang", "[2]", {}, /*timeout_ms=*/300);
        Require(!hung.transport_ok, "a POST to a hung server must time out");

        const auto response = transport.Post(base + "/api/sensors/list", "[3]", {});
        Require(response.IsSuccess(), ("the POST after a timeout must succeed: " + response.error).c_str());
        Require(server.Connections() == 2, "the POST after a timeout must use a new connection");
    }

    // #1653: the price of keeping a connection is that the server may drop it while it is idle
    // (proxy idle timeout, server restart). The send that finds it dead must still succeed (the
    // transport reconnects) rather than surface a failure for every dropped connection.
    void NativeHttpTransportSurvivesServerDroppingKeptConnection()
    {
        hsm::test::HttpKeepAliveServer server(/*drop_after_response=*/true);
        hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);

        const std::string url = "http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/list";

        for (int i = 0; i < 3; ++i)
        {
            const auto response = transport.Post(url, "[" + std::to_string(i) + "]", {});
            Require(response.IsSuccess(), ("a POST over a dropped kept connection must reconnect: " + response.error).c_str());
            // The server has closed its side before the next send starts, so the test does not
            // depend on which of "FIN" and "next request" wins.
            Require(WaitForNoOpenConnections(server), "the server must have dropped the connection");
        }

        const auto requests = server.Requests();
        Require(requests.size() == 3, "each POST must be delivered exactly once");
        for (size_t i = 0; i < 3; ++i)
            Require(requests[i].body == "[" + std::to_string(i) + "]", "POSTs must arrive in order, none duplicated");
        Require(server.Connections() == 3, "each POST after a drop must open a new connection");
    }

    // ---- #1662: native WebSocket client (collector session step 1, ADR-0017) ----

    std::string WsUrl(const hsm::test::WebSocketTestServer& server)
    {
        return "ws://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/session";
    }

    // Bounded wait for a condition polled every 5 ms (up to 2 s).
    template <typename Condition>
    bool WaitUntil(Condition condition)
    {
        for (int i = 0; i < 400 && !condition(); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        return condition();
    }

    std::string TestEnvironment(const char* name)
    {
        std::string value;
#if defined(_MSC_VER)
        char* env = nullptr;
        size_t env_len = 0;
        if (_dupenv_s(&env, &env_len, name) == 0 && env != nullptr)
        {
            value = env;
            std::free(env);
        }
#else
        if (const char* env = std::getenv(name))
            value = env;
#endif
        return value;
    }

    // The WebSocket is libcurl's, so the connection tests need a libcurl that has one. A libcurl
    // without it is a supported configuration (a distribution build, the Conan recipe's pin): the
    // collector stays on HTTP there, and these tests skip and say so. A lane that knows its
    // libcurl has WebSocket sets HSM_REQUIRE_WEBSOCKET=1, which turns the skip into a failure so
    // the tests cannot pass by not running. The CI HTTP lane does, on both platforms.
    bool WsAvailable(const char* test)
    {
        std::string reason;
        if (hsm::http::WebSocketConnection::Supported(&reason))
            return true;
        Require(TestEnvironment("HSM_REQUIRE_WEBSOCKET") != "1", ("this lane requires a libcurl with WebSocket support: " + reason).c_str());
        std::cout << test << ": skipped (" << reason << ")" << std::endl;
        return false;
    }

    // Runs on every libcurl. Without WebSocket support an Open fails at once with the reason and
    // touches no network, which is what lets the session fall back to HTTP.
    void NativeWsReportsLibcurlSupport()
    {
        std::string reason;
        const bool supported = hsm::http::WebSocketConnection::Supported(&reason);
        std::cout << "native_ws_reports_libcurl_support: supported=" << supported << " reason='" << reason << "'" << std::endl;
        Require(supported == reason.empty(), "a reason is given exactly when WebSocket is unsupported");
        if (supported)
            return;

        hsm::test::WebSocketTestServer server;
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        const auto opened = connection.Open(WsUrl(server), {}, "", 2000);
        Require(!opened.ok && !connection.IsOpen(), "an Open without WebSocket support must fail");
        Require(opened.status_code == 0 && opened.error == reason, "the failure must carry the reason and no HTTP status");
        Require(server.HandshakeHead().empty(), "an unsupported Open must not reach the network");

        std::string error;
        std::string text;
        Require(!connection.SendText("x", 100, error), "sending without a connection must fail");
        Require(connection.Receive(text, 100, error) == hsm::http::WebSocketReceive::Error, "receiving without a connection must fail");
    }

    // The test server is the repository's only RFC 6455 code. libcurl does not verify the accept
    // digest, so nothing else would notice the fixture getting it wrong: pin it to RFC 6455 1.3.
    void NativeWsFixtureAcceptKeyMatchesRfc()
    {
        Require(hsm::test::ws_detail::AcceptKey("dGhlIHNhbXBsZSBub25jZQ==") == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=",
                "the fixture's Sec-WebSocket-Accept must match the RFC example");
    }

    // The upgrade carries the same auth headers as the HTTP Sensor API plus the subprotocol, and
    // the client learns which subprotocol the server selected.
    void NativeWsOpensWithHeadersAndSubprotocol()
    {
        if (!WsAvailable("native_ws_opens_with_headers_and_subprotocol"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.subprotocol = "hsm.sensors.v1";
        hsm::test::WebSocketTestServer server(options);

        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        const auto opened = connection.Open(
            WsUrl(server),
            { hsm::http::HttpHeader{ "Key", "test-key" }, hsm::http::HttpHeader{ "ClientName", "test-client" },
              hsm::http::HttpHeader{ "X-Empty", "" } },
            "hsm.sensors.v1",
            5000);

        Require(opened.ok, ("the upgrade must succeed: " + opened.error).c_str());
        Require(opened.status_code == 101, "the upgrade response must be 101");
        Require(opened.subprotocol == "hsm.sensors.v1", "the selected subprotocol must be reported");
        Require(connection.IsOpen(), "the connection must be open after a successful upgrade");

        const std::string head = server.HandshakeHead();
        Contains(head, "GET /api/sensors/session HTTP/1.1");
        Contains(head, "Key: test-key");
        Contains(head, "ClientName: test-client");
        Contains(head, "Sec-WebSocket-Protocol: hsm.sensors.v1");
        // A header with an empty value is still sent, as a header with no value.
        Contains(head, "X-Empty:");
    }

    // An intermediary may answer with interim responses before the 101; and the open timeout bounds
    // the open only: a connection that has been idle for longer than it took to open still works.
    void NativeWsToleratesInterimResponseAndOutlivesOpenTimeout()
    {
        if (!WsAvailable("native_ws_tolerates_interim_response_and_outlives_open_timeout"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.interim_status = 103;
        hsm::test::WebSocketTestServer server(options);

        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        const auto opened = connection.Open(WsUrl(server), {}, "", /*timeout_ms=*/1500);
        Require(opened.ok, ("an interim response before the 101 must not fail the open: " + opened.error).c_str());
        Require(opened.status_code == 101, "the reported status must be the final one");

        std::this_thread::sleep_for(std::chrono::milliseconds(2000)); // past the open timeout

        std::string error;
        std::string text;
        Require(connection.SendText("after-idle", 5000, error), ("a send after the open timeout elapsed must succeed: " + error).c_str());
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text == "echo:after-idle",
                ("a receive after the open timeout elapsed must succeed: " + error).c_str());
    }

    // The orderly close for a planned stop: with a linger the close frame reaches the server as a
    // normal closure (1000) even though a pushed message was still unread on the client.
    void NativeWsLingeringCloseReachesServer()
    {
        if (!WsAvailable("native_ws_lingering_close_reaches_server"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the connection");

        Require(server.SendText("never-read-by-the-client"), "the server must be able to push");
        connection.Close(/*linger_ms=*/2000);

        Require(!connection.IsOpen(), "Close must release the connection");
        Require(WaitUntil([&] { return server.CloseCodes().size() == 1; }), "the server must receive the close frame");
        Require(server.CloseCodes()[0] == 1000, "the close must be a normal closure");
    }

    // Text messages go both ways, small and large. 300 KB uses the 64-bit length form on the way
    // out and arrives back in many partial reads, which Receive must assemble into one message.
    void NativeWsRoundTripsTextMessages()
    {
        if (!WsAvailable("native_ws_round_trips_text_messages"))
            return;

        hsm::test::WebSocketTestServer server;
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");

        std::string error;
        std::string text;

        Require(connection.SendText("{\"id\":1,\"op\":\"list\",\"body\":[]}", 5000, error), ("send must succeed: " + error).c_str());
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text, ("a reply must arrive: " + error).c_str());
        Require(text == "echo:{\"id\":1,\"op\":\"list\",\"body\":[]}", "the reply must be the echoed message");

        std::string large(300 * 1024, 'x');
        for (size_t i = 0; i < large.size(); i += 997)
            large[i] = static_cast<char>('a' + (i / 997) % 26);
        Require(connection.SendText(large, 10000, error), ("a large send must succeed: " + error).c_str());
        Require(connection.Receive(text, 10000, error) == hsm::http::WebSocketReceive::Text, ("the large reply must arrive: " + error).c_str());
        Require(text == "echo:" + large, "the large reply must match byte for byte");

        const auto received = server.Received();
        Require(received.size() == 2 && received[1] == large, "the server must have received the large message intact");
    }

    // The point of a session: the server speaks first. An idle Receive times out without harming
    // the connection, and a pushed message is delivered by the next Receive.
    void NativeWsReceivesServerPushWhileIdle()
    {
        if (!WsAvailable("native_ws_receives_server_push_while_idle"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the connection");

        std::string error;
        std::string text;
        Require(connection.Receive(text, 100, error) == hsm::http::WebSocketReceive::Timeout, "an idle receive must time out");

        Require(server.SendText("{\"op\":\"directive\",\"body\":\"sensor-disable:network\"}"), "the server must be able to push");
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text, ("the push must arrive: " + error).c_str());
        Require(text == "{\"op\":\"directive\",\"body\":\"sensor-disable:network\"}", "the push must arrive intact");

        // A ping is answered at once, without surfacing to the caller.
        Require(server.SendPing(), "the server must be able to ping");
        Require(connection.Receive(text, 300, error) == hsm::http::WebSocketReceive::Timeout, "a ping must not surface as a message");
        Require(WaitUntil([&] { return server.Pongs() == 1; }), "the ping must be answered with a pong");

        // A ping whose bytes arrive in two pieces is still ONE ping: one pong, the whole payload.
        const std::string split_payload = "a-ping-payload-that-arrives-in-two-pieces";
        Require(server.SendPingInTwoPieces(split_payload), "the server must be able to send a ping in pieces");
        Require(connection.Receive(text, 400, error) == hsm::http::WebSocketReceive::Timeout, "a ping in pieces must not surface as a message");
        Require(WaitUntil([&] { return server.Pongs() == 2; }), "the ping in pieces must be answered");
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        Require(server.Pongs() == 2 && server.LastPong() == split_payload, "a ping in pieces gets exactly one pong with its whole payload");

        // A timeout far beyond what a clock can represent is clamped, not wrapped into the past:
        // the call waits and returns the message instead of reporting an instant timeout.
        Require(server.SendText("after-huge-timeout"), "the server must be able to push again");
        Require(connection.Receive(text, (std::numeric_limits<int64_t>::max)(), error) == hsm::http::WebSocketReceive::Text && text == "after-huge-timeout",
                "a huge timeout must be clamped, not overflow");

        Require(connection.SendText("still-alive", 5000, error), "the connection must stay usable after a timeout and a ping");
        Require(WaitUntil([&] { return server.Received().size() == 1; }), "the server must receive the message sent after the push");
    }

    // Both ways a session ends from the far side: an orderly close frame, and a dropped connection.
    void NativeWsDetectsServerCloseAndDrop()
    {
        if (!WsAvailable("native_ws_detects_server_close_and_drop"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);

        std::string error;
        std::string text;
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the first upgrade must succeed");
            Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the first connection");

            Require(server.SendClose(1001), "the server must be able to start a close");
            Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Closed, "a close frame must be reported as Closed");
            // A finished connection is released: nothing more is written to it (no second close
            // frame from Close or the destructor) and further use fails cleanly.
            Require(!connection.IsOpen(), "a closed connection must not report itself open");
            Require(!connection.SendText("late", 1000, error), "sending on a closed connection must fail");
            Require(connection.Receive(text, 100, error) == hsm::http::WebSocketReceive::Error, "receiving on a closed connection must fail");
        }
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the first connection");

        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the second connection");

        server.Drop();
        const auto result = connection.Receive(text, 5000, error);
        Require(
            result == hsm::http::WebSocketReceive::Closed || result == hsm::http::WebSocketReceive::Error,
            "a dropped connection must end the receive, not time out");
        Require(!connection.IsOpen(), "a dropped connection must be released");
        Require(server.Upgrades() == 2, "both connections must have been upgraded");
    }

    // Both ends of a session report as Closed, but the connection says which one it was: a close
    // frame carries its code and reason, a TCP close carries neither. And an Open says where it
    // connected to.
    void NativeWsTellsACloseFrameFromATcpClose()
    {
        if (!WsAvailable("native_ws_tells_a_close_frame_from_a_tcp_close"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);

        std::string error;
        std::string text;
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), {}, "", 5000);
            Require(opened.ok, "the first upgrade must succeed");
            Require(opened.peer == "127.0.0.1:" + std::to_string(server.Port()), ("the open must name the peer, got '" + opened.peer + "'").c_str());
            Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the first connection");

            Require(server.SendClose(4001, "going away for a test"), "the server must be able to start a close");
            Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Closed, "a close frame must be reported as Closed");
            const auto& closure = connection.LastClosure();
            Require(closure.close_frame, "a close frame must be reported as one");
            Require(closure.code == 4001, ("the close frame's code must be kept, got " + std::to_string(closure.code)).c_str());
            Require(closure.reason == "going away for a test", ("the close frame's reason must be kept, got '" + closure.reason + "'").c_str());
        }
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the first connection");

        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
        Require(!connection.LastClosure().close_frame, "an Open must forget how the previous connection ended");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the second connection");

        // The fixture has read everything the client sent, so its close is an orderly FIN that
        // libcurl reads as the end of the stream (CURLE_GOT_NOTHING), not a reset.
        server.Drop();
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Closed, "a TCP close must be reported as Closed");
        Require(!connection.LastClosure().close_frame, "a TCP close must not be reported as a close frame");
        Require(connection.LastClosure().code == 0 && connection.LastClosure().reason.empty(), "a TCP close carries no code and no reason");
    }

    // A refused upgrade is a failed Open that reports the server's HTTP status, and a server that
    // does not select the offered subprotocol is not a session either.
    void NativeWsRefusedUpgradeReportsStatus()
    {
        if (!WsAvailable("native_ws_refused_upgrade_reports_status"))
            return;

        {
            hsm::test::WebSocketTestServer::Options options;
            options.refuse_with_status = 404;
            hsm::test::WebSocketTestServer server(options);

            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), {}, "hsm.sensors.v1", 5000);
            Require(!opened.ok, "a refused upgrade must fail");
            Require(opened.status_code == 404, "the refusal status must be reported");
            Require(!connection.IsOpen(), "a refused upgrade must leave no open connection");
        }
        {
            hsm::test::WebSocketTestServer server; // upgrades, but selects no subprotocol
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), {}, "hsm.sensors.v1", 5000);
            Require(!opened.ok, "an upgrade without the offered subprotocol must fail");
            Require(!connection.IsOpen(), "a subprotocol mismatch must leave no open connection");
        }
        {
            // A subprotocol nobody offered means the two sides disagree on what the frames mean.
            hsm::test::WebSocketTestServer::Options options;
            options.subprotocol = "other.v2";
            hsm::test::WebSocketTestServer server(options);
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), {}, "", 5000);
            Require(!opened.ok, "an unsolicited subprotocol must fail the open");
            Contains(opened.error, "not offered");
        }
        {
            // Two selections are not a selection, whichever of them matches.
            hsm::test::WebSocketTestServer::Options options;
            options.subprotocol = "other.v2\r\nSec-WebSocket-Protocol: hsm.sensors.v1";
            hsm::test::WebSocketTestServer server(options);
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), {}, "hsm.sensors.v1", 5000);
            Require(!opened.ok && !connection.IsOpen(), "two subprotocol selections must fail the open");
            Contains(opened.error, "more than one");
        }
        {
            // A caller header must not displace the ones libcurl writes for the upgrade, and a name
            // must be a plain token.
            hsm::test::WebSocketTestServer server;
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            for (const char* name : { "Upgrade", "connection", "Sec-WebSocket-Key", "X Bad", "X;" })
            {
                const auto opened = connection.Open(WsUrl(server), { hsm::http::HttpHeader{ name, "x" } }, "", 5000);
                Require(!opened.ok, (std::string("the header name must be refused: ") + name).c_str());
            }
            Require(server.HandshakeHead().empty(), "a refused header must not reach the server");
        }
        {
            // A header value with a line break could smuggle extra header lines into the upgrade.
            hsm::test::WebSocketTestServer server;
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open(WsUrl(server), { hsm::http::HttpHeader{ "ClientName", "a\r\nX-Injected: 1" } }, "", 5000);
            Require(!opened.ok, "a header with a line break must be refused");
            Require(server.HandshakeHead().empty(), "a refused header must not reach the server");
        }
        {
            // Nothing listens on the port the first server just released: a transport failure, no status.
            int port = 0;
            {
                hsm::test::WebSocketTestServer server;
                port = server.Port();
            }
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            const auto opened = connection.Open("ws://127.0.0.1:" + std::to_string(port) + "/", {}, "", 2000);
            Require(!opened.ok, "connecting to a closed port must fail");
            Require(!opened.error.empty(), "a transport failure must carry an error");
        }
    }

    // A message split into fragments by the server is delivered as one message, and a continuation
    // with nothing to continue is a protocol error.
    void NativeWsAssemblesFragmentedMessages()
    {
        if (!WsAvailable("native_ws_assembles_fragmented_messages"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the connection");

        Require(server.SendFragmented("first-", "second"), "the server must be able to send fragments");

        std::string error;
        std::string text;
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text, ("the fragmented message must arrive: " + error).c_str());
        Require(text == "first-second", "the fragments must be assembled in order");

        // A message that arrives over several calls: the first fragment alone is not a message,
        // a ping in the middle is answered without disturbing it, and the continuation completes
        // it with nothing lost.
        Require(server.SendFragmentStart("kept-"), "the server must be able to start a fragmented message");
        Require(connection.Receive(text, 300, error) == hsm::http::WebSocketReceive::Timeout, "an unfinished message must not surface");
        Require(server.SendPing(), "the server must be able to ping between fragments");
        Require(server.SendContinuation("across-calls"), "the server must be able to finish the message");
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text, ("the message must complete on a later call: " + error).c_str());
        Require(text == "kept-across-calls", "nothing of a message assembled across calls may be lost");
        Require(WaitUntil([&] { return server.Pongs() == 1; }), "a ping between fragments must be answered");

        Require(server.SendContinuation("orphan"), "the server must be able to send a stray continuation");
        // The violation is detected by libcurl; its wording is not ours to pin.
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "a stray continuation must be a protocol error");
        Require(!error.empty() && !connection.IsOpen(), "a protocol error must carry a description and release the connection");
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the first connection");

        // The size limit is for the whole message: fragments that are each small, but whose sum
        // is over the limit, are refused from the header of the fragment that crosses it.
        hsm::http::WebSocketConnection summed(/*verify_peer=*/false);
        Require(summed.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the second connection");

        Require(server.SendFragmentStart("x"), "the server must be able to start a fragmented message");
        Require(server.SendOversizedContinuationStart(hsm::http::WebSocketConnection::kMaxMessageBytes), "the server must be able to start an oversized continuation");
        Require(summed.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "fragments that sum over the limit must be refused");
        Contains(error, "size limit");
    }

    // The two rules this client adds on top of libcurl's framing: the session is text only, and a
    // message has a size limit that is enforced from the frame header, before the payload exists.
    void NativeWsRefusesBinaryAndOversizedMessages()
    {
        if (!WsAvailable("native_ws_refuses_binary_and_oversized_messages"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);

        std::string error;
        std::string text;
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the first upgrade must succeed");
            Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the first connection");

            Require(server.SendBinary("\x01\x02\x03"), "the server must be able to send a binary message");
            Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "a binary message must be refused");
            Contains(error, "binary");
            Require(!connection.IsOpen(), "a refused message must release the connection");
        }
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the first connection");

        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the second connection");

        // The server sends only the first bytes of a frame that claims to be one byte over the
        // limit. The refusal must come from the header: there is nothing more to wait for.
        Require(server.SendOversizedFrameStart(hsm::http::WebSocketConnection::kMaxMessageBytes + 1), "the server must be able to start an oversized frame");
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "an oversized message must be refused");
        Contains(error, "size limit");
        Require(!connection.IsOpen(), "an oversized message must release the connection");
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the second connection");

        // A control frame may carry 125 bytes at most. One byte more is refused, whichever of
        // libcurl and this class notices first.
        hsm::http::WebSocketConnection pinged(/*verify_peer=*/false);
        Require(pinged.Open(WsUrl(server), {}, "", 5000).ok, "the third upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the third connection");

        Require(server.SendOversizedPing(), "the server must be able to send an oversized ping");
        Require(pinged.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "an oversized control frame must be refused");
        Require(!pinged.IsOpen() && server.Pongs() == 0, "an oversized ping must release the connection and get no pong");
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the third connection");

        // A send that does not go through releases the connection: a frame may be half-written,
        // and nothing more may follow it.
        hsm::http::WebSocketConnection cancelled(/*verify_peer=*/false);
        Require(cancelled.Open(WsUrl(server), {}, "", 5000).ok, "the fourth upgrade must succeed");

        cancelled.Cancel();
        Require(!cancelled.SendText("never-sent", 5000, error), "a cancelled send must fail");
        Contains(error, "cancelled");
        Require(!cancelled.IsOpen(), "a failed send must release the connection");
    }

    // Manual probe, not registered in CTest: point HSM_WS_LIVE_URL at a real wss:// endpoint to
    // exercise the TLS path (certificate verification on) that the plaintext fixture cannot. Prints
    // what the upgrade returned; any HTTP status proves connect + TLS + request + response parsing.
    void NativeWsLiveProbe()
    {
        const std::string url = TestEnvironment("HSM_WS_LIVE_URL");
        if (url.empty())
        {
            std::cout << "native_ws_live_probe: skipped (HSM_WS_LIVE_URL is not set)" << std::endl;
            return;
        }

        hsm::http::WebSocketConnection connection(/*verify_peer=*/true);
        const auto opened = connection.Open(url, {}, "hsm.sensors.v1", 15000);
        std::cout << "native_ws_live_probe: ok=" << opened.ok << " status=" << opened.status_code << " subprotocol='"
                  << opened.subprotocol << "' error='" << opened.error << "'" << std::endl;
        Require(opened.status_code != 0, ("the endpoint must answer the upgrade with an HTTP status: " + opened.error).c_str());
    }

    // Manual check, not registered in CTest (docs/test/NativeWsStalledPeer.md): the real Schannel case
    // of #1848 step 6, which the plaintext tests cannot drive. HSM_WS_STALL_URL names a wss:// (or
    // ws://) peer that takes each upgrade and then reads nothing (src/native/collector/tests/manual/
    // stall_peer.py). HSM_WS_STALL_RUNS runs (default 10) of each: a 16 MiB binary send with a 2 s
    // timeout; and after the buffers were filled (as many 16000-byte frames as a first connection
    // took before one timed out), a 4-byte text send with a 2 s timeout, Close(0), and Close with a
    // 1 s linger. Prints how long each took, how it ended and how many calls into libcurl it made.
    void NativeWsLiveStalledSend()
    {
        const std::string url = TestEnvironment("HSM_WS_STALL_URL");
        if (url.empty())
        {
            std::cout << "native_ws_live_stalled_send: skipped (HSM_WS_STALL_URL is not set)" << std::endl;
            return;
        }
        const std::string runs_text = TestEnvironment("HSM_WS_STALL_RUNS");
        const int runs = runs_text.empty() ? 10 : std::stoi(runs_text);
        const auto ms_since = [](std::chrono::steady_clock::time_point started) {
            return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();
        };
        const auto open = [&](hsm::http::WebSocketConnection& connection) {
            const auto opened = connection.Open(url, {}, "", 10000);
            Require(opened.ok, ("the stalled peer must take the upgrade: " + opened.error).c_str());
        };

        const std::string large(16 * 1024 * 1024, 'x');
        for (int run = 0; run < runs; ++run)
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            open(connection);
            std::string error;
            const auto started = std::chrono::steady_clock::now();
            const bool sent = connection.SendBinary(large.data(), large.size(), 2000, error);
            std::cout << "native_ws_live_stalled_send: 16MiB run " << run << ": sent=" << sent << " after " << ms_since(started) << " ms, error='"
                      << error << "', open=" << connection.IsOpen() << std::endl;
        }

        // How many 16000-byte frames fill the buffers: the first that times out says.
        const std::string piece(hsm::http::WebSocketConnection::kMaxPieceBytes, 'f');
        int fill = 0;
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            open(connection);
            std::string error;
            while (fill < 100000 && connection.SendBinary(piece.data(), piece.size(), 2000, error))
                ++fill;
            std::cout << "native_ws_live_stalled_send: " << fill << " frames of " << piece.size() << " bytes were taken before one timed out ('" << error << "')"
                      << std::endl;
        }

        const char* const ops[] = { "text4", "close0", "close-linger" };
        for (const char* op : ops)
        {
            for (int run = 0; run < runs; ++run)
            {
                hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
                int calls = 0;
                connection.SetSendTraceForTests([&calls](size_t, bool) { ++calls; });
                open(connection);
                std::string error;
                int taken = 0;
                while (taken < fill && connection.SendBinary(piece.data(), piece.size(), 2000, error))
                    ++taken;
                if (taken < fill)
                {
                    std::cout << "native_ws_live_stalled_send: " << op << " run " << run << ": the fill stopped at " << taken << " frames ('" << error << "')"
                              << std::endl;
                    continue;
                }
                calls = 0;
                const auto started = std::chrono::steady_clock::now();
                std::string result;
                if (std::string(op) == "text4")
                    result = connection.SendText("ping", 2000, error) ? "sent" : "failed: " + error;
                else if (std::string(op) == "close0")
                    connection.Close(0);
                else
                    connection.Close(1000);
                std::cout << "native_ws_live_stalled_send: " << op << " run " << run << ": " << (result.empty() ? "returned" : result) << " after "
                          << ms_since(started) << " ms, libcurl writes=" << calls << ", open=" << connection.IsOpen() << std::endl;
            }
        }
    }

    // Cancel() from another thread unblocks a Receive that is waiting: the session's stop path.
    void NativeWsCancelUnblocksReceive()
    {
        if (!WsAvailable("native_ws_cancel_unblocks_receive"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");

        std::atomic<bool> returned{ false };
        hsm::http::WebSocketReceive result = hsm::http::WebSocketReceive::Text;
        std::string error;
        std::thread receiver([&] {
            std::string text;
            result = connection.Receive(text, 30000, error);
            returned.store(true);
        });

        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        Require(!returned.load(), "the receive must still be waiting before the cancel");
        connection.Cancel();
        const bool unblocked = WaitUntil([&] { return returned.load(); });
        receiver.join();

        Require(unblocked, "the cancel must unblock the receive well within its 30 s timeout");
        Require(result == hsm::http::WebSocketReceive::Error, "a cancelled receive must report an error");
        Contains(error, "cancelled");
    }

    // ---- #1668: the collector session as the native collector's transport (ADR-0017, step 4) ----

    // Bounded wait for a condition polled every 10 ms.
    template <typename Condition>
    bool WaitUntilFor(Condition condition, int milliseconds)
    {
        for (int waited = 0; waited < milliseconds && !condition(); waited += 10)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        return condition();
    }

    // Frames the session server received that contain every one of `parts`.
    size_t SessionFrames(const hsm::test::WebSocketTestServer& server, std::initializer_list<const char*> parts)
    {
        size_t count = 0;
        for (const auto& frame : server.Received())
        {
            bool all = true;
            for (const char* part : parts)
                all = all && frame.find(part) != std::string::npos;
            count += all ? 1 : 0;
        }
        return count;
    }

    hsm_collector_options_t SessionCollectorOptions(const hsm::test::WebSocketTestServer& server)
    {
        hsm_collector_options_t options{};
        options.access_key = "session-key";
        // The same plaintext rule as the HTTP transport: an explicit http:// address plus
        // AllowPlaintextTransport; the session then uses ws://.
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "session-client";
        options.allow_plaintext_transport = true;
        options.max_values_in_package = 1000;
        options.package_collect_period_ms = 20;
        options.request_timeout_ms = 5000;
        return options;
    }

    hsm::test::WebSocketTestServer::Options SessionServerOptions()
    {
        hsm::test::WebSocketTestServer::Options options;
        options.session = true;
        return options;
    }

    // ---- #1848: what a second connection of the session needs (table sensors, step 6 PR 2) ----

    // Bytes that are not all alike, so a lost, doubled or reordered piece changes the checksum.
    std::string PatternBytes(size_t size)
    {
        std::string bytes(size, '\0');
        uint64_t state = 0x9e3779b97f4a7c15ull ^ static_cast<uint64_t>(size);
        for (auto& byte : bytes)
        {
            state = state * 6364136223846793005ull + 1442695040888963407ull;
            byte = static_cast<char>(state >> 56);
        }
        return bytes;
    }

    // A binary message arrives at the server whole and unchanged, as ONE frame, at sizes on both
    // sides of libcurl's 64 KiB send chunk and up to 16 MiB (four times the server's default
    // maxFrameBytes for table frames); a text message that answers it is received as before.
    void NativeWsSendsBinaryFramesIntact()
    {
        if (!WsAvailable("native_ws_sends_binary_frames_intact"))
            return;

        hsm::test::WebSocketTestServer server; // answers a binary message with "binary:<size>:<fnv1a64>"
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");

        const size_t sizes[] = { 0, 5, 64 * 1024 + 1, 4 * 1024 * 1024, 16 * 1024 * 1024 };
        for (size_t i = 0; i < sizeof(sizes) / sizeof(sizes[0]); ++i)
        {
            const std::string payload = PatternBytes(sizes[i]);
            const std::string expected =
                "binary:" + std::to_string(payload.size()) + ":" + hsm::test::ws_detail::Hex64(hsm::test::ws_detail::Fnv1a64(payload));
            const std::string label = std::to_string(payload.size()) + " bytes";

            std::string error;
            std::string text;
            const auto started = std::chrono::steady_clock::now();
            Require(connection.SendBinary(payload.data(), payload.size(), 60000, error), ("a binary send of " + label + " must succeed: " + error).c_str());
            const auto sent_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();
            Require(connection.Receive(text, 60000, error) == hsm::http::WebSocketReceive::Text,
                    ("the text answer after " + label + " must arrive: " + error).c_str());
            const auto answered_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();

            // The server's own count and checksum of what it read, and then the bytes themselves.
            Require(text == expected, ("the server must have read " + label + " with the same checksum, it answered '" + text + "'").c_str());
            const auto received = server.BinaryReceived();
            Require(received.size() == i + 1 && received[i] == payload, ("the server must hold the " + label + " byte for byte").c_str());
            std::cout << "native_ws_sends_binary_frames_intact: " << label << " sent in " << sent_ms << " ms, answered in " << answered_ms
                      << " ms" << std::endl;
        }
        Require(server.DataFrameFragments() == 0, "every message must have gone as one frame, never fragmented");

        std::string error;
        Require(!connection.SendBinary(nullptr, 3, 1000, error) && !error.empty(), "a null buffer with a size must be refused");
        Require(connection.IsOpen(), "a refused argument writes nothing, so the connection stays usable");

        std::string text;
        Require(connection.SendText("after-binary", 5000, error), ("a text send after the binary ones must succeed: " + error).c_str());
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text == "echo:after-binary",
                "text must still round-trip after binary messages");
    }

    // ---- #1848 step 6: what bounds a send (the owner-side bound of WebSocketConnection::SendFrame) ----
    //
    // Plaintext, like every test server here. Against a plaintext peer libcurl answers CURLE_AGAIN
    // when the socket is full, so the connection's own wait bounded a send even before #1848 step 6;
    // the wait INSIDE libcurl's Schannel send (lib/vtls/schannel.c, schannel_send) that step 6 is about
    // is not reached by these tests. What pins the property that matters there is the send trace: no
    // call into libcurl is made without a wait that found the socket writable right before it, and no
    // call passes more than one TLS record's worth. The real Schannel case is a manual check:
    // docs/test/NativeWsStalledPeer.md.

    // Bounded wait for a condition, generous enough for the sanitizer builds.
    template <typename Condition>
    bool Eventually(Condition condition)
    {
        return WaitUntilFor(condition, 30000);
    }

    struct SendTrace
    {
        struct Call
        {
            size_t bytes = 0;
            bool after_writable_wait = false;
        };
        std::mutex mutex;
        std::vector<Call> calls;

        void Install(hsm::http::WebSocketConnection& connection)
        {
            connection.SetSendTraceForTests([this](size_t bytes, bool after_wait) {
                std::lock_guard<std::mutex> guard(mutex);
                calls.push_back({ bytes, after_wait });
            });
        }

        std::vector<Call> Take()
        {
            std::lock_guard<std::mutex> guard(mutex);
            std::vector<Call> taken;
            taken.swap(calls);
            return taken;
        }

        size_t Count()
        {
            std::lock_guard<std::mutex> guard(mutex);
            return calls.size();
        }
    };

    // Every curl_ws_send of a connection comes right after a wait that found the socket writable,
    // and none passes more than kMaxPieceBytes: for frames below, at and above the piece size, a
    // 16 MiB frame, a text message, the pong written inside Receive and the close frame of a close
    // with a linger. A 16 MiB frame still arrives as ONE frame of the exact bytes. An implementation
    // that hands libcurl a call without its wait fails on `after_writable_wait`; one that passes a
    // whole large frame (or 64 KiB at once) fails on the size.
    void NativeWsEveryWriteWaitsForTheSocket()
    {
        if (!WsAvailable("native_ws_every_write_waits_for_the_socket"))
            return;

        constexpr size_t kPiece = hsm::http::WebSocketConnection::kMaxPieceBytes;
        hsm::test::WebSocketTestServer server; // answers a binary message with "binary:<size>:<fnv1a64>"
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        SendTrace trace;
        trace.Install(connection);
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");

        const auto check_calls = [&](const std::vector<SendTrace::Call>& calls, size_t at_least, const std::string& label) {
            Require(calls.size() >= at_least, (label + ": " + std::to_string(calls.size()) + " curl_ws_send calls, at least " + std::to_string(at_least) + " expected").c_str());
            for (size_t i = 0; i < calls.size(); ++i)
            {
                Require(calls[i].after_writable_wait, (label + ": curl_ws_send call " + std::to_string(i) + " came without a wait that found the socket writable").c_str());
                Require(calls[i].bytes <= kPiece, (label + ": curl_ws_send call " + std::to_string(i) + " passed " + std::to_string(calls[i].bytes) + " bytes").c_str());
            }
        };

        const size_t sizes[] = { 0, 5, kPiece, kPiece + 1, 16 * 1024 * 1024 };
        for (size_t i = 0; i < sizeof(sizes) / sizeof(sizes[0]); ++i)
        {
            const std::string payload = PatternBytes(sizes[i]);
            const std::string label = std::to_string(payload.size()) + " bytes";
            std::string error;
            std::string text;
            Require(connection.SendBinary(payload.data(), payload.size(), 60000, error), ("a binary send of " + label + " must succeed: " + error).c_str());
            check_calls(trace.Take(), (std::max)(size_t{ 1 }, (payload.size() + kPiece - 1) / kPiece), label);
            Require(connection.Receive(text, 60000, error) == hsm::http::WebSocketReceive::Text, ("the answer after " + label + ": " + error).c_str());
            const std::string expected =
                "binary:" + std::to_string(payload.size()) + ":" + hsm::test::ws_detail::Hex64(hsm::test::ws_detail::Fnv1a64(payload));
            Require(text == expected, ("the server must have read " + label + " with the same checksum, it answered '" + text + "'").c_str());
            const auto received = server.BinaryReceived();
            Require(received.size() == i + 1 && received[i] == payload, ("the server must hold the " + label + " byte for byte").c_str());
        }
        Require(server.DataFrameFragments() == 0, "every message must have gone as ONE frame, never fragmented");

        std::string error;
        std::string text;
        Require(connection.SendText("hello", 5000, error), ("a text send: " + error).c_str());
        check_calls(trace.Take(), 1, "a text message");
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text == "echo:hello", "the echo of the text");

        // The pong Receive writes for a ping goes through the same wait.
        Require(server.SendPing(), "the server's ping");
        Require(connection.SendText("after-ping", 5000, error), ("a text send: " + error).c_str());
        Require(connection.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text == "echo:after-ping", "the echo after the ping");
        Require(Eventually([&] { return server.Pongs() == 1; }), "the pong must reach the server");
        check_calls(trace.Take(), 2, "the pong and a text message");

        // The close with a linger writes its close frame through the same wait.
        connection.Close(1000);
        check_calls(trace.Take(), 1, "the close frame of a close with a linger");
        Require(Eventually([&] { return !server.CloseCodes().empty(); }) && server.CloseCodes().front() == 1000, "the close frame must reach the server");
    }

    // Opens a connection to a server that then stops reading (PauseReading after the upgrade).
    void OpenThenPause(hsm::test::WebSocketTestServer& server, hsm::http::WebSocketConnection& connection)
    {
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
        server.PauseReading(true);
    }

    hsm::test::WebSocketTestServer::Options SilentServerOptions()
    {
        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        return options;
    }

    // A peer that has stopped reading cannot make a send outlast its deadline or a cancel: a 64 MiB
    // frame (more than the loopback buffers of either OS hold) ends "send timed out", a cancel during
    // it ends it "cancelled", and text sends after the buffers are full end "send timed out". Each
    // releases the connection. None of the assertions is on a duration: a send that does not end
    // fails by the test's CTest TIMEOUT.
    void NativeWsSendToAPeerThatStopsReading()
    {
        if (!WsAvailable("native_ws_send_to_a_peer_that_stops_reading"))
            return;

        const std::string large = PatternBytes(64 * 1024 * 1024);
        {
            hsm::test::WebSocketTestServer server(SilentServerOptions());
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            OpenThenPause(server, connection);
            std::string error;
            Require(!connection.SendBinary(large.data(), large.size(), 1000, error), "a 64 MiB send to a peer that reads nothing must not succeed");
            Contains(error, "send timed out");
            Require(!connection.IsOpen(), "a send that timed out releases the connection");
        }
        {
            hsm::test::WebSocketTestServer server(SilentServerOptions());
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            SendTrace trace;
            trace.Install(connection);
            OpenThenPause(server, connection);
            std::string error;
            bool sent = true;
            std::thread sender([&] { sent = connection.SendBinary(large.data(), large.size(), 600000, error); });
            // The send is under way (two pieces handed to libcurl), and it cannot finish: the cancel
            // must end it, wherever it is.
            Require(Eventually([&] { return trace.Count() >= 2; }), "the send must have started");
            connection.Cancel();
            sender.join();
            Require(!sent, "a cancelled send must not succeed");
            Contains(error, "cancelled");
            Require(!connection.IsOpen(), "a cancelled send releases the connection");
        }
        {
            hsm::test::WebSocketTestServer server(SilentServerOptions());
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            OpenThenPause(server, connection);
            const std::string text(64 * 1024, 't');
            std::string error;
            int sends = 0;
            while (sends < 4096 && connection.SendText(text, 300, error))
                ++sends;
            Require(sends < 4096, "text sends to a peer that reads nothing must stop being taken");
            Contains(error, "send timed out");
            Require(!connection.IsOpen(), "the text send that timed out releases the connection");
        }
    }

    // Close(0) never waits and writes no close frame when the socket does not take one now; a close
    // with a linger is bounded by its linger the same way; a send on a socket that never turns
    // writable makes no call into libcurl at all and ends "send timed out". The socket's state is the
    // test seam's (SetWritableForTests), since a full buffer is not a state a test can hold: the OS
    // keeps moving bytes into the peer's buffer. With the socket writable, Close(0) does write its
    // frame (the other half of the rule).
    void NativeWsCloseWritesNothingToAFullSocket()
    {
        if (!WsAvailable("native_ws_close_writes_nothing_to_a_full_socket"))
            return;

        for (const int linger : { 0, 300 })
        {
            hsm::test::WebSocketTestServer server(SilentServerOptions());
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            SendTrace trace;
            trace.Install(connection);
            std::atomic<bool> writable{ true };
            connection.SetWritableForTests([&writable] { return writable.load(); });
            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");

            writable.store(false);
            std::string error;
            Require(!connection.SendText("x", 200, error), "a send to a socket that is never writable must not succeed");
            Contains(error, "send timed out");
            Require(trace.Count() == 0, "a send to a socket that is never writable must not call into libcurl");

            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
            connection.Close(linger);
            Require(trace.Count() == 0, ("Close(" + std::to_string(linger) + ") must not write to a socket that is not writable").c_str());
            Require(!connection.IsOpen(), "the close releases the connection");
            Require(Eventually([&] { return server.Upgrades() == 2 && !server.Connected(); }), "the server must see the connection end");
            Require(server.CloseCodes().empty(), "no close frame may have reached the server");
        }

        hsm::test::WebSocketTestServer server(SilentServerOptions());
        hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
        SendTrace trace;
        trace.Install(connection);
        connection.SetWritableForTests([] { return true; });
        Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
        connection.Close(0);
        const auto calls = trace.Take();
        Require(calls.size() == 1 && calls[0].after_writable_wait, "Close(0) on a writable socket writes its close frame once, after the check");
        Require(Eventually([&] { return !server.CloseCodes().empty(); }) && server.CloseCodes().front() == 1000, "the close frame must reach the server");
    }

    // A send's timeout bounds the whole frame, even against a peer that reads: a deadline that has
    // passed at the call writes nothing ("send timed out" with no call into libcurl; a timeout of 0
    // is such a deadline), and a deadline that passes between two pieces stops the frame there and
    // releases the connection, though the socket would take the next piece. The deadline is made to
    // pass by the test clock (SetClockForTests) at the second call into libcurl, not by waiting. A
    // wait that polled once more past its deadline would send the whole frame and fail this.
    void NativeWsSendStopsAtItsDeadline()
    {
        if (!WsAvailable("native_ws_send_stops_at_its_deadline"))
            return;

        const std::string payload = PatternBytes(1024 * 1024);
        hsm::test::WebSocketTestServer server(SilentServerOptions());
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            SendTrace trace;
            trace.Install(connection);
            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the upgrade must succeed");
            std::string error;
            Require(!connection.SendBinary(payload.data(), payload.size(), 0, error), "a send with a timeout of 0 must not succeed");
            Contains(error, "send timed out");
            Require(trace.Count() == 0, "a send whose deadline has passed must not call into libcurl");
            Require(!connection.IsOpen(), "a send that timed out releases the connection");
        }
        {
            hsm::http::WebSocketConnection connection(/*verify_peer=*/false);
            SendTrace trace;
            std::atomic<int> calls{ 0 };
            std::atomic<bool> passed{ false };
            connection.SetSendTraceForTests([&](size_t bytes, bool after_wait) {
                {
                    std::lock_guard<std::mutex> guard(trace.mutex);
                    trace.calls.push_back({ bytes, after_wait });
                }
                if (++calls == 2)
                    passed.store(true); // the deadline passes while the second piece is handed over
            });
            connection.SetClockForTests([&passed] {
                return passed.load() ? std::chrono::steady_clock::time_point::max() : std::chrono::steady_clock::now();
            });
            Require(Eventually([&] { return !server.Connected(); }), "the server must be free for the next connection");
            Require(connection.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
            std::string error;
            Require(!connection.SendBinary(payload.data(), payload.size(), 600000, error), "a frame whose deadline passed between two pieces must not be sent whole");
            Contains(error, "send timed out");
            Require(trace.Count() == 2, ("the frame must stop after the piece in flight when the deadline passed, it made " + std::to_string(trace.Count()) + " calls").c_str());
            Require(!connection.IsOpen(), "a send that timed out releases the connection");
            Require(server.BinaryReceived().empty(), "no part of the frame may count as a message");
        }
    }

    // The receive cap is the connection's own: the session keeps 8 MiB, a connection that expects
    // only small answers asks for less, and the cap is enforced from the frame header at that
    // value. What a connection receives stays text only, whatever its cap.
    void NativeWsReceiveCapIsSetPerConnection()
    {
        if (!WsAvailable("native_ws_receive_cap_is_set_per_connection"))
            return;

        {
            hsm::http::WebSocketConnection by_default(/*verify_peer=*/false);
            Require(by_default.MaxMessageBytes() == hsm::http::WebSocketConnection::kMaxMessageBytes &&
                        hsm::http::WebSocketConnection::kMaxMessageBytes == 8u * 1024u * 1024u,
                    "without an argument the cap is the session's 8 MiB");
        }

        hsm::test::WebSocketTestServer::Options options;
        options.echo = false;
        hsm::test::WebSocketTestServer server(options);
        constexpr size_t kCap = 1024 * 1024;

        std::string error;
        std::string text;
        {
            hsm::http::WebSocketConnection small(/*verify_peer=*/false, kCap);
            Require(small.MaxMessageBytes() == kCap, "the cap must be the one asked for");
            Require(small.Open(WsUrl(server), {}, "", 5000).ok, "the first upgrade must succeed");
            Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the first connection");

            // Written by a thread of the server while this one reads: 1 MiB need not fit the
            // loopback buffers of an idle reader.
            server.PushText(std::string(kCap, 'c'));
            Require(small.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text.size() == kCap,
                    ("a message of exactly the cap must be received: " + error).c_str());
            Require(server.JoinPushes(), "the server must have written the message of exactly the cap");

            Require(server.SendBinary("\x01\x02\x03"), "the server must be able to send a binary message");
            Require(small.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "a binary message from the server must still be refused");
            Contains(error, "binary");
            Require(!small.IsOpen(), "a refused message must release the connection");
        }
        Require(WaitUntil([&] { return !server.Connected(); }), "the server must have finished the first connection");

        hsm::http::WebSocketConnection small(/*verify_peer=*/false, kCap);
        Require(small.Open(WsUrl(server), {}, "", 5000).ok, "the second upgrade must succeed");
        Require(WaitUntil([&] { return server.Connected(); }), "the server must be serving the second connection");
        Require(server.SendOversizedFrameStart(kCap + 1), "the server must be able to start a frame one byte over the cap");
        Require(small.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Error, "a message one byte over the cap must be refused");
        Contains(error, "size limit");
        Require(!small.IsOpen(), "an oversized message must release the connection");
    }

    hsm::test::WebSocketTestServer::Options SessionWithSideServerOptions()
    {
        hsm::test::WebSocketTestServer::Options options;
        options.session = true;
        options.side_subprotocol = "hsm.tables.v1";
        return options;
    }

    hsm::http::SessionOptions SessionTransportOptions(const hsm::test::WebSocketTestServer& server)
    {
        hsm::http::SessionOptions options;
        options.url = WsUrl(server);
        options.verify_peer = false;
        options.headers = { hsm::http::HttpHeader{ "Key", "session-key" }, hsm::http::HttpHeader{ "ClientName", "session-client" } };
        return options;
    }

    // A second WebSocket to the session's own route opens while the session stays up: the session
    // transport gives what it needs (its URL, headers and certificate check, and the session id
    // for X-Hsm-Session), the server sees the subprotocol and the header, its hello arrives first,
    // a binary frame is answered with a text ack, and how the server closes it is reported with
    // the close code. None of it touches the session.
    void NativeWsSecondConnectionOpensBesideTheSession()
    {
        if (!WsAvailable("native_ws_second_connection_opens_beside_the_session"))
            return;

        hsm::test::WebSocketTestServer server(SessionWithSideServerOptions());
        const std::string side_hello = "{\"op\":\"hello\",\"body\":{\"maxFrameBytes\":4194304,\"heartbeatSeconds\":30}}";
        server.SetSideHello(side_hello);

        hsm::http::SessionTransport session(SessionTransportOptions(server));
        session.Start();
        Require(WaitUntilFor([&] { return session.IsUp(); }, 10000), "the session must come up");
        const auto identity = session.CurrentSession();
        Require(identity.generation == 1 && identity.session_id.size() == 32, "the session must have a generation and the hello's id");

        // Everything the second connection needs comes from the session transport.
        auto headers = session.Options().headers;
        headers.push_back(hsm::http::HttpHeader{ hsm::http::SessionTransport::kSessionIdHeader, identity.session_id });
        const auto open_side = [&](hsm::http::WebSocketConnection& side) {
            const auto opened = side.Open(session.Options().url, headers, "hsm.tables.v1", 5000);
            Require(opened.ok, ("the second connection must open: " + opened.error).c_str());
            Require(opened.status_code == 101 && opened.subprotocol == "hsm.tables.v1", "the second connection must have its subprotocol");
            std::string text;
            std::string error;
            Require(side.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text && text == side_hello,
                    ("the server's hello must be the first message of the second connection: " + error).c_str());
        };

        std::string error;
        std::string text;
        {
            hsm::http::WebSocketConnection side(session.Options().verify_peer, 1024 * 1024);
            open_side(side);

            const auto heads = server.SideUpgradeHeads();
            Require(heads.size() == 1, "the server must have seen one upgrade of the second kind");
            Contains(heads[0], "GET /api/sensors/session HTTP/1.1");
            Contains(heads[0], "Sec-WebSocket-Protocol: hsm.tables.v1");
            Contains(heads[0], "X-Hsm-Session: " + identity.session_id);
            Contains(heads[0], "Key: session-key");
            Contains(heads[0], "ClientName: session-client");

            Require(server.Connected() && server.SideConnected(), "both connections must be open at once");
            Require(session.Request("list", "[]", 5000).IsSuccess(), "the session must go on serving requests beside the second connection");

            const std::string block = PatternBytes(300 * 1024);
            Require(side.SendBinary(block.data(), block.size(), 10000, error), ("a binary frame on the second connection must go: " + error).c_str());
            Require(side.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Text, ("its text ack must arrive: " + error).c_str());
            Contains(text, "\"ack\":1");
            Contains(text, "\"bytes\":" + std::to_string(block.size()));
            Contains(text, "\"fnv1a\":\"" + hsm::test::ws_detail::Hex64(hsm::test::ws_detail::Fnv1a64(block)) + "\"");
            const auto blocks = server.SideBinaryReceived();
            Require(blocks.size() == 1 && blocks[0] == block, "the server must hold the binary frame byte for byte");

            Require(server.SideSendClose(1013, "try again later"), "the server must be able to close the second connection");
            Require(side.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Closed, "a close of the second connection must be reported as Closed");
            Require(side.LastClosure().close_frame && side.LastClosure().code == 1013, "the close must be reported with its code 1013");
            Require(side.LastClosure().reason == "try again later", "the close must keep its reason");
        }
        Require(WaitUntil([&] { return !server.SideConnected(); }), "the server must have finished the second connection");
        Require(session.IsUp() && session.CurrentSession().generation == 1, "the end of the second connection must not touch the session");

        {
            hsm::http::WebSocketConnection side(session.Options().verify_peer, 1024 * 1024);
            open_side(side);
            Require(server.SideSendClose(1000, "its session ended"), "the server must be able to close the second connection again");
            Require(side.Receive(text, 5000, error) == hsm::http::WebSocketReceive::Closed, "a normal closure must be reported as Closed");
            Require(side.LastClosure().close_frame && side.LastClosure().code == 1000, "the close must be reported with its code 1000");
            Require(side.LastClosure().reason == "its session ended", "the close must keep its reason");
        }
        Require(server.SideUpgrades() == 2 && server.Upgrades() == 1, "two second connections beside one session");

        session.Stop(1000);
        Require(session.CurrentSession().generation == 0 && session.CurrentSession().session_id.empty(), "a stopped transport has no session");
    }

    // A refused upgrade of the second connection is a failed Open that carries the server's status
    // (the table connection reacts to 404, 409 and 503 differently), and leaves nothing open.
    void NativeWsSecondConnectionRefusalReportsItsStatus()
    {
        if (!WsAvailable("native_ws_second_connection_refusal_reports_its_status"))
            return;

        hsm::test::WebSocketTestServer::Options options;
        options.side_subprotocol = "hsm.tables.v1";
        hsm::test::WebSocketTestServer server(options);

        int refused = 0;
        for (const int status : { 404, 409, 503 })
        {
            server.RefuseSideUpgradesWith(status);
            hsm::http::WebSocketConnection side(/*verify_peer=*/false, 1024 * 1024);
            const auto opened = side.Open(WsUrl(server), { hsm::http::HttpHeader{ "X-Hsm-Session", "0123456789abcdef0123456789abcdef" } }, "hsm.tables.v1", 5000);
            Require(!opened.ok && !side.IsOpen(), ("a refused upgrade must fail and leave nothing open: " + std::to_string(status)).c_str());
            Require(opened.status_code == status, ("the refusal must report its status " + std::to_string(status) + ", got " + std::to_string(opened.status_code)).c_str());
            Require(server.SideRefusedUpgrades() == ++refused, "the server must have refused the upgrade itself");
        }

        // The refusal is the second kind's only: a main connection to the same route still opens.
        hsm::http::WebSocketConnection main(/*verify_peer=*/false);
        Require(main.Open(WsUrl(server), {}, "", 5000).ok, "a main connection must open while the second kind is refused");
        server.RefuseSideUpgradesWith(0);
        hsm::http::WebSocketConnection side(/*verify_peer=*/false, 1024 * 1024);
        Require(side.Open(WsUrl(server), {}, "hsm.tables.v1", 5000).ok, "the second kind must open again once accepted, beside the main one");
        Require(WaitUntil([&] { return server.Connected() && server.SideConnected(); }), "both must be served at once");
    }

    // The whole path on a session: the upgrade says who the collector is, the registration of a
    // sensor that existed before Start arrives as a `commands` frame once the session is up, a
    // value arrives as a `list` frame in the wire format, and a graceful stop closes normally.
    void NativeSessionDeliversRegistrationsAndValues()
    {
        if (!WsAvailable("native_session_delivers_registrations_and_values"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install on a stopped collector");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/int");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        // Start does not wait for the session: the registration is retried until it is up.
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "\"Path\":\"session/int\"" }) >= 1; }, 15000),
                "the sensor registered before Start must arrive as a commands frame");

        Require(hsm_sensor_add_int(sensor.value, 42, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":42", "\"Path\":\"session/int\"" }) >= 1; }, 10000),
                "the value must arrive as a list frame");
        // The wire format of the server, as over HTTP: ISO time, not the corpus format.
        Require(SessionFrames(server, { "\"op\":\"list\"", "\"Time\":\"" }) >= 1, "a list frame must carry wire values");
        Require(SessionFrames(server, { "UnixTimeMs" }) == 0, "no frame may carry the canonical corpus format");

        const std::string head = server.HandshakeHead();
        Contains(head, "GET /api/sensors/session HTTP/1.1");
        Contains(head, "Key: session-key");
        Contains(head, "ClientName: session-client");
        Contains(head, "X-Collector-Kind: native");
        Contains(head, std::string("X-Collector-Version: ") + HSM_COLLECTOR_VERSION_STRING);
        Contains(head, "Sec-WebSocket-Protocol: hsm.sensors.v1");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
        Require(WaitUntilFor([&] { return server.CloseCodes().size() == 1; }, 5000), "a graceful stop must close the session");
        Require(server.CloseCodes()[0] == 1000, "a graceful stop must be a normal closure");
        Require(server.Upgrades() == 1, "one session must have carried everything");
    }

    // While the server refuses the upgrade nothing is delivered and nothing is lost: the values
    // wait in the queue and arrive once a session opens.
    void NativeSessionQueuesWhileRefusedAndDeliversAfterConnect()
    {
        if (!WsAvailable("native_session_queues_while_refused_and_delivers_after_connect"))
            return;

        auto server_options = SessionServerOptions();
        server_options.refuse_with_status = 503;
        hsm::test::WebSocketTestServer server(server_options);

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "Start must not wait for a session, nor fail without one");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/queued");
        for (int value = 7001; value <= 7005; ++value)
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        std::this_thread::sleep_for(std::chrono::milliseconds(300));
        Require(server.Upgrades() == 0 && server.Received().empty(), "nothing may be delivered while the upgrade is refused");

        server.RefuseUpgradesWith(0);

        for (int value = 7001; value <= 7005; ++value)
        {
            const std::string marker = "\"Value\":" + std::to_string(value);
            Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", marker.c_str() }) >= 1; }, 20000),
                    ("a value queued while there was no session must arrive after it opens: " + marker).c_str());
        }

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // A session that drops is reopened by the collector, and what is sent afterwards arrives.
    void NativeSessionReconnectsAfterADrop()
    {
        if (!WsAvailable("native_session_reconnects_after_a_drop"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/reconnect");
        Require(hsm_sensor_add_int(sensor.value, 8001, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":8001" }) >= 1; }, 15000),
                "the first value must arrive on the first session");

        server.Drop();
        Require(WaitUntilFor([&] { return server.Upgrades() == 2; }, 15000), "the collector must open a new session after a drop");

        Require(hsm_sensor_add_int(sensor.value, 8002, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":8002" }) >= 1; }, 15000),
                "a value sent after the reconnect must arrive on the new session");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // What a SessionTransport logs, for the tests that pin it.
    struct SessionLogRecorder
    {
        struct Line
        {
            hsm::http::SessionLogLevel level = hsm::http::SessionLogLevel::Debug;
            std::string text;
        };

        mutable std::mutex mutex;
        std::vector<Line> lines;

        std::function<void(hsm::http::SessionLogLevel, const std::string&)> Callback()
        {
            return [this](hsm::http::SessionLogLevel level, const std::string& text) {
                std::lock_guard<std::mutex> guard(mutex);
                lines.push_back({ level, text });
            };
        }

        // Lines that contain every one of `parts`; the first of them goes to `found`.
        size_t Count(std::initializer_list<const char*> parts, Line* found = nullptr) const
        {
            std::lock_guard<std::mutex> guard(mutex);
            size_t count = 0;
            for (const auto& line : lines)
            {
                bool all = true;
                for (const char* part : parts)
                    all = all && line.text.find(part) != std::string::npos;
                if (all && found != nullptr && count == 0)
                    *found = line;
                count += all ? 1 : 0;
            }
            return count;
        }

        size_t Errors() const
        {
            std::lock_guard<std::mutex> guard(mutex);
            return static_cast<size_t>(
                std::count_if(lines.begin(), lines.end(), [](const Line& line) { return line.level == hsm::http::SessionLogLevel::Error; }));
        }

        std::string Dump() const
        {
            std::lock_guard<std::mutex> guard(mutex);
            std::string all;
            for (const auto& line : lines)
                all += "\n  " + line.text;
            return all;
        }
    };

    hsm::http::SessionOptions SessionTransportOptions(const hsm::test::WebSocketTestServer& server, SessionLogRecorder& log)
    {
        hsm::http::SessionOptions options;
        options.url = "ws://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/session";
        options.verify_peer = false;
        options.headers = { { "Key", "secret-session-key" } };
        options.log = log.Callback();
        return options;
    }

    // What the transport logs about a session's life: where it connected and how long the open
    // took, and when it ends, how (a close frame with its code and reason, or a TCP close), after
    // how long, with what in flight. Sessions that keep ending early do not fill the log: a repeat
    // of the same end is suppressed, and the next line that is logged says how many were.
    void NativeSessionLogsHowASessionEnded()
    {
        if (!WsAvailable("native_session_logs_how_a_session_ended"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        SessionLogRecorder log;
        hsm::http::SessionTransport transport(SessionTransportOptions(server, log));
        transport.Start();

        const std::string peer = "connected to 127.0.0.1:" + std::to_string(server.Port());
        SessionLogRecorder::Line up{};
        Require(WaitUntilFor([&] { return log.Count({ "The collector session is up: ", peer.c_str(), " in " }, &up) == 1; }, 10000),
                ("the up line must name the peer and the open time:" + log.Dump()).c_str());
        Require(up.level == hsm::http::SessionLogLevel::Info, "a session coming up is INFO");
        Require(transport.Request("list", "[]", 5000).IsSuccess(), "a request must be acknowledged");

        // A close frame from the server, with its code and a reason that tries to forge a line.
        Require(server.SendClose(4002, "closed by\nthe test"), "the server must be able to start a close");
        SessionLogRecorder::Line ended{};
        Require(WaitUntilFor([&] { return log.Count({ "The collector session ended after ", "close frame (code 4002, reason \"closed by?the test\")" }, &ended) == 1; },
                             10000),
                ("the end line must carry the close frame's code and its reason, made printable:" + log.Dump()).c_str());
        Contains(ended.text, "Peer 127.0.0.1:" + std::to_string(server.Port()));
        Contains(ended.text, "requests sent 1, acks received 1, still waiting for an ack 0; pings sent 0, pongs received 0");
        Contains(ended.text, "last frame from the server ");
        Contains(ended.text, "Reconnecting with backoff: it lasted less than 1m 00s");
        Require(ended.level == hsm::http::SessionLogLevel::Info, "a session that ended and is reopened is not an ERROR");

        // The reconnect after a session that ended early is not logged: the next line says so.
        Require(WaitUntilFor([&] { return server.Upgrades() == 2 && transport.IsUp(); }, 15000), "the collector must reopen the session");
        server.Drop();
        SessionLogRecorder::Line dropped{};
        Require(WaitUntilFor([&] { return log.Count({ "The collector session ended after ", "the connection ended without a close frame" }, &dropped) == 1; },
                             10000),
                ("a TCP close must be logged as one:" + log.Dump()).c_str());
        Contains(dropped.text, "(1 line(s) about earlier short-lived sessions suppressed)");

        // The same end again: nothing new is logged.
        Require(WaitUntilFor([&] { return server.Upgrades() == 3 && transport.IsUp(); }, 15000), "the collector must reopen the session again");
        server.Drop();
        Require(WaitUntilFor([&] { return server.Upgrades() == 4; }, 20000), "the collector must reopen the session after the second drop");

        transport.Stop(1000);
        std::cout << "native_session_logs_how_a_session_ended: the lines logged:" << log.Dump() << std::endl;
        Require(log.Count({ "the connection ended without a close frame" }) == 1, "a repeated early end must be suppressed");
        Require(log.Count({ "The collector session is up" }) == 1, "the up lines of a flapping session must be suppressed");
        Require(log.Count({ "close frame (code 4002" }) == 1, "a TCP close must not be taken for a close frame");
        Require(log.Errors() == 0, ("nothing here is an ERROR:" + log.Dump()).c_str());
        Require(log.Count({ "secret-session-key" }) == 0, "no line may carry the access key");
        Require(log.lines.size() == 3, ("a stop logs nothing, and nothing else was logged:" + log.Dump()).c_str());
    }

    // An upgrade refused for a reason that may pass (503) is INFO; one that a retry will not
    // change (401) is an ERROR; and the session that finally opens says how long it took.
    void NativeSessionLogsOpenFailuresByKind()
    {
        if (!WsAvailable("native_session_logs_open_failures_by_kind"))
            return;

        auto server_options = SessionServerOptions();
        server_options.refuse_with_status = 503;
        hsm::test::WebSocketTestServer server(server_options);
        SessionLogRecorder log;
        hsm::http::SessionTransport transport(SessionTransportOptions(server, log));
        transport.Start();

        SessionLogRecorder::Line busy{};
        Require(WaitUntilFor([&] { return log.Count({ "Cannot open a collector session (attempt 1, ", "with HTTP 503" }, &busy) == 1; }, 10000),
                ("a refused upgrade must be logged with its status:" + log.Dump()).c_str());
        Require(busy.level == hsm::http::SessionLogLevel::Info, "a 503 may pass by itself: INFO");

        server.RefuseUpgradesWith(401);
        SessionLogRecorder::Line unauthorized{};
        Require(WaitUntilFor([&] { return log.Count({ "Cannot open a collector session (attempt ", "with HTTP 401" }, &unauthorized) == 1; }, 15000),
                ("a new reason must be logged:" + log.Dump()).c_str());
        Require(unauthorized.level == hsm::http::SessionLogLevel::Error, "a 401 will not pass by itself: ERROR");

        server.RefuseUpgradesWith(0);
        Require(WaitUntilFor([&] { return log.Count({ "The collector session is up after ", "failed attempt(s) and ", "without a session" }) == 1; }, 20000),
                ("the up line must say how long the outage lasted:" + log.Dump()).c_str());

        transport.Stop(1000);
        Require(log.Count({ "with HTTP 503" }) == 1 && log.Count({ "with HTTP 401" }) == 1, "each reason must be logged once");
        Require(log.Count({ "secret-session-key" }) == 0, "no line may carry the access key");
    }

    // A request that gets no ack in time is a failed send, and it ends the session: a late ack must
    // not be taken for another request. The batch goes back to the queue and arrives on the next
    // session.
    void NativeSessionAckTimeoutReopensAndResends()
    {
        if (!WsAvailable("native_session_ack_timeout_reopens_and_resends"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        auto options = SessionCollectorOptions(server);
        options.request_timeout_ms = 400;
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/timeout");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "\"Path\":\"session/timeout\"" }) >= 1; }, 15000),
                "the registration must arrive before the server goes silent");

        server.StaySilent(true);
        Require(hsm_sensor_add_int(sensor.value, 9001, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":9001" }) >= 1; }, 10000),
                "the value must have been sent to the silent server");
        Require(WaitUntilFor([&] { return server.Upgrades() >= 2; }, 15000), "a request without an ack must end the session, and the collector must reconnect");

        const size_t sent_while_silent = SessionFrames(server, { "\"op\":\"list\"", "\"Value\":9001" });
        server.StaySilent(false);
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":9001" }) > sent_while_silent; }, 15000),
                "the unacknowledged batch must be sent again once the server answers");

        // Acknowledged now: it is not sent a third time.
        const size_t after_ack = SessionFrames(server, { "\"op\":\"list\"", "\"Value\":9001" });
        std::this_thread::sleep_for(std::chrono::milliseconds(800));
        Require(SessionFrames(server, { "\"op\":\"list\"", "\"Value\":9001" }) == after_ack, "an acknowledged batch must not be sent again");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // A batch larger than the frame the server allows is split, every frame fits the limit, and
    // every value arrives.
    void NativeSessionSplitsABatchToTheFrameLimit()
    {
        if (!WsAvailable("native_session_splits_a_batch_to_the_frame_limit"))
            return;

        constexpr int kFrameBytes = 4096;
        constexpr int kValues = 200;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = kFrameBytes;
        hsm::test::WebSocketTestServer server(server_options);

        auto options = SessionCollectorOptions(server);
        options.package_collect_period_ms = 300; // long enough for all the values to form one batch
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/split");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"" }) >= 1; }, 15000), "the session must be up before the batch is built");

        for (int i = 0; i < kValues; ++i)
            Require(hsm_sensor_add_int(sensor.value, 500000 + i, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":500199" }) >= 1; }, 20000), "the last value of the batch must arrive");

        size_t list_frames = 0;
        for (const auto& frame : server.Received())
        {
            Require(frame.size() <= static_cast<size_t>(kFrameBytes), "no frame may exceed the limit the server announced");
            list_frames += frame.find("\"op\":\"list\"") != std::string::npos ? 1 : 0;
        }
        Require(list_frames >= 2, "a batch that does not fit one frame must travel in several");
        for (int i = 0; i < kValues; ++i)
        {
            const std::string marker = "\"Value\":" + std::to_string(500000 + i) + ",";
            Require(SessionFrames(server, { "\"op\":\"list\"", marker.c_str() }) >= 1, ("every value of a split batch must arrive: " + marker).c_str());
        }

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // A batch that travels in several frames and fails part of the way: what the server already
    // acknowledged is not sent again, and the rest still arrives.
    void NativeSessionPartlyDeliveredBatchIsNotSentTwice()
    {
        if (!WsAvailable("native_session_partly_delivered_batch_is_not_sent_twice"))
            return;

        constexpr int kFrameBytes = 4096;
        constexpr int kValues = 200;
        constexpr int kFirst = 600000;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = kFrameBytes;
        hsm::test::WebSocketTestServer server(server_options);

        auto options = SessionCollectorOptions(server);
        options.package_collect_period_ms = 300; // long enough for all the values to form one batch
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/partial");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"" }) >= 1; }, 15000), "the session must be up before the batch is built");

        server.AcceptListFrames(1);
        for (int i = 0; i < kValues; ++i)
            Require(hsm_sensor_add_int(sensor.value, kFirst + i, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        // The first frame is acknowledged, the second refused.
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"" }) >= 2; }, 20000), "the batch must have been sent in more than one frame");
        server.AcceptListFrames(-1);

        const std::string last = "\"Value\":" + std::to_string(kFirst + kValues - 1) + ",";
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", last.c_str() }) >= 1; }, 20000), "the rest of the batch must arrive once the server accepts again");

        std::string first_frame;
        for (const auto& frame : server.Received())
        {
            if (frame.find("\"op\":\"list\"") != std::string::npos)
            {
                first_frame = frame;
                break;
            }
        }

        int in_first_frame = 0;
        for (int i = 0; i < kValues; ++i)
        {
            const std::string marker = "\"Value\":" + std::to_string(kFirst + i) + ",";
            const size_t frames = SessionFrames(server, { "\"op\":\"list\"", marker.c_str() });
            Require(frames >= 1, ("every value must arrive: " + marker).c_str());
            if (first_frame.find(marker) != std::string::npos)
            {
                ++in_first_frame;
                Require(frames == 1, ("a value the server acknowledged must not be sent again: " + marker).c_str());
            }
        }
        Require(in_first_frame > 0 && in_first_frame < kValues, "the first frame must have carried a part of the batch");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // A registration batch larger than the frame the server allows is posted in several frames,
    // every one within the limit, and every sensor is registered.
    void NativeSessionSplitsARegistrationBatchToTheFrameLimit()
    {
        if (!WsAvailable("native_session_splits_a_registration_batch_to_the_frame_limit"))
            return;

        constexpr int kFrameBytes = 2048;
        constexpr int kSensors = 24;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = kFrameBytes;
        hsm::test::WebSocketTestServer server(server_options);

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");

        std::vector<SensorHandle> sensors;
        std::vector<std::string> paths;
        for (int i = 0; i < kSensors; ++i)
        {
            paths.push_back("session/registration/a-sensor-with-a-long-enough-path/number-" + std::to_string(100 + i));
            sensors.push_back(CreateIntSensor(collector.value, paths.back().c_str()));
        }
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        for (const auto& path : paths)
        {
            const std::string marker = "\"Path\":\"" + path + "\"";
            Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", marker.c_str() }) >= 1; }, 20000),
                    ("every sensor of a split registration batch must be registered: " + path).c_str());
        }

        size_t command_frames = 0;
        for (const auto& frame : server.Received())
        {
            Require(frame.size() <= static_cast<size_t>(kFrameBytes), "no frame may exceed the limit the server announced");
            command_frames += frame.find("\"op\":\"commands\"") != std::string::npos ? 1 : 0;
        }
        Require(command_frames >= 2, "a registration batch that does not fit one frame must travel in several");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // The parts of a split registration batch are settled one by one: a part the server refused
    // with a 4xx is final, a part that got a 5xx is posted again, and neither drags the other
    // along. One outcome for the whole batch used to post the refused part again on every cycle.
    void NativeSessionSplitRegistrationRetriesOnlyTheFailedPart()
    {
        if (!WsAvailable("native_session_split_registration_retries_only_the_failed_part"))
            return;

        constexpr int kSensors = 24;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = 2048;
        hsm::test::WebSocketTestServer server(server_options);
        // The first part is refused for good, the second for now, the rest is accepted.
        server.AckNextCommandFramesWith({ 400, 503 });

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");

        std::vector<SensorHandle> sensors;
        std::vector<std::string> markers;
        for (int i = 0; i < kSensors; ++i)
        {
            const std::string path = "session/split-retry/a-sensor-with-a-long-enough-path/number-" + std::to_string(100 + i);
            markers.push_back("\"Path\":\"" + path + "\"");
            sensors.push_back(CreateIntSensor(collector.value, path.c_str()));
        }
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        const auto command_frames = [&] {
            std::vector<std::string> frames;
            for (const auto& frame : server.Received())
                if (frame.find("\"op\":\"commands\"") != std::string::npos && frame.find("session/split-retry/") != std::string::npos)
                    frames.push_back(frame);
            return frames;
        };
        const auto frames_with = [&](const std::string& marker) {
            size_t count = 0;
            for (const auto& frame : command_frames())
                count += frame.find(marker) != std::string::npos ? 1 : 0;
            return count;
        };

        Require(WaitUntilFor([&] { return command_frames().size() >= 2; }, 20000), "the registration batch must be split");
        const auto first_frames = command_frames();
        std::vector<std::string> refused; // in the frame answered 400
        std::vector<std::string> failed;  // in the frame answered 503
        for (const auto& marker : markers)
        {
            if (first_frames[0].find(marker) != std::string::npos)
                refused.push_back(marker);
            else if (first_frames[1].find(marker) != std::string::npos)
                failed.push_back(marker);
        }
        Require(!refused.empty() && !failed.empty(), "the first two frames must each carry sensors of the batch");

        for (const auto& marker : failed)
            Require(WaitUntilFor([&] { return frames_with(marker) >= 2; }, 20000),
                    ("a part answered 503 must be posted again: " + marker).c_str());

        // Two more registration cycles: a sensor created now is posted on the next one.
        for (int round = 0; round < 2; ++round)
        {
            const std::string path = "session/split-retry/late-" + std::to_string(round);
            sensors.push_back(CreateIntSensor(collector.value, path.c_str()));
            const std::string marker = "\"Path\":\"" + path + "\"";
            Require(WaitUntilFor([&] { return frames_with(marker) >= 1; }, 20000), "a sensor created while running must be registered");
        }

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        for (const auto& marker : refused)
            Require(frames_with(marker) == 1, ("a part refused with a 4xx must not be posted again: " + marker + ", posted " +
                                               std::to_string(frames_with(marker)) + " time(s)")
                                                  .c_str());
        for (const auto& marker : markers)
            Require(frames_with(marker) <= 2, ("an accepted part must not be posted again: " + marker).c_str());
    }

    // #1660 step 2b: a file value travels on the session as an element of a `list` frame, in the
    // FileSensorValue wire format, next to the values around it; both file calls report success.
    void NativeSessionDeliversFileValues()
    {
        if (!WsAvailable("native_session_delivers_file_values"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle file;
        Require(hsm_collector_create_file_sensor(collector.value, "session/file/report", "report", "txt", &file.value) == HSM_RESULT_OK,
                "file sensor create failed");
        SensorHandle number = CreateIntSensor(collector.value, "session/file/number");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "session/file/number" }) >= 1; }, 15000),
                "the session must be up before the values are added");

        Require(hsm_sensor_add_file(file.value, "hi", HSM_SENSOR_STATUS_OK, "note") == HSM_RESULT_OK, "a file value on a session must be taken");
        Require(hsm_sensor_add_int(number.value, 6161, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        const std::string path = "hsm_session_file_from_path.log";
        {
            std::ofstream out(path, std::ios::binary | std::ios::trunc);
            Require(static_cast<bool>(out), "could not create temp file");
            out << "ok";
        }
        Require(hsm_sensor_add_file_from_path(file.value, path.c_str(), HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK,
                "a file read from a path must be taken on a session");
        std::remove(path.c_str());

        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":6161" }) >= 1; }, 20000),
                "the value next to the file must be delivered");
        Require(WaitUntilFor(
                    [&] {
                        return SessionFrames(server, { "\"op\":\"list\"", "{\"Type\":6,\"Extension\":\"txt\",\"Name\":\"report\",\"Value\":[104,105],"
                                                                          "\"Comment\":\"note\",\"Time\":\"" }) >= 1;
                    },
                    20000),
                "the file value must arrive in a list frame in the wire format");
        Require(WaitUntilFor(
                    [&] {
                        return SessionFrames(server, { "\"op\":\"list\"", "\"Extension\":\"log\",\"Name\":\"hsm_session_file_from_path\",\"Value\":[111,107],"
                                                                          "\"Comment\":\"\"" }) >= 1;
                    },
                    20000),
                "the file read from a path must arrive with its own name and extension");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
        Require(SessionFrames(server, { "UnixTimeMs" }) == 0, "a session frame must carry the wire format, not the canonical one");
    }

    // #1660 step 5: a directive the server pushes reaches the host callback as a header line does,
    // split at the first colon into verb and payload, in the order of the pushes; a push with a
    // body that is not a string and an unknown push op are ignored; the session carries on.
    void NativeSessionHandsPushedDirectivesToTheHost()
    {
        if (!WsAvailable("native_session_hands_pushed_directives_to_the_host"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        struct Calls
        {
            std::mutex mutex;
            std::vector<std::pair<std::string, std::string>> received;
        } calls;

        CollectorHandle collector = CreateCollector(SessionCollectorOptions(server));
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_set_extra_request_header(collector.value, "X-Agent-Version", "0.5.1") == HSM_RESULT_OK, "extra header failed");
        Require(hsm_collector_set_server_directive_handler(
                    collector.value,
                    [](const char* verb, const char* payload, void* user_data) {
                        auto* log = static_cast<Calls*>(user_data);
                        std::lock_guard<std::mutex> guard(log->mutex);
                        log->received.emplace_back(verb, payload);
                    },
                    &calls) == HSM_RESULT_OK,
                "directive handler failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle number = CreateIntSensor(collector.value, "session/directives/number");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "session/directives/number" }) >= 1; }, 15000),
                "the session must be up before the server pushes");
        Contains(server.AcceptedHandshakeHead(), "X-Agent-Version: 0.5.1");

        Require(server.SendText("{\"op\":\"directive\",\"body\":\"update-available:0.6.0\"}"), "push failed");
        Require(server.SendText("{\"op\":\"directive\",\"body\":{\"not\":\"a string\"}}"), "push failed");
        Require(server.SendText("{\"op\":\"news\",\"body\":\"sensor-disable:disk\"}"), "push failed");
        Require(server.SendText("{\"op\":\"directive\",\"body\":\"sensor-disable:network\"}"), "push failed");
        Require(server.SendText("{\"op\":\"directive\",\"body\":\"bare-name\"}"), "push failed");

        const auto received = [&] {
            std::lock_guard<std::mutex> guard(calls.mutex);
            return calls.received;
        };
        Require(WaitUntilFor([&] { return received().size() >= 3; }, 10000), "the pushed directives must reach the host");

        // The session goes on: a value is still delivered and acknowledged.
        Require(hsm_sensor_add_int(number.value, 5151, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":5151" }) >= 1; }, 20000),
                "a value after the pushes must be delivered");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const std::vector<std::pair<std::string, std::string>> expected = {
            { "update-available", "0.6.0" },
            { "sensor-disable", "network" },
            { "bare-name", "" },
        };
        Require(received() == expected, "the host must get exactly the three directives, split and in order");
        Require(server.Upgrades() == 1, "the pushes must not end the session");
    }

    // A value that cannot fit a frame is dropped and reported once, even when the frame built
    // around it fails and the rest of the batch goes back to the queue.
    void NativeSessionOversizedValueIsDroppedOnce()
    {
        if (!WsAvailable("native_session_oversized_value_is_dropped_once"))
            return;

        struct Drops
        {
            std::mutex mutex;
            int count = 0;
        } drops;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = 1024;
        hsm::test::WebSocketTestServer server(server_options);

        auto options = SessionCollectorOptions(server);
        options.package_collect_period_ms = 200; // long enough for both values to form one batch
        CollectorHandle collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t, const char* message, void* user_data) {
                if (std::string(message).find("larger than a collector session frame") != std::string::npos)
                {
                    auto* seen = static_cast<Drops*>(user_data);
                    std::lock_guard<std::mutex> guard(seen->mutex);
                    ++seen->count;
                }
            },
            &drops);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle text = CreateStringSensor(collector.value, "session/oversized/text");
        SensorHandle number = CreateIntSensor(collector.value, "session/oversized/number");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "session/oversized/number" }) >= 1; }, 15000),
                "the session must be up before the batch is built");

        // Every list frame is refused for now, so the frame around the oversized value fails.
        server.AcceptListFrames(0);
        const std::string large(3000, 'x');
        Require(hsm_sensor_add_string(text.value, large.c_str(), HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add string value failed");
        Require(hsm_sensor_add_int(number.value, 4242, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":4242" }) >= 3; }, 20000),
                "the refused frame must have been retried");
        server.AcceptListFrames(-1);

        const size_t refused = SessionFrames(server, { "\"op\":\"list\"", "\"Value\":4242" });
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":4242" }) > refused; }, 20000),
                "the value behind the oversized one must be delivered once the server accepts again");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        Require(SessionFrames(server, { "xxxxxxxxxx" }) == 0, "a value larger than a frame must never be sent");
        std::lock_guard<std::mutex> guard(drops.mutex);
        Require(drops.count == 1, ("an oversized value must be dropped and reported exactly once, got " + std::to_string(drops.count)).c_str());
    }

    // Values of every size around the frame limit: each one is either sent or dropped, and the
    // sender goes on. A value that exactly fills a frame on its own used to pass the "too large"
    // check and fail the "fits this frame" check, so the sender retried it forever.
    void NativeSessionValueAtTheFrameLimitDoesNotStallTheSender()
    {
        if (!WsAvailable("native_session_value_at_the_frame_limit_does_not_stall_the_sender"))
            return;

        struct Drops
        {
            std::mutex mutex;
            int count = 0;
        } drops;

        auto server_options = SessionServerOptions();
        server_options.max_frame_bytes = 1024;
        hsm::test::WebSocketTestServer server(server_options);

        auto options = SessionCollectorOptions(server);
        options.package_collect_period_ms = 50;
        CollectorHandle collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t, const char* message, void* user_data) {
                if (std::string(message).find("larger than a collector session frame") != std::string::npos)
                {
                    auto* seen = static_cast<Drops*>(user_data);
                    std::lock_guard<std::mutex> guard(seen->mutex);
                    ++seen->count;
                }
            },
            &drops);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle text = CreateStringSensor(collector.value, "session/boundary/text");
        SensorHandle number = CreateIntSensor(collector.value, "session/boundary/number");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "session/boundary/number" }) >= 1; }, 15000),
                "the session must be up before the values are added");

        // One byte apart, from well under the limit to over it: whatever the value's envelope
        // costs, one of them serializes to exactly the room of a frame.
        constexpr size_t kShortest = 500;
        constexpr size_t kLongest = 1000;
        for (size_t length = kShortest; length <= kLongest; ++length)
        {
            const std::string value(length, 'y');
            Require(hsm_sensor_add_string(text.value, value.c_str(), HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add string value failed");
        }
        Require(hsm_sensor_add_int(number.value, 5151, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"list\"", "\"Value\":5151" }) >= 1; }, 30000),
                "the value behind the ones at the frame limit must be delivered");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const size_t sent = SessionFrames(server, { "\"op\":\"list\"", "yyyyyyyyyy" });
        int dropped = 0;
        {
            std::lock_guard<std::mutex> guard(drops.mutex);
            dropped = drops.count;
        }
        const size_t total = kLongest - kShortest + 1;
        // The sizes straddle the limit only if some went out and some were dropped.
        Require(sent >= 1 && dropped >= 1, ("the values must straddle the frame limit: " + std::to_string(sent) + " frame(s) sent, " +
                                            std::to_string(dropped) + " dropped")
                                               .c_str());
        Require(static_cast<size_t>(dropped) < total, "values under the frame limit must not be dropped");
    }

    // The transport on its own: no session means a request fails at once (the caller keeps its
    // data), an ack carries the server's status, and a cancel ends a wait.
    void NativeSessionTransportRequestContract()
    {
        if (!WsAvailable("native_session_transport_request_contract"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());

        hsm::http::SessionOptions options;
        options.url = "ws://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/session";
        options.verify_peer = false;
        hsm::http::SessionTransport transport(options);

        const auto before = transport.Request("list", "[]", 5000);
        Require(!before.acked && !before.IsSuccess(), "a request without a session must fail");
        Contains(before.error, "no session");
        Require(transport.MaxBodyBytes() == 0, "without a session there is no room for a body");

        transport.Start();
        Require(WaitUntilFor([&] { return transport.IsUp(); }, 10000), "the session must come up");
        Require(transport.MaxBodyBytes() == static_cast<size_t>(4 * 1024 * 1024) - hsm::http::SessionTransport::kEnvelopeRoom,
                "the room for a body is the frame limit of the hello less the envelope");

        const auto accepted = transport.Request("list", "[1,2,3]", 5000);
        Require(accepted.acked && accepted.status == 200 && accepted.IsSuccess(), "an ack with 200 is a delivered request");
        Require(SessionFrames(server, { "\"op\":\"list\"", "\"body\":[1,2,3]}" }) == 1, "the body must be embedded in the frame as it is");

        server.AckWith(400);
        const auto refused = transport.Request("commands", "[]", 5000);
        Require(refused.acked && refused.status == 400 && !refused.IsSuccess(), "an ack with 400 is an answered, refused request");
        Contains(refused.error, "refused by the test");
        Require(transport.IsUp(), "a refused request must not end the session");

        transport.Cancel();
        const auto cancelled = transport.Request("list", "[]", 5000);
        Require(!cancelled.acked, "a request on a cancelled transport must fail");
        Contains(cancelled.error, "cancelled");
        transport.ResetCancel();

        server.AckWith(200);
        Require(transport.Request("list", "[]", 5000).IsSuccess(), "the transport must work again after the cancel is reset");

        transport.Stop(1000);
        Require(!transport.IsUp(), "a stopped transport has no session");
        Require(WaitUntilFor([&] { return server.CloseCodes().size() == 1 && server.CloseCodes()[0] == 1000; }, 5000), "Stop with a linger must close normally");
    }

    // #1848: the hello's sessionId and the session generation. A second connection names the
    // session by its id and must notice when it was replaced: every session that comes up has a
    // new generation (and, from the server, a new id), and a session whose hello has no id, or
    // one of another form, still works, with an empty id.
    void NativeSessionReportsSessionIdAndGeneration()
    {
        if (!WsAvailable("native_session_reports_session_id_and_generation"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        hsm::http::SessionTransport transport(SessionTransportOptions(server));
        Require(transport.CurrentSession().generation == 0 && transport.CurrentSession().session_id.empty(), "no session before Start");

        transport.Start();
        Require(WaitUntilFor([&] { return transport.CurrentSession().generation == 1; }, 10000), "the first session must have generation 1");
        const auto first = transport.CurrentSession();
        Require(server.HelloSessionIds().size() == 1 && first.session_id == server.HelloSessionIds()[0],
                ("the id must be the one of the hello, got '" + first.session_id + "'").c_str());

        // The server drops the session; the transport reconnects to a new one.
        server.Drop();
        Require(WaitUntilFor([&] { return transport.CurrentSession().generation == 2; }, 20000), "the next session must have generation 2");
        const auto second = transport.CurrentSession();
        Require(server.HelloSessionIds().size() == 2 && second.session_id == server.HelloSessionIds()[1] && second.session_id != first.session_id,
                "the next session must carry the id of its own hello");

        // A server before #1845 sends no id: the session works, without one.
        server.SetHelloSessionId("");
        server.Drop();
        Require(WaitUntilFor([&] { return transport.CurrentSession().generation == 3; }, 20000), "a session without an id must come up");
        Require(transport.CurrentSession().session_id.empty(), "a hello without an id gives an empty id");
        Require(transport.Request("list", "[]", 5000).IsSuccess(), "a session without an id must serve requests");

        // An id of another form is not passed on (it would go into a header of the next upgrade):
        // here one that the JSON decodes to a line break and a header line.
        server.SetHelloSessionId("0123456789abcdef\\r\\nX-Injected: 1");
        server.Drop();
        Require(WaitUntilFor([&] { return transport.CurrentSession().generation == 4; }, 20000), "a session with a malformed id must come up");
        Require(transport.CurrentSession().session_id.empty(), "a malformed id gives an empty id");

        transport.Stop(1000);
        Require(transport.CurrentSession().generation == 0, "a stopped transport has no session");

        // Generations are never reused, across a Stop and a Start.
        server.SetHelloSessionId("ABCDEF0123456789abcdef0123456789");
        transport.Start();
        Require(WaitUntilFor([&] { return transport.CurrentSession().generation == 5; }, 10000), "the session after a restart must have generation 5");
        Require(transport.CurrentSession().session_id == "ABCDEF0123456789abcdef0123456789", "an id in upper case is as the server wrote it");

        // Ids of the right length (32 characters once the JSON is decoded) that are not hex digits:
        // the length check lets them through, the digit check must not. A restart for each, so
        // the reconnect waits no backoff.
        const char* const not_hex[] = {
            "0123456789abcdef0123456789abcd\\r\\n",  // 30 hex digits, CR, LF
            "0123456789abcdef0123456789abcdeg",      // 31 hex digits and a 'g'
            "0123456789abcdef 123456789abcdef",      // a space
            "0123456789abcdef0123456789abcde\\u0000" // 31 hex digits and a NUL
        };
        uint64_t generation = 5;
        for (const char* id : not_hex)
        {
            transport.Stop(1000);
            server.SetHelloSessionId(id);
            transport.Start();
            ++generation;
            Require(WaitUntilFor([&] { return transport.CurrentSession().generation == generation; }, 10000),
                    (std::string("a session whose id is not hex must come up: ") + id).c_str());
            Require(transport.CurrentSession().session_id.empty(), (std::string("an id that is not hex gives an empty id: ") + id).c_str());
        }
        transport.Stop(1000);
    }

    // The backoff moved into a helper shared by every connection that reconnects; it must be the
    // formula the session used: a step of 1 s doubling to 60 s, and a wait between half the step
    // and the step, drawn uniformly.
    void NativeSessionReconnectBackoffKeepsItsFormula()
    {
        const int64_t steps[] = { 1000, 2000, 4000, 8000, 16000, 32000, 60000, 60000, 60000, 60000, 60000, 60000, 60000 };
        for (int attempt = 0; attempt < static_cast<int>(sizeof(steps) / sizeof(steps[0])); ++attempt)
            Require(hsm::http::ReconnectBackoffStepMs(attempt) == steps[attempt], ("the step of attempt " + std::to_string(attempt)).c_str());
        Require(hsm::http::ReconnectBackoffStepMs(1000000) == 60000, "a huge attempt count must stay at the cap");

        // The old code, as it stood in hsm_session_transport.cpp, fed by an engine with the same seed.
        std::mt19937_64 old_random(20261125);
        std::mt19937_64 new_random(20261125);
        for (int round = 0; round < 50; ++round)
        {
            for (int attempt = 0; attempt < 14; ++attempt)
            {
                const int64_t step = (std::min)(int64_t{ 60000 }, int64_t{ 1000 } << (std::min)(attempt, 10));
                const int64_t expected = std::uniform_int_distribution<int64_t>(step / 2, step)(old_random);
                const int64_t delay = hsm::http::ReconnectBackoffDelayMs(attempt, new_random);
                Require(delay == expected, ("the delay of attempt " + std::to_string(attempt) + " must be the old formula's").c_str());
                Require(delay >= step / 2 && delay <= step, "the delay must lie between half the step and the step");
            }
        }
        const int64_t unseeded = hsm::http::ReconnectBackoffDelayMs(0);
        Require(unseeded >= 500 && unseeded <= 1000, "the thread's own engine draws within the same bounds");
    }

    // #1097: drive a value through the REAL collector pipeline (add -> queue -> worker -> sender)
    // with the libcurl transport installed, and assert the capture server saw the live POST. This
    // is the end-to-end proof that TestInstallHttpSender wires the transport into the live send
    // path, not just that HttpTransport can POST in isolation (the test above).
    void NativeHttpLiveSendPostsToCaptureServer()
    {
        // The sensor is created while running, so its runtime registration (/commands, 0.9.1)
        // precedes the value batch; capture the /list request.
        hsm::test::HttpCaptureServer server(200, "/api/sensors/list");

        hsm_collector_options_t options{};
        options.access_key = "live-key";
        // Explicit http:// scheme + AllowPlaintextTransport is what the collector requires for a
        // plaintext target (a bare host defaults to https — MakeEndpoints/Endpoints parity).
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "live-client";
        // module/computer left null so JoinPathParts keeps the wire Path exactly "live/int".
        options.allow_plaintext_transport = true; // the capture server is plaintext HTTP
        options.max_values_in_package = 50;
        options.package_collect_period_ms = 20; // fast dispatch so the worker flushes promptly

        CollectorHandle collector = CreateCollector(options);
        hsm_collector_test_install_http_sender(collector.value);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "live/int");
        Require(
            hsm_sensor_add_int(sensor.value, 42, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK,
            "add int value failed");

        for (int i = 0; i < 400 && !server.Request().received.load(std::memory_order_acquire); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));

        const auto& request = server.Request();
        Require(request.received.load(std::memory_order_acquire), "the capture server must have received the live POST");
        Require(request.method == "POST", "live send method must be POST");
        Require(request.path == "/api/sensors/list", "live data batch must route to /list");
        Contains(request.headers, "Key: live-key");
        Contains(request.headers, "ClientName: live-client");
        // The batch is a JSON array of wire values carrying the added int and its path.
        Require(!request.body.empty() && request.body.front() == '[' && request.body.back() == ']', "live body must be a JSON array");
        Contains(request.body, "\"Value\":42");
        Contains(request.body, "\"Path\":\"live/int\"");
        // #1165: the live path posts the .NET server WIRE format (ISO-8601 "Time", not the
        // canonical/behavior-corpus "UnixTimeMs") so a real HSM server accepts the value.
        Contains(request.body, "\"Time\":\"");
        Require(request.body.find("UnixTimeMs") == std::string::npos, "live wire value must NOT carry the canonical UnixTimeMs field");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // #1660 step 2b: a file value on the HTTP transport goes to /list in the FileSensorValue wire
    // format. Before, it went out in the canonical corpus format ("Value":"text", "UnixTimeMs"),
    // which the server cannot read: the whole batch was refused and sent again on every cycle.
    void NativeHttpPostsFileValuesInTheWireFormat()
    {
        hsm::test::HttpCaptureServer server(200, "/api/sensors/list");

        hsm_collector_options_t options{};
        options.access_key = "live-key";
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "live-client";
        options.allow_plaintext_transport = true;
        options.max_values_in_package = 50;
        options.package_collect_period_ms = 20;

        CollectorHandle collector = CreateCollector(options);
        hsm_collector_test_install_http_sender(collector.value);

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle file;
        Require(hsm_collector_create_file_sensor(collector.value, "live/file", "report", "txt", &file.value) == HSM_RESULT_OK,
                "file sensor create failed");
        Require(hsm_sensor_add_file(file.value, "hi", HSM_SENSOR_STATUS_OK, "note") == HSM_RESULT_OK, "add file value failed");

        for (int i = 0; i < 400 && !server.Request().received.load(std::memory_order_acquire); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));

        const auto& request = server.Request();
        Require(request.received.load(std::memory_order_acquire), "the capture server must have received the file value");
        Require(request.path == "/api/sensors/list", "a file value must route to /list with the other values");
        Contains(request.body, "[{\"Type\":6,\"Extension\":\"txt\",\"Name\":\"report\",\"Value\":[104,105],\"Comment\":\"note\",\"Time\":\"");
        Contains(request.body, "\"Status\":1,\"Key\":null,\"Path\":\"live/file\"}]");
        Require(request.body.find("UnixTimeMs") == std::string::npos, "a file value must NOT carry the canonical UnixTimeMs field");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // The X-Hsm-Directive lines of an accepted answer reach the host callback split into verb and
    // payload, in order; a line that is empty or whitespace only carries nothing and is skipped,
    // as the managed collector skips it (string.IsNullOrWhiteSpace) and as the session path does.
    void NativeHttpHandsHeaderDirectivesToTheHost()
    {
        hsm::test::HttpCaptureServer server(200, "/api/sensors/list",
                                            "X-Hsm-Directive: update-available:0.6.0\r\n"
                                            "X-Hsm-Directive:    \r\n"
                                            "X-Hsm-Directive: \t\xC2\xA0\xE3\x80\x80\r\n"
                                            "X-Hsm-Directive: sensor-disable:network\r\n");

        struct Calls
        {
            std::mutex mutex;
            std::vector<std::pair<std::string, std::string>> received;
        } calls;

        hsm_collector_options_t options{};
        options.access_key = "live-key";
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "live-client";
        options.allow_plaintext_transport = true;
        options.max_values_in_package = 50;
        options.package_collect_period_ms = 20;

        CollectorHandle collector = CreateCollector(options);
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_set_server_directive_handler(
                    collector.value,
                    [](const char* verb, const char* payload, void* user_data) {
                        auto* log = static_cast<Calls*>(user_data);
                        std::lock_guard<std::mutex> guard(log->mutex);
                        log->received.emplace_back(verb, payload);
                    },
                    &calls) == HSM_RESULT_OK,
                "directive handler failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "live/directives");
        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        const auto received = [&] {
            std::lock_guard<std::mutex> guard(calls.mutex);
            return calls.received;
        };
        Require(WaitUntilFor([&] { return received().size() >= 2; }, 10000), "the header directives must reach the host");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const std::vector<std::pair<std::string, std::string>> expected = {
            { "update-available", "0.6.0" },
            { "sensor-disable", "network" },
        };
        Require(received() == expected, "the host must get the two directives, split and in order, and nothing for the blank lines");
    }

    // #2040: hsm_collector_server_get fetches what a directive names over the collector's own server
    // address, with the access key, the client name and the extra headers; it hands the host any HTTP
    // status with its body, refuses a body past the limit and a path that is not one, and ends when
    // the host's cancel check says so.
    void NativeHttpServerGetFetchesWithTheCollectorsHeaders()
    {
        struct Answer
        {
            int calls = 0;
            int32_t status = 0;
            std::string body;
        };
        const auto on_response = [](int32_t status, const char* body, size_t length, void* user_data) {
            auto* answer = static_cast<Answer*>(user_data);
            ++answer->calls;
            answer->status = status;
            answer->body.assign(body, length);
        };
        const auto make = [](int port) {
            hsm_collector_options_t options{};
            options.access_key = "get-key";
            options.server_address = "http://127.0.0.1";
            options.port = port;
            options.client_name = "get-client";
            options.allow_plaintext_transport = true;
            options.request_timeout_ms = 30000;
            CollectorHandle collector = CreateCollector(options);
            Require(hsm_collector_set_extra_request_header(collector.value, "X-Agent-Version", "9.9.9") == HSM_RESULT_OK, "extra header");
            return collector;
        };
        const char* path = "/api/agent/log-configuration?platform=linux";

        {
            hsm::test::HttpCaptureServer server(200, {}, {}, "{\"version\":\"v1\"}");
            CollectorHandle collector = make(server.Port());
            Answer answer;
            Require(hsm_collector_server_get(collector.value, path, 1024, on_response, nullptr, &answer) == HSM_RESULT_OK, "a 200 is an answer");
            Require(answer.calls == 1 && answer.status == 200 && answer.body == "{\"version\":\"v1\"}", "the host gets the status and the body once");
            Require(WaitUntilFor([&] { return server.Request().received.load(std::memory_order_acquire); }, 5000), "the server got the GET");
            const auto& request = server.Request();
            Require(request.method == "GET" && request.path == path, ("the GET goes to the path as given, got " + request.method + " " + request.path).c_str());
            // The captured block ends without the line break of its last header.
            const std::string headers = "\r\n" + request.headers + "\r\n";
            Require(headers.find("\r\nKey: get-key\r\n") != std::string::npos, "the access key travels in the Key header");
            Require(headers.find("\r\nClientName: get-client\r\n") != std::string::npos, "the client name travels too");
            Require(headers.find("\r\nX-Agent-Version: 9.9.9\r\n") != std::string::npos, ("and the extra request headers, got: " + request.headers).c_str());
        }
        {
            hsm::test::HttpCaptureServer server(503, {}, {}, "the configuration is refused");
            CollectorHandle collector = make(server.Port());
            Answer answer;
            Require(hsm_collector_server_get(collector.value, path, 1024, on_response, nullptr, &answer) == HSM_RESULT_OK, "a 503 is an answer too");
            Require(answer.calls == 1 && answer.status == 503 && answer.body == "the configuration is refused", "the host gets the 503 and its reason");
        }
        {
            hsm::test::HttpCaptureServer server(200, {}, {}, std::string(100, 'x'));
            CollectorHandle collector = make(server.Port());
            Answer answer;
            Require(hsm_collector_server_get(collector.value, path, 16, on_response, nullptr, &answer) == HSM_RESULT_LIMIT_EXCEEDED, "a body past the limit is refused");
            Require(answer.calls == 0, "and never reaches the host");
            Require(std::string(hsm_collector_last_error(collector.value)).find("larger than 16 bytes") != std::string::npos, "the error says why");
        }
        {
            CollectorHandle collector = make(1);
            Answer answer;
            for (const char* bad : { "api/agent/x", "/api/a b", "//evil.example/x", "", "/api/\r\nX-Injected: 1" })
                Require(hsm_collector_server_get(collector.value, bad, 1024, on_response, nullptr, &answer) == HSM_RESULT_INVALID_ARGUMENT, (std::string("refused path: ") + bad).c_str());
            Require(hsm_collector_server_get(collector.value, path, 0, on_response, nullptr, &answer) == HSM_RESULT_INVALID_ARGUMENT, "a body limit is required");
            Require(hsm_collector_server_get(collector.value, path, 1024, nullptr, nullptr, &answer) == HSM_RESULT_INVALID_ARGUMENT, "a callback is required");
            Require(answer.calls == 0, "nothing was answered");
        }
        {
            // A server that takes the request and never answers: only the host's check ends the wait.
            hsm::test::HttpRecordingServer server("/api/agent/");
            CollectorHandle collector = make(server.Port());
            struct CancelAfter
            {
                Answer answer;
                std::atomic<bool> cancel{ false };
            } state;
            std::thread canceller([&] {
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
                state.cancel.store(true);
            });
            const auto started = std::chrono::steady_clock::now();
            const auto result = hsm_collector_server_get(
                collector.value, path, 1024,
                [](int32_t, const char*, size_t, void* user_data) { ++static_cast<CancelAfter*>(user_data)->answer.calls; },
                [](void* user_data) -> bool { return static_cast<CancelAfter*>(user_data)->cancel.load(); },
                &state);
            canceller.join();
            const auto took = std::chrono::steady_clock::now() - started;
            Require(result == HSM_RESULT_INTERNAL_ERROR, "a cancelled GET is a failed transfer");
            Require(state.answer.calls == 0, "with no answer");
            Require(took < std::chrono::seconds(5), "and it ends within about a second of the check, not at the 30 s timeout");
        }
        {
            // Nothing listens on port 1.
            CollectorHandle collector = make(1);
            Answer answer;
            Require(hsm_collector_server_get(collector.value, path, 1024, on_response, nullptr, &answer) == HSM_RESULT_INTERNAL_ERROR, "no server is a failed transfer");
            const std::string error = hsm_collector_last_error(collector.value);
            Require(error.find("GET /api/agent/log-configuration failed") != std::string::npos && error.find("platform") == std::string::npos,
                    ("the error names the path without its query, got: " + error).c_str());
        }
    }

    // #1165: a sensor created BEFORE Start is registered on the server — the collector POSTs a wire
    // AddOrUpdate batch to /commands at Start (the server discriminates on "Type":0 == Command
    // .AddOrUpdateSensor). Without this the server never learns the sensor exists.
    void NativeHttpRegistersSensorsOnStart()
    {
        hsm::test::HttpCaptureServer server(200);

        hsm_collector_options_t options{};
        options.access_key = "reg-key";
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "reg-client";
        options.allow_plaintext_transport = true;
        options.package_collect_period_ms = 20;

        CollectorHandle collector = CreateCollector(options);
        hsm_collector_test_install_http_sender(collector.value);

        // Created BEFORE Start, so it is in the Start registration snapshot. No value is added, so the
        // only POST the capture server sees is the registration to /commands.
        SensorHandle sensor = CreateIntSensor(collector.value, "reg/int");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        for (int i = 0; i < 400 && !server.Request().received.load(std::memory_order_acquire); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));

        const auto& request = server.Request();
        Require(request.received.load(std::memory_order_acquire), "the capture server must have received the registration POST");
        Require(request.method == "POST", "registration method must be POST");
        Require(request.path == "/api/sensors/commands", "registration must route to /commands");
        Contains(request.headers, "Key: reg-key");
        Require(!request.body.empty() && request.body.front() == '[' && request.body.back() == ']', "registration body must be a JSON array");
        Contains(request.body, "\"Type\":0");       // Command.AddOrUpdateSensor discriminator
        Contains(request.body, "\"SensorType\":1"); // Int
        Contains(request.body, "\"Path\":\"reg/int\"");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
    }

    // A log sink both the Start thread and the worker may write to (a retried registration logs
    // from the worker), so it takes a lock. Declare it before the collector, which must not outlive it.
    struct LockedLogs
    {
        std::mutex mutex;
        std::vector<std::pair<hsm_log_level_t, std::string>> entries;

        std::vector<std::pair<hsm_log_level_t, std::string>> Snapshot()
        {
            std::lock_guard<std::mutex> guard(mutex);
            return entries;
        }
    };

    void CaptureLockedLogs(hsm_collector_t* collector, LockedLogs& sink)
    {
        hsm_collector_set_logger(
            collector,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                auto* target = static_cast<LockedLogs*>(user_data);
                std::lock_guard<std::mutex> guard(target->mutex);
                target->entries.emplace_back(level, message);
            },
            &sink);
    }

    // A registration POST that gets a non-2xx response must log the HTTP status for diagnosis (parity
    // with the value send-fail log), and the Start batch keeps the "on connect" label — never the
    // stale "on Start". Every /commands post fails here; since #1515 the batch is retried, so the
    // server must keep answering (a one-shot capture server would leave the retry hanging).
    void NativeHttpRegistrationFailureLogsStatus()
    {
        hsm::test::HttpRecordingServer server;
        server.FailNext("/api/sensors/commands", 1000);

        LockedLogs sink;

        hsm_collector_options_t options{};
        options.access_key = "reg-key";
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.client_name = "reg-client";
        options.allow_plaintext_transport = true;
        options.package_collect_period_ms = 20;

        CollectorHandle collector = CreateCollector(options);
        CaptureLockedLogs(collector.value, sink);
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "reg/int");

        // Registration is POSTed synchronously during Start, so the failure is logged by the time
        // start() returns.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        const auto logs = sink.Snapshot(); // the worker is joined by Stop
        const auto error_has = [&](const std::string& needle) {
            for (const auto& entry : logs)
                if (entry.first == HSM_LOG_LEVEL_ERROR && entry.second.find(needle) != std::string::npos)
                    return true;
            return false;
        };
        Require(error_has("Failed to register"), "a failed registration must log an error");
        Require(error_has("HTTP 502"), "the registration failure must carry the HTTP status code");
        Require(error_has("on connect"), "the Start batch failure keeps the 'on connect' label");
        for (const auto& entry : logs)
            Require(entry.second.find("on Start") == std::string::npos, "the stale 'on Start' label must be gone");
    }

    // --- #1432: the stop drain on the real HTTP transport ---

    using StopDrainLogs = std::vector<std::pair<hsm_log_level_t, std::string>>;

    // Plaintext options against a local recording server. A long collect period keeps the worker
    // idle, so every value added while running reaches the server ONLY through the stop drain.
    hsm_collector_options_t StopDrainOptions(int port, int32_t collect_period_ms)
    {
        hsm_collector_options_t options{};
        options.access_key = "drain-key";
        options.server_address = "http://127.0.0.1";
        options.port = port;
        options.client_name = "drain-client";
        options.allow_plaintext_transport = true;
        options.max_values_in_package = 50;
        options.package_collect_period_ms = collect_period_ms;
        return options;
    }

    void CaptureStopDrainLogs(hsm_collector_t* collector, StopDrainLogs& logs)
    {
        hsm_collector_set_logger(
            collector,
            [](hsm_log_level_t level, const char* message, void* user_data) {
                static_cast<StopDrainLogs*>(user_data)->emplace_back(level, message);
            },
            &logs);
    }

    bool ServerReceivedValue(const hsm::test::HttpRecordingServer& server, int value)
    {
        const std::string needle = "\"Value\":" + std::to_string(value) + ",";
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/list" && request.body.find(needle) != std::string::npos)
                return true;
        return false;
    }

    void RequireNoStopDrop(const StopDrainLogs& logs)
    {
        for (const auto& entry : logs)
            Require(entry.second.find("Collector stop dropped") == std::string::npos,
                    ("a healthy server must not see a stop drop: " + entry.second).c_str());
    }

    // Values queued at Stop must reach a healthy server: the Cancel() that interrupts a hung
    // in-flight send must not leave the transport cancelled for the drain that follows.
    void NativeHttpStopDrainDeliversToHealthyServer()
    {
        hsm::test::HttpRecordingServer server;
        StopDrainLogs logs;

        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 60000));
        CaptureStopDrainLogs(collector.value, logs);
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "drain/int");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        for (int value = 101; value <= 105; ++value)
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        Require(server.CountPath("/api/sensors/list") == 0, "the idle worker must not have sent yet (drain-only delivery)");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

        for (int value = 101; value <= 105; ++value)
            Require(ServerReceivedValue(server, value), ("the stop drain must deliver value " + std::to_string(value)).c_str());
        RequireNoStopDrop(logs);
    }

    // A server that accepts the POST and never answers must not hold Stop past the bounded budget:
    // the in-flight send is cancelled, and the drain's retry of it is capped at the stop-flush
    // budget (min(max(RequestTimeout, 1 s), 5 s) — managed DataProcessor parity), not the 30 s
    // request timeout.
    // Drives a collector against a server that accepts the POST and never answers, then times the
    // given shutdown call. Returns its wall-clock duration in ms.
    int64_t TimeShutdownAgainstHungServer(const std::function<void(hsm_collector_t*)>& shutdown)
    {
        hsm::test::HttpRecordingServer server("/api/sensors/list");

        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "drain/int");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_sensor_add_int(sensor.value, 7, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add int value failed");

        // Barrier: the worker's POST is in flight against the hung server.
        for (int i = 0; i < 400 && server.CountPath("/api/sensors/list") == 0; ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        Require(server.CountPath("/api/sensors/list") >= 1, "the worker must have a POST in flight");

        const auto started = std::chrono::steady_clock::now();
        shutdown(collector.value);
        return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();
    }

    void NativeHttpStopIsBoundedAgainstHungServer()
    {
        const auto elapsed_ms = TimeShutdownAgainstHungServer([](hsm_collector_t* collector) {
            Require(hsm_collector_stop(collector) == HSM_RESULT_OK, "collector stop failed");
        });

        // 5 s graceful drain budget + libcurl's abort latency (the xfer callback runs about once a
        // second while idle) + CI slack; far below the 30 s request timeout an unbounded drain would
        // take.
        Require(elapsed_ms < 9000, ("Stop against a hung server must stay bounded, took " + std::to_string(elapsed_ms) + " ms").c_str());
    }

    // Terminal dispose gets the SHORTER budget — min(graceful, 1 s), mirroring managed
    // ShutdownMode.TerminalDispose: a disposing host (the agent's self-update restart) must not wait
    // the graceful ceiling for a hung server.
    void NativeHttpDisposeIsBoundedAgainstHungServer()
    {
        const auto elapsed_ms = TimeShutdownAgainstHungServer([](hsm_collector_t* collector) {
            hsm_collector_dispose(collector);
            Require(hsm_collector_status(collector) == HSM_COLLECTOR_STATUS_DISPOSED, "dispose must end in Disposed");
        });

        // 1 s terminal budget + abort latency + CI slack, and strictly tighter than the graceful
        // bound asserted above.
        Require(elapsed_ms < 5000,
                ("Dispose against a hung server must use the terminal budget, took " + std::to_string(elapsed_ms) + " ms").c_str());
    }

    // Stop -> Start -> Stop: each drain delivers, and the restart's /commands registration is not
    // sent through a transport still cancelled by the previous Stop.
    void NativeHttpStopStartStopDelivers()
    {
        hsm::test::HttpRecordingServer server;
        StopDrainLogs logs;

        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 60000));
        CaptureStopDrainLogs(collector.value, logs);
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "drain/int");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "first start failed");
        Require(hsm_sensor_add_int(sensor.value, 201, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 201 failed");
        Require(hsm_sensor_add_int(sensor.value, 202, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 202 failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "first stop failed");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "second start failed");
        Require(hsm_sensor_add_int(sensor.value, 203, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 203 failed");
        Require(hsm_sensor_add_int(sensor.value, 204, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 204 failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");

        for (const auto& entry : logs)
            Require(entry.second.find("Failed to register") == std::string::npos,
                    ("the restart registration must not fail: " + entry.second).c_str());
        Require(server.CountPath("/api/sensors/commands") == 2, "both Starts must register on the server");
        for (int value = 201; value <= 204; ++value)
            Require(ServerReceivedValue(server, value), ("each stop drain must deliver value " + std::to_string(value)).c_str());
        RequireNoStopDrop(logs);
    }

    // An instant alert on "Value > 42" with a notification — enough to recognize in a payload.
    hsm_alert_t* RuntimeTestAlert(hsm_collector_t* collector)
    {
        hsm_alert_t* alert = nullptr;
        Require(hsm_collector_create_alert(collector, HSM_ALERT_KIND_INSTANT, &alert) == HSM_RESULT_OK, "alert create");
        hsm_alert_add_condition(alert, HSM_ALERT_COMBINATION_AND, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_GREATER_THAN, HSM_ALERT_TARGET_CONST, "42");
        hsm_alert_set_notification(alert, "runtime-spike", HSM_ALERT_DESTINATION_FROM_PARENT);
        return alert;
    }

    // Index of the first recorded request to `path` whose body holds every needle; -1 if none.
    long FirstRequestWith(const hsm::test::HttpRecordingServer& server, const std::string& path,
                          const std::vector<std::string>& needles)
    {
        const auto requests = server.Requests();
        for (size_t i = 0; i < requests.size(); ++i)
        {
            if (requests[i].path != path)
                continue;
            bool all = true;
            for (const auto& needle : needles)
                all = all && requests[i].body.find(needle) != std::string::npos;
            if (all)
                return static_cast<long>(i);
        }
        return -1;
    }

    long WaitForRequestWith(const hsm::test::HttpRecordingServer& server, const std::string& path,
                            const std::vector<std::string>& needles)
    {
        for (int attempt = 0; attempt < 500; ++attempt)
        {
            const long index = FirstRequestWith(server, path, needles);
            if (index >= 0)
                return index;
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        return -1;
    }

    // #1416: a sensor created while the collector runs is registered on the server — the Start
    // batch has already gone — with the alerts attached right after its create call, and before
    // its first value. (Before 0.9.1 the public create paths only recorded it locally.)
    void NativeHttpRegistersSensorsCreatedWhileRunning()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "runtime/int");
        Require(hsm_sensor_attach_alert(sensor.value, RuntimeTestAlert(collector.value)) == HSM_RESULT_OK,
                "attaching an alert while running must be accepted");
        Require(hsm_sensor_add_int(sensor.value, 301, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 301 failed");

        const long registration = WaitForRequestWith(
            server, "/api/sensors/commands", { "\"Path\":\"runtime/int\"", "runtime-spike" });
        Require(registration >= 0, "the runtime sensor must be registered on the server with its alert");
        long value = -1;
        for (int attempt = 0; attempt < 500 && value < 0; ++attempt)
        {
            value = FirstRequestWith(server, "/api/sensors/list", { "\"Value\":301," });
            if (value < 0)
                std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        Require(value >= 0, "the value must be delivered");
        Require(FirstRequestWith(server, "/api/sensors/commands", { "\"Path\":\"runtime/int\"" }) < value,
                "the registration must reach the server before the sensor's first value");

        // The recorded registration for this run is one entry, carrying the alert.
        Require(hsm_collector_registration_count(collector.value) == 1, "one recorded registration");
        const char* json = nullptr;
        Require(hsm_collector_get_registration_json(collector.value, 0, &json) == HSM_RESULT_OK && json != nullptr,
                "registration readable");
        Require(std::string(json).find("runtime-spike") != std::string::npos, "the recorded registration carries the alert");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // #1515: a server restarting behind its reverse proxy answers the Start batch 502. The batch
    // goes again on the worker's cycle (the managed command queue re-enqueues a failed package and
    // re-sends it after PackageCollectPeriod) until it lands, the failure and the recovery are both
    // logged, and a landed registration is not posted again.
    void NativeHttpConnectRegistrationIsRetriedAfter5xx()
    {
        hsm::test::HttpRecordingServer server;
        server.FailNext("/api/sensors/commands", 2);
        LockedLogs sink;

        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        CaptureLockedLogs(collector.value, sink);
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "connect/retried");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        const auto logged = [&](hsm_log_level_t level, const std::string& needle) {
            for (const auto& entry : sink.Snapshot())
                if (entry.first == level && entry.second.find(needle) != std::string::npos)
                    return true;
            return false;
        };
        // Wait for the recovery line, not for a time window: it is logged after the accepted post
        // marked the sensor posted. Stop's drain then flushes the registration queue once more, so a
        // landed registration that was wrongly queued again would show up as a fourth post (#1528).
        for (int i = 0; i < 500 && !logged(HSM_LOG_LEVEL_INFO, "after an earlier failed attempt."); ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        size_t carrying = 0;
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands" && request.body.find("\"Path\":\"connect/retried\"") != std::string::npos)
                ++carrying;
        Require(carrying == 3,
                ("two 502s and one accepted post carry the sensor, and it is not posted again; saw " + std::to_string(carrying)).c_str());
        Require(server.CountPath("/api/sensors/commands") >= 3, "every registration post reaches the server");

        Require(logged(HSM_LOG_LEVEL_ERROR, "Failed to register sensor connect/retried on connect: HTTP 502; retrying"),
                "the connect failure is logged with its status and the retry");
        Require(logged(HSM_LOG_LEVEL_INFO, "Registered 1 sensor(s) after an earlier failed attempt."),
                "the landed retry is logged");
    }

    // #1528: the recovery line counts only the registrations that were actually retried. A runtime
    // registration that shares the flush with a retry, or follows a retry another path already
    // landed, is not credited with a recovery. A 60 s collect period keeps the worker idle, so every
    // flush here is a Stop drain: deterministic, no time window.
    void NativeHttpRecoveryLogCreditsOnlyRetriedRegistrations()
    {
        hsm::test::HttpRecordingServer server;
        LockedLogs sink;
        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 60000));
        CaptureLockedLogs(collector.value, sink);
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle old_sensor = CreateIntSensor(collector.value, "credit/old");
        const auto recoveries = [&]() {
            std::vector<std::string> lines;
            for (const auto& entry : sink.Snapshot())
                if (entry.first == HSM_LOG_LEVEL_INFO && entry.second.find("after an earlier failed attempt.") != std::string::npos)
                    lines.push_back(entry.second);
            return lines;
        };

        // The Start batch and the Stop drain's retry both get a 502: the sensor stays queued for a
        // retry. The next Start batch lands it, so the queued retry is no longer due.
        server.FailNext("/api/sensors/commands", 2);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "first start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "first stop failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "second start failed");
        Require(server.CountPath("/api/sensors/commands") == 3, "two 502s, then the second Start batch lands");

        // An unrelated runtime registration shares the next flush with the stale retry entry.
        SensorHandle runtime_sensor = CreateIntSensor(collector.value, "credit/runtime");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");
        Require(FirstRequestWith(server, "/api/sensors/commands", { "\"Path\":\"credit/runtime\"" }) >= 0,
                "the runtime sensor is registered by the Stop drain");
        Require(recoveries().empty(), "a registration that never failed must not be announced as a recovery");

        // A failed Start batch (two sensors) and a runtime sensor land in one flush: only the two
        // retried registrations are counted.
        server.FailNext("/api/sensors/commands", 1);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "third start failed");
        SensorHandle late_sensor = CreateIntSensor(collector.value, "credit/late");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "third stop failed");
        Require(FirstRequestWith(server, "/api/sensors/commands",
                                 { "\"Path\":\"credit/old\"", "\"Path\":\"credit/runtime\"", "\"Path\":\"credit/late\"" }) >= 0,
                "the retried batch and the runtime sensor are posted together");
        const auto lines = recoveries();
        Require(lines.size() == 1, "one recovery line");
        Require(lines.front().find("Registered 2 sensor(s) after an earlier failed attempt.") != std::string::npos,
                ("the recovery counts the two retried sensors only: " + lines.front()).c_str());
    }

    // A restart re-registers every sensor, including those the previous run already registered. A
    // 502 on that batch must still be retried, though the sensors' registrations are unchanged.
    void NativeHttpRestartRegistrationIsRetriedAfter5xx()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "restart/retried");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "first start failed");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "first stop failed");
        Require(server.CountPath("/api/sensors/commands") == 1, "the first run registers once");

        server.FailNext("/api/sensors/commands", 1);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "second start failed");
        for (int i = 0; i < 500 && server.CountPath("/api/sensors/commands") < 3; ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");

        Require(server.CountPath("/api/sensors/commands") == 3, "the restart's 502 batch is posted again and lands");
    }

    // A runtime registration the server answers with a 4xx is not retried every cycle — it would
    // repeat forever (a 5xx or no response is retried, see above). The sensor's values still flow.
    void NativeHttpRejectedRuntimeRegistrationIsNotRetried()
    {
        hsm::test::HttpRecordingServer server({}, "/api/sensors/commands");
        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "runtime/rejected");
        Require(hsm_sensor_add_int(sensor.value, 401, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add 401 failed");
        Require(WaitForRequestWith(server, "/api/sensors/list", { "\"Value\":401," }) >= 0, "the value is still delivered");
        // Ten more worker cycles: the rejected registration must not be posted again.
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(server.CountPath("/api/sensors/commands") == 1, "a rejected registration is posted once");
    }

    // An alert attached AFTER the runtime registration went out re-registers the sensor, so the
    // server still ends with the alert.
    void NativeHttpAlertAttachedAfterRuntimeRegistrationReRegisters()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(StopDrainOptions(server.Port(), 20));
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        SensorHandle sensor = CreateIntSensor(collector.value, "runtime/late-alert");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Path\":\"runtime/late-alert\"" }) >= 0,
                "the runtime sensor must be registered");
        Require(FirstRequestWith(server, "/api/sensors/commands", { "runtime-spike" }) < 0,
                "no alert yet");

        Require(hsm_sensor_attach_alert(sensor.value, RuntimeTestAlert(collector.value)) == HSM_RESULT_OK, "attach");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Path\":\"runtime/late-alert\"", "runtime-spike" }) >= 0,
                "the late alert must re-register the sensor");

        // A changed description re-registers the same way (0.10.0).
        Require(hsm_sensor_set_description(sensor.value, "limit-2048") == HSM_RESULT_OK, "set description");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Path\":\"runtime/late-alert\"", "limit-2048" }) >= 0,
                "the new description must re-register the sensor");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        // Exactly one runtime registration and two re-registrations: a posted, unchanged
        // registration is never sent again.
        Require(server.CountPath("/api/sensors/commands") == 3, "one runtime registration and two re-registrations");
    }

    // ---- A module's log folder (#2118 part 4) -----------------------------------------------------

    hsm_collector_options_t LogFolderOptions(int port)
    {
        auto options = StopDrainOptions(port, 20);
        options.computer_name = "host-a";
        options.module = "Api";
        return options;
    }

    size_t LogsCount(LockedLogs& sink, const std::string& needle)
    {
        size_t count = 0;
        for (const auto& entry : sink.Snapshot())
            if (entry.second.find(needle) != std::string::npos)
                ++count;
        return count;
    }

    size_t LogFolderPosts(const hsm::test::HttpRecordingServer& server)
    {
        size_t count = 0;
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands" && request.body.find("\"Type\":1") != std::string::npos)
                ++count;
        return count;
    }

    bool LogsContain(LockedLogs& sink, hsm_log_level_t level, const std::vector<std::string>& needles)
    {
        for (const auto& entry : sink.Snapshot())
        {
            if (entry.first != level)
                continue;
            bool all = true;
            for (const auto& needle : needles)
                all = all && entry.second.find(needle) != std::string::npos;
            if (all)
                return true;
        }
        return false;
    }

    // The folder of a module other than the collector's, with and without a host of its own: the report
    // names them, the sensors stay where they were.
    void NativeHttpLogFolderOfAnotherModule()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/int");
        Require(hsm_collector_report_log_folder_for(collector.value, "host-b", "agent", "/var/log/agent") == HSM_RESULT_OK, "report before Start");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"ComputerName\":\"host-b\",\"Module\":\"agent\",\"Folder\":\"/var/log/agent\"" }) >= 0,
                "the report names the given host and module");
        Require(FirstRequestWith(server, "/api/sensors/commands", { "\"Path\":\"host-a/Api/folder/int\"" }) >= 0, "the sensors keep the collector's own");

        Require(hsm_collector_report_log_folder_for(collector.value, nullptr, nullptr, "/var/log/api") == HSM_RESULT_OK, "report of its own");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\"" }) >= 0,
                "what is not given is the collector's own");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // Start posts the registration batch, then the log folder in a request of its own, in the wire
    // format; a folder reported while running goes at once, again alone.
    void NativeHttpLogFolderReportGoesAloneAfterRegistrations()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        hsm_collector_test_install_http_sender(collector.value);
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/int");
        Require(hsm_collector_report_log_folder(collector.value, "D:\\Logs\\Api") == HSM_RESULT_OK, "report before Start");
        Require(server.Requests().empty(), "a report while stopped sends nothing");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        const long folder = WaitForRequestWith(server, "/api/sensors/commands", { "\"Type\":1" });
        Require(folder >= 0, "Start must post the log folder");
        const long registration = FirstRequestWith(server, "/api/sensors/commands", { "\"Path\":\"host-a/Api/folder/int\"" });
        Require(registration >= 0 && registration < folder, "the registration batch goes first");

        const auto requests = server.Requests();
        Require(requests[static_cast<size_t>(registration)].body.find("\"Type\":1") == std::string::npos,
                "the registrations must not share a body with the log folder");
        const std::string expected =
            "[{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"D:\\\\Logs\\\\Api\",\"Key\":null,\"Path\":\"host-a/Api\"}]";
        Require(requests[static_cast<size_t>(folder)].body == expected,
                ("the log folder goes alone, in the wire format: " + requests[static_cast<size_t>(folder)].body).c_str());

        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api-2") == HSM_RESULT_OK, "report while running");
        const long second = WaitForRequestWith(server, "/api/sensors/commands", { "\"Folder\":\"/var/log/api-2\"" });
        Require(second > folder, "a folder reported while running goes at once");
        Require(server.Requests()[static_cast<size_t>(second)].body.find("\"Type\":0") == std::string::npos, "alone again");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(LogFolderPosts(server) == 2, "a delivered folder is not posted again");
        Require(hsm_collector_log_folder_report_count(collector.value) == 2, "both reports are recorded");
    }

    // A server that predates the command answers 400 (from HSMServer 3.43.0 on): final (posted once,
    // logged as an error naming the status), and the registrations, which went in their own request, are
    // not touched. A 200 whose per-path errors name the module's node is logged too, and not retried either.
    void NativeHttpLogFolderRefusalIsFinalAndLogged()
    {
        hsm::test::HttpRecordingServer server;
        server.AnswerBodyContaining("\"Type\":1", 400, -1);
        LockedLogs sink;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        CaptureLockedLogs(collector.value, sink);
        hsm_collector_test_install_http_sender(collector.value);
        hsm_collector_test_set_log_folder_retry(collector.value, 20, 40);
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/kept");
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api") == HSM_RESULT_OK, "report");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Type\":1" }) >= 0, "the folder is posted");
        // Ten more cycles: a refused report is not posted again.
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        SensorHandle runtime = CreateIntSensor(collector.value, "folder/runtime");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Path\":\"host-a/Api/folder/runtime\"" }) >= 0,
                "registrations keep going");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        Require(LogFolderPosts(server) == 1, "a log folder answered 400 is posted once");
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands" && request.body.find("\"Type\":0") != std::string::npos)
                Require(request.status == 200, "the registrations are answered on their own");
        Require(LogsContain(sink, HSM_LOG_LEVEL_ERROR, { "log folder report of host-a/Api", "HTTP 400", "predates log folder reports" }),
                "the refusal is logged as an error naming the status");

        // A 200 that refuses the node by path: final, said once, in the words of the managed collector.
        server.AnswerBodyContaining("\"Type\":1", 200, -1, "{\"host-a/Api\":\"the product has no such module\"}");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
        Require(WaitUntilFor([&] { return LogFolderPosts(server) == 2; }, 10000), "the restart posts the folder again");
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");
        Require(LogFolderPosts(server) == 2, "a folder the server refused by path is not posted again");
        Require(LogsContain(sink, HSM_LOG_LEVEL_ERROR, { "The server refused the log folder report of host-a/Api: the product has no such module" }),
                "the per-path refusal is logged");
        Require(LogsCount(sink, "the product has no such module") == 1, "the per-path refusal is one line");
    }

    // What the report relies on: a cancelled request says whether anything of it may have left.
    void NativeTransportsSayWhetherACancelledRequestLeft()
    {
        {
            hsm::test::HttpKeepAliveServer server;
            hsm::http::HttpTransport transport(5000, /*verify_peer=*/false);
            transport.Cancel();
            const auto refused = transport.Post("http://127.0.0.1:" + std::to_string(server.Port()) + "/api/sensors/commands", "[1]", {});
            Require(!refused.transport_ok && refused.cancelled_unsent, "a POST started after Cancel() has not left");
            Require(server.Requests().empty(), "and the server got nothing");
        }

        if (!WsAvailable("native_transports_say_whether_a_cancelled_request_left"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        hsm::http::SessionTransport transport(SessionTransportOptions(server));
        transport.Start();
        Require(WaitUntilFor([&] { return transport.IsUp(); }, 10000), "the session must come up");

        server.StaySilent(true);
        hsm::http::SessionResult left;
        std::thread waiting([&] { left = transport.Request("commands", "[1]", 30000); });
        const bool arrived = WaitUntilFor([&] { return SessionFrames(server, { "[1]" }) == 1; }, 10000);
        transport.Cancel();
        waiting.join();
        Require(arrived, "the frame must arrive");
        Require(!left.acked && !left.cancelled_unsent, "a frame that was written may have left");

        const auto refused = transport.Request("commands", "[2]", 5000);
        Require(!refused.acked && refused.cancelled_unsent, "a request made after Cancel() has not left");
        transport.ResetCancel();
        transport.Stop(1000);
        Require(SessionFrames(server, { "[2]" }) == 0, "and the server got nothing");
    }

    // A report called right before a stop arrives once: the stop cuts its attempt, and one it cut before the
    // frame was given to the connection counts as none, so the stop drain makes it. The pauses only move the
    // stop over that window (the session thread takes a frame within its poll of 50 ms); every one must pass.
    void NativeSessionLogFolderReportRightBeforeAStopArrivesOnce()
    {
        if (!WsAvailable("native_session_log_folder_report_right_before_a_stop_arrives_once"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        auto options = SessionCollectorOptions(server);
        options.computer_name = "host-a";
        options.module = "Api";
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/first");

        std::string previous;
        for (int round = 0; round < 30; ++round)
        {
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
            // The session is up and idle: the Start registered the sensor, or sent the folder it keeps.
            if (previous.empty())
                Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "folder/first" }) >= 1; }, 15000), "the registration");
            else
                Require(WaitUntilFor([&] { return SessionFrames(server, { previous.c_str() }) == 2; }, 15000), "a Start sends the folder that is kept");

            const std::string folder = "/var/log/round-" + std::to_string(round);
            previous = "\"Folder\":\"" + folder + "\"";
            Require(hsm_collector_report_log_folder(collector.value, folder.c_str()) == HSM_RESULT_OK, "report");
            std::this_thread::sleep_for(std::chrono::milliseconds(round));
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");

            const size_t sent = SessionFrames(server, { previous.c_str() });
            Require(sent == 1, ("round " + std::to_string(round) + ": a report right before a stop must arrive once, got " + std::to_string(sent)).c_str());
        }
    }

    // Reports a new folder from the Starting callback of every Start, which Start raises before it has made the
    // session and posted the registrations, and gives a thread launched too early the time to show.
    struct ReportWhileStarting
    {
        hsm_collector_t* collector = nullptr;
        int starts = 0;
        hsm_result_t result = HSM_RESULT_OK;

        static std::string Folder(int start) { return "/var/log/start-" + std::to_string(start); }

        static void OnStatus(hsm_collector_status_t status, void* user_data)
        {
            auto* self = static_cast<ReportWhileStarting*>(user_data);
            if (status != HSM_COLLECTOR_STATUS_STARTING)
                return;
            const auto result = hsm_collector_report_log_folder(self->collector, Folder(++self->starts).c_str());
            if (result != HSM_RESULT_OK)
                self->result = result;
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    };

    // A report made while the collector starts is launched by that Start, once the session of the run exists. Run
    // under ThreadSanitizer: the report's thread must not read the session while Start makes it. The restart has a
    // folder already and the session of the run before: the new folder goes, once, and the old one does not.
    void NativeSessionLogFolderReportFromTheStartingCallbackArrivesOnce()
    {
        if (!WsAvailable("native_session_log_folder_report_from_the_starting_callback_arrives_once"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        auto options = SessionCollectorOptions(server);
        options.computer_name = "host-a";
        options.module = "Api";
        ReportWhileStarting reporter;
        CollectorHandle collector = CreateCollector(options);
        reporter.collector = collector.value;
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        Require(hsm_collector_add_lifecycle_listener(collector.value, &ReportWhileStarting::OnStatus, &reporter) == HSM_RESULT_OK, "the listener must be added");
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/starting");

        for (int start = 1; start <= 3; ++start)
        {
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
            const std::string folder = "\"Folder\":\"" + ReportWhileStarting::Folder(start) + "\"";
            Require(WaitUntilFor([&] { return SessionFrames(server, { folder.c_str() }) >= 1; }, 20000), "the folder reported while starting must arrive");
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
            Require(reporter.result == HSM_RESULT_OK, "a report while starting must be accepted");
            Require(SessionFrames(server, { "\"Folder\":" }) == static_cast<size_t>(start), "every start sends one report, the folder of its callback");
        }
    }

    // Reports from another thread at every moment of a start and a stop. Run under ThreadSanitizer, like the case
    // above; what it asserts itself is that nothing is refused or hangs and that a report still arrives, once.
    void NativeSessionLogFolderReportsFromAnotherThreadWhileStartingAndStopping()
    {
        if (!WsAvailable("native_session_log_folder_reports_from_another_thread_while_starting_and_stopping"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        auto options = SessionCollectorOptions(server);
        options.computer_name = "host-a";
        options.module = "Api";
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/threads");

        std::atomic<bool> done{ false };
        std::atomic<int> refused{ 0 };
        std::thread reporting([&] {
            for (int i = 0; !done.load(); ++i)
            {
                if (hsm_collector_report_log_folder(collector.value, ("/var/log/loop-" + std::to_string(i)).c_str()) != HSM_RESULT_OK)
                    refused.fetch_add(1);
                std::this_thread::sleep_for(std::chrono::microseconds(200));
            }
        });

        bool cycled = true;
        for (int i = 0; i < 20 && cycled; ++i)
        {
            cycled = hsm_collector_start(collector.value) == HSM_RESULT_OK;
            std::this_thread::sleep_for(std::chrono::milliseconds(i % 4 * 10));
            cycled = hsm_collector_stop(collector.value) == HSM_RESULT_OK && cycled;
        }
        done.store(true);
        reporting.join();
        Require(cycled, "every start and stop must succeed");
        Require(refused.load() == 0, "no report may be refused");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/last") == HSM_RESULT_OK, "report");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"Folder\":\"/var/log/last\"" }) >= 1; }, 20000), "the last report must arrive");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
        Require(SessionFrames(server, { "\"Folder\":\"/var/log/last\"" }) == 1, "the last report must arrive once");
    }

    // Over HTTP the registrations are posted by Start itself: a report made while starting goes after them.
    void NativeHttpLogFolderReportFromTheStartingCallbackGoesAfterTheRegistrations()
    {
        hsm::test::HttpRecordingServer server;
        ReportWhileStarting reporter;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        reporter.collector = collector.value;
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_add_lifecycle_listener(collector.value, &ReportWhileStarting::OnStatus, &reporter) == HSM_RESULT_OK, "the listener must be added");
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/starting");

        for (int start = 1; start <= 2; ++start)
        {
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
            Require(WaitUntilFor([&] { return LogFolderPosts(server) >= static_cast<size_t>(start); }, 10000), "the folder is posted");
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        }

        Require(reporter.result == HSM_RESULT_OK, "a report while starting must be accepted");
        std::string order;
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands")
                order += request.body.find("\"Type\":1") != std::string::npos ? "F" : "R";
        Require(order == "RFRF", ("registrations first, then one folder, at every start; got " + order).c_str());
    }

    // After a 5xx the report is sent again until the server takes it, said once; the registrations are
    // posted once.
    void NativeHttpLogFolderIsRetriedAfter5xx(int status)
    {
        hsm::test::HttpRecordingServer server;
        server.AnswerBodyContaining("\"Type\":1", status, 2);
        LockedLogs sink;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        CaptureLockedLogs(collector.value, sink);
        hsm_collector_test_install_http_sender(collector.value);
        hsm_collector_test_set_log_folder_retry(collector.value, 20, 40);
        SensorHandle sensor = CreateIntSensor(collector.value, "folder/retried");
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api") == HSM_RESULT_OK, "report");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitUntilFor([&] { return LogFolderPosts(server) >= 3; }, 10000), "two 5xx, then the folder lands");
        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        Require(LogFolderPosts(server) == 3, "posted until accepted, then never again");
        std::vector<int> folder_statuses;
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands" && request.body.find("\"Type\":1") != std::string::npos)
                folder_statuses.push_back(request.status);
        Require(folder_statuses == std::vector<int>({ status, status, 200 }), "two 5xx, then a 200");
        size_t registrations = 0;
        for (const auto& request : server.Requests())
            if (request.body.find("\"Path\":\"host-a/Api/folder/retried\"") != std::string::npos)
                ++registrations;
        Require(registrations == 1, "the registration is posted once");
        Require(LogsContain(sink, HSM_LOG_LEVEL_ERROR,
                            { "The server did not take the log folder report of host-a/Api: HTTP " + std::to_string(status) + ". It is sent again" }),
                "the 5xx is logged with the retry");
        Require(LogsCount(sink, "log folder report") == 1, "two failures with one status are one line");
    }

    // A report the server never answers holds nothing: it waits on a thread of its own, so values and
    // registrations go on meanwhile, and a stop cuts it.
    void NativeHttpUnansweredLogFolderHoldsNothing()
    {
        hsm::test::HttpRecordingServer server;
        server.AnswerBodyContaining("\"Type\":1", 0, -1);
        auto options = LogFolderOptions(server.Port());
        options.request_timeout_ms = 120000; // far beyond every wait of this test
        CollectorHandle collector = CreateCollector(options);
        hsm_collector_test_install_http_sender(collector.value);
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api") == HSM_RESULT_OK, "report");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Type\":1" }) >= 0, "the folder is posted");

        SensorHandle sensor = CreateIntSensor(collector.value, "folder/meanwhile");
        Require(WaitForRequestWith(server, "/api/sensors/commands", { "\"Path\":\"host-a/Api/folder/meanwhile\"" }) >= 0,
                "a registration goes while the report waits for its answer");
        Require(hsm_sensor_add_int(sensor.value, 7, HSM_SENSOR_STATUS_OK, "meanwhile") == HSM_RESULT_OK, "value");
        Require(WaitForRequestWith(server, "/api/sensors/list", { "\"Comment\":\"meanwhile\"" }) >= 0,
                "a value goes while the report waits for its answer");

        const auto before = std::chrono::steady_clock::now();
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        Require(std::chrono::steady_clock::now() - before < std::chrono::seconds(60), "the stop does not wait for the answer");
    }

    // The report of the stop drain that the server does not take (a 503, or no answer within what is left of the
    // stop): logged once, and the line says that the next Start sends the folder again, in the managed
    // collector's words, not that it is retried; the next Start does.
    void NativeHttpLogFolderNotTakenInTheStopDrainWaitsForTheNextStart()
    {
        for (const int status : { 503, 0 })
        {
            hsm::test::HttpRecordingServer server;
            server.AnswerBodyContaining("\"Type\":1", status, 1);
            LockedLogs sink;
            auto options = LogFolderOptions(server.Port());
            options.request_timeout_ms = 1000;
            CollectorHandle collector = CreateCollector(options);
            CaptureLockedLogs(collector.value, sink);
            hsm_collector_test_install_http_sender(collector.value);
            hsm_collector_test_hold_log_folder_report(collector.value);

            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
            Require(hsm_collector_report_log_folder(collector.value, "/var/log/api") == HSM_RESULT_OK, "report");
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

            Require(LogFolderPosts(server) == 1, "the stop drain posts the report once");
            Require(LogsCount(sink, "did not take the log folder report") == 1, "the failure is one line");
            Require(LogsContain(sink, HSM_LOG_LEVEL_ERROR,
                                { "The server did not take the log folder report of host-a/Api: ", status == 0 ? "no answer" : "HTTP 503. ",
                                  ". It is sent again at the next Start; HSMServer before 3.43.0 never takes it." }),
                    "the line names the next Start");
            Require(LogsCount(sink, "ever more rarely") == 0, "and no retry");

            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "restart failed");
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "second stop failed");
            Require(LogFolderPosts(server) == 2, "the next Start sends it again (held for its stop drain too)");
            Require(LogsContain(sink, HSM_LOG_LEVEL_INFO, { "Reported the log folder of host-a/Api" }), "and the server takes it");
        }
    }

    // The pauses between two attempts: 15 s, twice as long each time, at most 30 min (managed
    // LogFolderReporterTests.The_pause_grows_from_15_s_to_30_min has the same list).
    void NativeLogFolderRetryDelaysMatchNet()
    {
        hsm::test::HttpRecordingServer server;
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        const std::vector<int64_t> expected = { 15, 30, 60, 120, 240, 480, 960, 1800, 1800 };
        for (size_t i = 0; i < expected.size(); ++i)
            Require(hsm_collector_test_log_folder_retry_delay_ms(collector.value, static_cast<int>(i) + 1) == expected[i] * 1000,
                    ("the pause after failure " + std::to_string(i + 1)).c_str());
        Require(hsm_collector_test_log_folder_retry_delay_ms(collector.value, 100000) == 1800000, "never longer");
    }

    // The kinds a module declares (#2118 part 5b) ride in the folder's request: posted with it, kept
    // through a 5xx retry, and a later call without kinds posts the folder alone (the last call wins).
    void NativeHttpLogFolderKindsTravelWithTheFolderAndSurviveARetry()
    {
        hsm::test::HttpRecordingServer server;
        server.AnswerBodyContaining("\"Type\":1", 503, 1);
        CollectorHandle collector = CreateCollector(LogFolderOptions(server.Port()));
        hsm_collector_test_install_http_sender(collector.value);
        hsm_collector_test_set_log_folder_retry(collector.value, 20, 40);
        const hsm_log_kind_t kinds[] = {
            { "event", "*.log", nullptr, nullptr },
            { "counters", "Core\\*.csv", "^\\d", "" },
        };
        Require(hsm_collector_report_log_folder_with_kinds(collector.value, "/var/log/api", kinds, 2) == HSM_RESULT_OK, "report with kinds");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(WaitUntilFor([&] { return LogFolderPosts(server) >= 2; }, 10000), "a 503, then the folder and kinds land");
        const std::string expected =
            "[{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\","
            "\"Kinds\":[{\"Name\":\"event\",\"Mask\":\"*.log\",\"StartPattern\":null,\"Vrl\":null},"
            "{\"Name\":\"counters\",\"Mask\":\"Core\\\\*.csv\",\"StartPattern\":\"^\\\\d\",\"Vrl\":\"\"}],"
            "\"Key\":null,\"Path\":\"host-a/Api\"}]";
        std::vector<std::string> bodies;
        for (const auto& request : server.Requests())
            if (request.path == "/api/sensors/commands" && request.body.find("\"Type\":1") != std::string::npos)
                bodies.push_back(request.body);
        Require(bodies.size() == 2 && bodies[0] == expected && bodies[1] == expected,
                ("the retry posts the same folder and kinds: " + (bodies.empty() ? std::string() : bodies.back())).c_str());

        Require(hsm_collector_report_log_folder_with_kinds(collector.value, "/var/log/api", nullptr, 0) == HSM_RESULT_OK, "no kinds");
        Require(WaitUntilFor([&] { return LogFolderPosts(server) >= 3; }, 10000), "the call without kinds is posted");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
        const auto requests = server.Requests();
        std::string last;
        for (const auto& request : requests)
            if (request.path == "/api/sensors/commands" && request.body.find("\"Type\":1") != std::string::npos)
                last = request.body;
        Require(last == "[{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Key\":null,\"Path\":\"host-a/Api\"}]",
                ("a call without kinds takes them back: " + last).c_str());

        // A NULL array with a count is refused and keeps what was reported.
        Require(hsm_collector_report_log_folder_with_kinds(collector.value, "/var/log/x", nullptr, 1) == HSM_RESULT_INVALID_ARGUMENT, "NULL kinds");
        Require(hsm_collector_report_log_folder_with_kinds(nullptr, "/var/log/x", kinds, 2) == HSM_RESULT_INVALID_ARGUMENT, "NULL collector");
    }

    // On a collector session the report is a `commands` frame of its own; a 503 ack is retried and a
    // 400 ack is final.
    void NativeSessionLogFolderReportIsACommandsFrameOfItsOwn()
    {
        if (!WsAvailable("native_session_log_folder_report_is_a_commands_frame_of_its_own"))
            return;

        hsm::test::WebSocketTestServer server(SessionServerOptions());
        // No sensor exists before Start, so the log folder frames are the first command frames.
        server.AckNextCommandFramesWith({ 503, 400 });

        auto options = SessionCollectorOptions(server);
        options.computer_name = "host-a";
        options.module = "Api";
        CollectorHandle collector = CreateCollector(options);
        Require(hsm_collector_use_session_transport(collector.value) == HSM_RESULT_OK, "the session transport must install");
        hsm_collector_test_set_log_folder_retry(collector.value, 20, 40);
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api") == HSM_RESULT_OK, "report");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "collector start failed");

        const char* element = "\"body\":[{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Key\":null,\"Path\":\"host-a/Api\"}]";
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", element }) >= 2; }, 15000),
                "the folder answered 503 must be posted again");

        SensorHandle sensor = CreateIntSensor(collector.value, "session/after-folder");
        Require(WaitUntilFor([&] { return SessionFrames(server, { "\"op\":\"commands\"", "\"Path\":\"host-a/Api/session/after-folder\"" }) >= 1; }, 15000),
                "a sensor created while running is registered");
        Require(SessionFrames(server, { "\"Path\":\"host-a/Api/session/after-folder\"", "\"Type\":1" }) == 0,
                "a registration never shares a frame with the log folder");

        std::this_thread::sleep_for(std::chrono::milliseconds(200));
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "collector stop failed");
        Require(SessionFrames(server, { "\"op\":\"commands\"", "\"Type\":1" }) == 2, "a 400 ack is final");
    }
#endif

    void NativeWireTimeSpanAndVersionMatchNet()
    {
        // .NET TimeSpan "c": "1.02:03:04.0050000" (ticks for TimeSpan(1,2,3,4,5) = 937840050000);
        // day omitted when zero; seven-digit fraction (not trimmed); negative sign.
        Require(std::string(hsm_collector_test_timespan_c_format(937840050000LL)) == "1.02:03:04.0050000", "timespan c-format");
        Require(std::string(hsm_collector_test_timespan_c_format(40000000LL)) == "00:00:04", "timespan whole seconds drops the fraction and day");
        Require(std::string(hsm_collector_test_timespan_c_format(-600000000LL)) == "-00:01:00", "timespan negative");
        // TimeSpan.MinValue.Ticks == Int64.MinValue is a legal value; negating it as int64 is UB.
        // Unsigned-magnitude formatting must yield the .NET "c" string exactly.
        Require(std::string(hsm_collector_test_timespan_c_format(INT64_MIN)) == "-10675199.02:48:05.4775808", "timespan Int64.MinValue (no UB)");

        // TimeSpan(7) / Version(8) value DTOs serialize the formatted text as a quoted string.
        Require(
            std::string(hsm_collector_test_wire_value_json(7, "\"1.02:03:04.0050000\"", "", 1, 1, 0, "p/ts")) == "{\"Type\":7,\"Value\":\"1.02:03:04.0050000\",\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/ts\"}",
            "timespan wire value");
        Require(
            std::string(hsm_collector_test_wire_value_json(8, "\"1.2.3.4\"", "", 1, 1, 0, "p/v")) == "{\"Type\":8,\"Value\":\"1.2.3.4\",\"Comment\":null,\"Time\":\"1970-01-01T00:00:00Z\",\"Status\":1,\"Key\":null,\"Path\":\"p/v\"}",
            "version wire value");
    }

    // Normalize a registration wire string for the cross-language all-catalog golden (#1099): the
    // Description and Path are not part of the byte contract (machine-specific / volatile path
    // segments), so blank them out — every other field is compared. Matches the C# DefaultSensorWire
    // normalizer in WireFormatGoldenLockTests.
    std::string NormalizeDefaultSensorWire(const std::string& wire)
    {
        std::string out = wire;
        const auto desc = out.find("\"Description\":");
        const auto chats = out.find(",\"DefaultChats\"");
        if (desc != std::string::npos && chats != std::string::npos && chats > desc)
            out.replace(desc, chats - desc, "\"Description\":_");
        const auto path = out.find("\"Path\":");
        if (path != std::string::npos)
            out.replace(path, std::string::npos, "\"Path\":_}");
        return out;
    }

    // Every catalog id, by stable name (mirrors DefaultSensorIdFromName / the C# BuildDefaultSensorRequest
    // map). The all-catalog golden is keyed by name so both drivers map identically.
    const char* const kAllDefaultSensorNames[] = {
        "process_cpu", "process_memory", "process_thread_count", "process_threadpool_thread_count",
        "total_cpu", "free_ram", "free_disk_space", "free_disk_space_prediction",
        "unix_free_disk_space", "unix_free_disk_space_prediction", "active_disk_time",
        "disk_queue_length", "disk_write_speed", "windows_last_restart", "windows_install_date",
        "windows_last_update", "windows_version", "windows_app_error_logs", "windows_sys_error_logs",
        "windows_app_warning_logs", "windows_sys_warning_logs", "network_established", "network_failures",
        "network_reset", "collector_alive", "collector_version", "collector_errors", "product_version",
        "service_status", "queue_overflow", "queue_values_count", "queue_process_time", "queue_content_size"
    };

    std::string DefaultSensorWireByName(const std::string& name)
    {
        return std::string(hsm_collector_test_default_sensor_wire_json(
            static_cast<int32_t>(DefaultSensorIdFromName(name)), nullptr, nullptr));
    }

    void DumpDefaultSensorsGolden()
    {
        for (const char* name : kAllDefaultSensorNames)
            std::fprintf(stdout, "%s|%s\n", name, NormalizeDefaultSensorWire(DefaultSensorWireByName(name)).c_str());
    }

    // Data-driven all-catalog parity (#1099 review finding #1): assert the native wire of EVERY catalog
    // sensor (normalized) matches the committed golden — the same golden the C# side reproduces from the
    // real managed prototypes (WireFormatGoldenLockTests.All_default_sensor_registrations_match_the_golden).
    // Closes the gap where ~20 of the hand-transcribed catalog rows had no permanent parity check.
    void NativeDefaultSensorsWireGolden(const std::string& golden_path)
    {
        std::ifstream file(golden_path);
        Require(file.is_open(), ("default-sensor golden not found: " + golden_path).c_str());

        size_t checked = 0;
        std::string line;
        while (std::getline(file, line))
        {
            if (!line.empty() && line.back() == '\r')
                line.pop_back();
            if (line.empty() || line[0] == '#')
                continue;

            const auto bar = line.find('|');
            Require(bar != std::string::npos, ("golden line missing '|': " + line).c_str());
            const auto name = line.substr(0, bar);
            const auto expected = line.substr(bar + 1);
            Require(NormalizeDefaultSensorWire(DefaultSensorWireByName(name)) == expected,
                    ("native wire mismatch vs golden for default sensor '" + name + "'").c_str());
            ++checked;
        }

        const size_t total = sizeof(kAllDefaultSensorNames) / sizeof(kAllDefaultSensorNames[0]);
        Require(checked == total,
                ("golden covered " + std::to_string(checked) + " sensors, expected " + std::to_string(total)).c_str());
    }

    // Wire registration of representative default sensors (#1099). Byte-identical to the real managed
    // prototypes (Prototypes/Collections/** -> ApiRequest -> HttpRequest) locked by
    // WireFormatGoldenLockTests.Default_sensor_registrations_match_the_native_golden_bytes. Covers every
    // alert shape (EMA scheduled-hourly, free-disk ArrowDown+SensorError, IfValue plain notification,
    // service-status confirmation, service-alive TTL with null Conditions), the Statistics None/EMA
    // split, DisplayUnit 0/null, the EnumOptions payload, and the empty "Alerts":[] rendering.
    void NativeDefaultSensorWireMatchesNet()
    {
        const auto wire = [](int id) {
            return std::string(hsm_collector_test_default_sensor_wire_json(id, nullptr, nullptr));
        };

        // Process memory (id 1): IfEmaMean(>,30720) InstantHourly + Warning; DoubleBar EMA.
        Require(
            wire(1) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":2,\"Property\":213,\"Target\":{\"Type\":0,\"Value\":\"30720\"}}],"
                "\"Status\":1,\"DestinationMode\":3,\"Template\":\"[$product]$path $property $operation $target $unit\",\"Icon\":\"\\u26A0\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":\"0001-01-01T12:00:00Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}],"
                "\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":5,\"Description\":\"Process RAM usage.\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[9223372036854775807],\"TTL\":null,\"Statistics\":1,\"IsSingletonSensor\":null,\"AggregateData\":null,\"EnableGrafana\":true,"
                "\"OriginalUnit\":3,\"DisplayUnit\":null,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,"
                "\"Path\":\".module/Process process/Process memory\"}",
            "default process memory wire");

        // Free RAM (id 11): prototype never sets Statistics -> None(0).
        Require(
            wire(11) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":1,\"Property\":213,\"Target\":{\"Type\":0,\"Value\":\"2\"}}],"
                "\"Status\":1,\"DestinationMode\":3,\"Template\":\"[$product]$path $property $operation $target$unit\",\"Icon\":\"\\u26A0\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":\"0001-01-01T12:00:00Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}],"
                "\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":5,\"Description\":\"Available host RAM.\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[9223372036854775807],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":true,\"AggregateData\":null,\"EnableGrafana\":true,"
                "\"OriginalUnit\":3,\"DisplayUnit\":null,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,"
                "\"Path\":\".computer/Free RAM memory\"}",
            "default free ram wire");

        // Free disk (id 20): IfEmaValue(<=,20480) InstantHourly + ArrowDown + SensorError; instant double DisplayUnit 0.
        Require(
            wire(20) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":0,\"Property\":210,\"Target\":{\"Type\":0,\"Value\":\"20480\"}}],"
                "\"Status\":3,\"DestinationMode\":3,\"Template\":\"[$product] Free space on C disk is running out. Current free space is $value $unit\",\"Icon\":\"\\u2B07\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":\"0001-01-01T12:00:00Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}],"
                "\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":2,\"Description\":\"Free disk space.\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[9223372036854775807],\"TTL\":null,\"Statistics\":1,\"IsSingletonSensor\":true,\"AggregateData\":null,\"EnableGrafana\":true,"
                "\"OriginalUnit\":3,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,"
                "\"Path\":\".computer/Disks monitoring/Free space on C disk\"}",
            "default free disk wire");

        // Install date (id 31): IfValue(>,1460d) plain notification + Warning; TimeSpan target "1460.00:00:00".
        Require(
            wire(31) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":2,\"Property\":20,\"Target\":{\"Type\":0,\"Value\":\"1460.00:00:00\"}}],"
                "\"Status\":1,\"DestinationMode\":3,\"Template\":\"[$product] $sensor. Windows was installed more than $value ago\",\"Icon\":\"\\u26A0\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":null,\"ScheduledRepeatMode\":null,\"ScheduledInstantSend\":null}],"
                "\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":7,\"Description\":\"Time since the OS install date.\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[9223372036854775807],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":true,\"AggregateData\":null,\"EnableGrafana\":true,"
                "\"OriginalUnit\":null,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,"
                "\"Path\":\".computer/Windows OS info/Install date\"}",
            "default install date wire");

        // Service alive (id 60): TTL alert IfInactivityPeriodIs(5 min) InstantHourly + Clock + SensorError;
        // Conditions:null (SpecialAlertAction), TTLs=[5 min] (#1666), KeepHistory 180d, Alerts:[].
        Require(
            wire(60) ==
                "{\"Type\":0,\"Alerts\":[],\"TtlAlerts\":[{\"Conditions\":null,\"Status\":3,\"DestinationMode\":3,\"Template\":\"[$product]$path\",\"Icon\":\"\\uD83D\\uDD50\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":\"0001-01-01T12:00:00Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}],"
                "\"TtlAlert\":null,\"SensorType\":0,\"Description\":\"DataCollector heartbeat.\",\"DefaultChats\":null,\"KeepHistory\":155520000000000,\"SelfDestroy\":null,"
                "\"TTLs\":[3000000000],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":true,\"EnableGrafana\":true,"
                "\"OriginalUnit\":null,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,"
                "\"Path\":\".module/Service alive\"}",
            "default service alive wire");

        // Service status (id 64): 7 EnumOptions + IfValue(!=,4) AndConfirmationPeriod(5m) InstantHourly; enum DisplayUnit null.
        Require(
            wire(64) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":5,\"Property\":20,\"Target\":{\"Type\":0,\"Value\":\"4\"}}],"
                "\"Status\":1,\"DestinationMode\":3,\"Template\":\"[$product]$path $operation Running\",\"Icon\":null,\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":3000000000,\"ScheduledNotificationTime\":\"0001-01-01T12:00:00Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}],"
                "\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":10,\"Description\":\"Windows service status.\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[9223372036854775807],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":true,\"EnableGrafana\":true,"
                "\"OriginalUnit\":null,\"DisplayUnit\":null,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,"
                "\"EnumOptions\":[{\"Key\":1,\"Value\":\"Stopped\",\"Description\":\"The service is stopped.\",\"Color\":16711680},"
                "{\"Key\":2,\"Value\":\"StartPending\",\"Description\":\"The service start pending.\",\"Color\":12582847},"
                "{\"Key\":3,\"Value\":\"StopPending\",\"Description\":\"The service stop pending.\",\"Color\":16606308},"
                "{\"Key\":4,\"Value\":\"Running\",\"Description\":\"The service is running.\",\"Color\":65280},"
                "{\"Key\":5,\"Value\":\"ContinuePending\",\"Description\":\"The service continue is pending\",\"Color\":16757763},"
                "{\"Key\":6,\"Value\":\"PausePending\",\"Description\":\"The service pause is pending.\",\"Color\":8429311},"
                "{\"Key\":7,\"Value\":\"Paused\",\"Description\":\"The service is paused.\",\"Color\":201983}],"
                "\"Key\":null,\"Path\":\".module/Service status\"}",
            "default service status wire");

        // Collector version (id 61): Version sensor, KeepHistory 365*5+1 days, no alert (Alerts:[]).
        Require(
            wire(61) ==
                "{\"Type\":0,\"Alerts\":[],\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":8,\"Description\":\"DataCollector version and start time.\","
                "\"DefaultChats\":null,\"KeepHistory\":1577664000000000,\"SelfDestroy\":null,\"TTLs\":[9223372036854775807],\"TTL\":null,"
                "\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":null,\"EnableGrafana\":true,\"OriginalUnit\":null,\"DisplayUnit\":0,"
                "\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"Key\":null,\"Path\":\".module/Collector version\"}",
            "default collector version wire");
    }

    // The group helpers must register the SAME set the managed AddAll* surface does (#1099). Guards the
    // composition — e.g. that AddWindowsInfoMonitoringSensors includes the 4 Windows event-log sensors,
    // so add_all_default_sensors does not silently register fewer sensors than managed.
    void NativeDefaultSensorGroupComposition()
    {
        const auto countAfter = [](std::function<void(hsm_collector_t*)> add) {
            auto collector = CreateCollector();
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start");
            add(collector.value);
            const size_t n = hsm_collector_registration_count(collector.value);
            hsm_collector_stop(collector.value);
            return n;
        };

        // windows-info = 4 info + 4 event-log sensors.
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_windows_info_monitoring_sensors(c); }) == 8,
                "windows-info group registers 8 (incl. 4 event-log sensors)");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_system_monitoring_sensors(c); }) == 2, "system group = 2");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_network_sensors(c); }) == 3, "network group = 3");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_process_monitoring_sensors(c); }) == 4, "process group = 4");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_collector_monitoring_sensors(c); }) == 3, "collector group = 3");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_queue_diagnostic_sensors(c); }) == 4, "queue group = 4");

#if defined(__linux__)
        // #1414 platform-correct composition, mirroring UnixSensorsCollection: the disk group is the
        // letter-less free-space pair, and all-computer is system + disk ONLY — no Windows OS-info,
        // event-log or network-connection nodes, which could never produce a value here.
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_disk_monitoring_sensors(c); }) == 2, "unix disk group = 2");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_computer_sensors(c); }) == 4, "linux all-computer = system(2) + disk(2)");
        // default = computer(4) + module[process(4)+collector(3)+queue(4)] (11) + product version (1) = 16.
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_default_sensors(c, "1.0.0"); }) == 16, "linux all-default with product version = 16");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_default_sensors(c, nullptr); }) == 15, "linux all-default without product version = 15");
#else
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_disk_monitoring_sensors(c); }) == 5, "disk group = 5 (single C)");
        // computer = system(2) + disk(5) + windows-info(8) + network(3) = 18 eager;
        // top-CPU sensors enabled by default but register lazily (first sample ~60 s).
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_computer_sensors(c); }) == 18, "all-computer = 18");
        // default = computer(18) + module[process(4)+collector(3)+queue(4)] (11) + product version (1) = 30.
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_default_sensors(c, "1.0.0"); }) == 30, "all-default with product version = 30");
        Require(countAfter([](hsm_collector_t* c) { hsm_collector_add_all_default_sensors(c, nullptr); }) == 29, "all-default without product version = 29");
#endif
    }

    // The module-sensor group emits an initial value for BOTH version sensors on Start (mirrors managed
    // ProductVersionSensor.StartAsync / AddCollectorVersion). Sensors are registered while Stopped — as
    // the agent does, before Start — so the value must be deferred and dispatched on Start, not dropped
    // by the data gate. Asserts the product version carries the exact string the caller passed.
    void NativeModuleVersionSensorsEmitStartValueOnStart()
    {
        auto collector = CreateCollector();

        Require(hsm_collector_add_all_module_sensors(collector.value, "4.5.6.7") == HSM_RESULT_OK,
                "add_all_module_sensors failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        // Two version values land on the wire: ".module/Version" (product) and ".module/Collector version".
        Require(WaitForSentCountAtLeast(collector.value, 2, 2000), "version start values were not dispatched");

        bool saw_product = false;
        bool saw_collector = false;
        const auto count = hsm_collector_sent_count(collector.value);
        for (size_t i = 0; i < count; ++i)
        {
            const auto payload = SentJson(collector.value, i);

            if (payload.find(".module/Version\"") != std::string::npos)
            {
                saw_product = true;
                Contains(payload, "\"Type\":8"); // Version sensor type
                Contains(payload, "4.5.6.7");    // exact product version the caller passed
                Contains(payload, "Start:");     // start-time comment
            }
            else if (payload.find(".module/Collector version\"") != std::string::npos)
            {
                saw_collector = true;
                Contains(payload, "\"Type\":8");
                Contains(payload, "Start:");
                // The native collector's own version (HSM_COLLECTOR_VERSION_STRING) — NOT the managed
                // collector's, NOT any host/agent version. Collector is a distinct product.
                Contains(payload, HSM_COLLECTOR_VERSION_STRING);
            }
        }

        Require(saw_product, "product-version start value (.module/Version) was not sent");
        Require(saw_collector, "collector-version start value (.module/Collector version) was not sent");

        hsm_collector_stop(collector.value);
    }

    // A NULL/empty product version skips the product sensor entirely (no registration, no value),
    // but the collector's own version still emits — the two are independent.
    void NativeModuleVersionSkipsProductWhenVersionMissing()
    {
        auto collector = CreateCollector();

        Require(hsm_collector_add_all_module_sensors(collector.value, nullptr) == HSM_RESULT_OK,
                "add_all_module_sensors(nullptr) failed");
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        Require(WaitForSentCountAtLeast(collector.value, 1, 2000), "collector-version start value was not dispatched");

        const auto count = hsm_collector_sent_count(collector.value);
        for (size_t i = 0; i < count; ++i)
            NotContains(SentJson(collector.value, i), ".module/Version\"");

        hsm_collector_stop(collector.value);
    }

    // Fake metric source for the seam smoke test (#1099): yields a fixed sequence of read outcomes,
    // and counts how many times the collector disposed it (recreate-on-error + dispose-on-stop).
    struct FakeMetricSource
    {
        std::vector<std::pair<hsm_metric_read_t, double>> script;
        size_t cursor = 0;
        int disposes = 0;
        int creates = 0;
    };

    void NativeMetricSourceSeamLifecycle()
    {
        FakeMetricSource fake;
        // OK 1.0, OK 2.0, ERROR (forces dispose+recreate), OK 3.0.
        fake.script = {
            { HSM_METRIC_READ_OK, 1.0 },
            { HSM_METRIC_READ_OK, 2.0 },
            { HSM_METRIC_READ_ERROR, 0.0 },
            { HSM_METRIC_READ_OK, 3.0 },
        };

        struct Source
        {
            FakeMetricSource* fake;
        };

        auto read = [](void* ud, double* out) -> hsm_metric_read_t {
            auto* self = static_cast<Source*>(ud);
            auto& f = *self->fake;
            if (f.cursor >= f.script.size())
                return HSM_METRIC_READ_NO_VALUE;
            const auto step = f.script[f.cursor++];
            if (step.first == HSM_METRIC_READ_OK)
                *out = step.second;
            return step.first;
        };
        auto dispose = [](void* ud) {
            auto* self = static_cast<Source*>(ud);
            self->fake->disposes++;
            delete self;
        };

        // Stateless lambdas convert to function pointers; capture-by-pointer goes through user_data.
        hsm_metric_read_fn read_fn = read;
        hsm_metric_dispose_fn dispose_fn = dispose;

        struct FactoryCtx
        {
            FakeMetricSource* fake;
            hsm_metric_read_fn read_fn;
            hsm_metric_dispose_fn dispose_fn;
        } ctx{ &fake, read_fn, dispose_fn };

        auto real_factory = [](void* fud, const char*, hsm_metric_read_fn* out_read, hsm_metric_dispose_fn* out_dispose, void** out_ud) -> int {
            auto* c = static_cast<FactoryCtx*>(fud);
            c->fake->creates++;
            auto* src = new Source{ c->fake };
            *out_read = c->read_fn;
            *out_dispose = c->dispose_fn;
            *out_ud = src;
            return 1;
        };

        auto collector = CreateCollector();
        Require(hsm_collector_set_metric_source_factory(collector.value, real_factory, &ctx) == HSM_RESULT_OK, "set factory");

        double values[8] = { 0 };
        int32_t recreated = -1;
        const int32_t collected = hsm_collector_test_drive_metric_source(collector.value, ".computer/Total CPU", 4, values, &recreated);

        Require(collected == 3, "three OK samples (1.0, 2.0, 3.0)");
        Require(values[0] == 1.0 && values[1] == 2.0 && values[2] == 3.0, "sample values in order");
        Require(recreated == 1, "one recreate on READ_ERROR");
        Require(fake.creates == 2, "factory created the source twice (initial + recreate)");
        Require(fake.disposes == 2, "both sources disposed (recreate + end-of-drive)");

        // No factory installed -> no source, no values.
        auto bare = CreateCollector();
        int32_t bareRecreated = -1;
        Require(hsm_collector_test_drive_metric_source(bare.value, ".computer/Total CPU", 4, values, &bareRecreated) == 0, "no factory yields no samples");
        Require(bareRecreated == 0, "no recreate without a factory");
    }

    void NativeWireRegistrationJsonMatchesNetByteLayout()
    {
        // SensorType IntSensor(1); ttl 60000ms -> 600000000 ticks; OriginalUnit MB(3);
        // EnumOption wire order Key,Value,Description,Color (Color ARGB int).
        Require(
            std::string(hsm_collector_test_wire_registration_json(
                1, 60000, 3, 1, "d", 1, 1, "v", "ed", -16711936, "p/int")) == "{\"Type\":0,\"Alerts\":null,\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":1,\"Description\":\"d\","
                                                                              "\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,\"TTLs\":[600000000],\"TTL\":null,"
                                                                              "\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":null,\"EnableGrafana\":null,"
                                                                              "\"OriginalUnit\":3,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,"
                                                                              "\"EnumOptions\":[{\"Key\":1,\"Value\":\"v\",\"Description\":\"ed\",\"Color\":-16711936}],"
                                                                              "\"Key\":null,\"Path\":\"p/int\"}",
            "AddOrUpdateSensorRequest wire layout");
    }

    // A module's log folder (#2118 part 4): the LogFolderRequest wire, byte-identical to System.Text.Json
    // with the default encoder (LogFolderRequest's members first, then BaseRequest's Key and Path).
    void NativeWireLogFolderJsonMatchesNetByteLayout()
    {
        const auto wire = [](const char* computer, const char* module, const char* folder) {
            return std::string(hsm_collector_test_wire_log_folder_json(computer, module, folder));
        };
        const auto expect = [](const std::string& actual, const std::string& expected, const char* what) {
            Require(actual == expected, (std::string(what) + "\nExpected: " + expected + "\nActual:   " + actual).c_str());
        };

        expect(wire("host-a", "Api", "/var/log/api"),
               "{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Key\":null,\"Path\":\"host-a/Api\"}",
               "a Linux folder");
        expect(wire("host-a", "Api", "D:\\Logs\\Api"),
               "{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"D:\\\\Logs\\\\Api\",\"Key\":null,\"Path\":\"host-a/Api\"}",
               "a Windows folder: each backslash escaped");
        // No computer name: ComputerName null, the path is the module alone.
        expect(wire(nullptr, "Api", "/var/log/api"),
               "{\"Type\":1,\"ComputerName\":null,\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Key\":null,\"Path\":\"Api\"}",
               "no computer name");
        // The default encoder's \uXXXX set: '+', '\'', '&', '<', '>' and every non-ASCII code point
        // (U+00E9 here), uppercase hex; a quote is \u0022.
        expect(wire("h\xC3\xA9", "A+B", "C:\\Logs\\it's <a&b> \"q\" \xC3\xA9"),
               "{\"Type\":1,\"ComputerName\":\"h\\u00E9\",\"Module\":\"A\\u002BB\","
               "\"Folder\":\"C:\\\\Logs\\\\it\\u0027s \\u003Ca\\u0026b\\u003E \\u0022q\\u0022 \\u00E9\","
               "\"Key\":null,\"Path\":\"h\\u00E9/A\\u002BB\"}",
               "the default encoder's escapes");

        // Declared kinds (#2118 part 5b): "Kinds" after the folder, LogKindDeclaration's members in order,
        // a NULL start pattern or VRL as null, "" as "", the default encoder's escapes inside. The managed
        // Log_folder_report_with_kinds_matches_the_native_golden_bytes pins the same bytes.
        const auto wire_kinds = [](const char* computer, const std::vector<hsm_log_kind_t>& kinds) {
            return std::string(hsm_collector_test_wire_log_folder_kinds_json(computer, "Api", "/var/log/api", kinds.data(), kinds.size()));
        };
        expect(wire_kinds("host-a", { hsm_log_kind_t{ "event", "*.log", nullptr, nullptr } }),
               "{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\","
               "\"Kinds\":[{\"Name\":\"event\",\"Mask\":\"*.log\",\"StartPattern\":null,\"Vrl\":null}],"
               "\"Key\":null,\"Path\":\"host-a/Api\"}",
               "one kind without parsing");
        expect(wire_kinds(nullptr,
                          { hsm_log_kind_t{ "event", "Core\\*.log", "^\\d{4}-\\d{2} <a&b>", ".kind = \"e\"\n.n = 'x' + \"\xC3\xA9\"" },
                            hsm_log_kind_t{ "counters", "*.csv", "", "" } }),
               "{\"Type\":1,\"ComputerName\":null,\"Module\":\"Api\",\"Folder\":\"/var/log/api\","
               "\"Kinds\":[{\"Name\":\"event\",\"Mask\":\"Core\\\\*.log\",\"StartPattern\":\"^\\\\d{4}-\\\\d{2} \\u003Ca\\u0026b\\u003E\","
               "\"Vrl\":\".kind = \\u0022e\\u0022\\n.n = \\u0027x\\u0027 \\u002B \\u0022\\u00E9\\u0022\"},"
               "{\"Name\":\"counters\",\"Mask\":\"*.csv\",\"StartPattern\":\"\",\"Vrl\":\"\"}],"
               "\"Key\":null,\"Path\":\"Api\"}",
               "two kinds in order, with parsing, empty texts and escapes");
        expect(wire_kinds("host-a", {}),
               "{\"Type\":1,\"ComputerName\":\"host-a\",\"Module\":\"Api\",\"Folder\":\"/var/log/api\",\"Key\":null,\"Path\":\"host-a/Api\"}",
               "no kinds: no member");
    }

    // The recorded log folder reports stay bounded (#2118 part 4): every report and every Start is
    // counted, only the last two texts are kept (an older index is not found), and a pointer handed out
    // for the last one survives the next report.
    void NativeLogFolderReportsStayBounded()
    {
        CollectorHandle collector = CreateCollector();
        Require(hsm_collector_report_log_folder(collector.value, "/var/log/api-0") == HSM_RESULT_OK, "a report before Start");

        size_t expected = 0;
        std::string last_folder = "/var/log/api-0";
        for (int cycle = 0; cycle < 10; ++cycle)
        {
            Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start");
            ++expected;
            for (int i = 1; i <= 20; ++i)
            {
                last_folder = "/var/log/api-" + std::to_string(cycle * 100 + i);
                Require(hsm_collector_report_log_folder(collector.value, last_folder.c_str()) == HSM_RESULT_OK, "a report while running");
                ++expected;
            }
            Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop");
        }

        Require(hsm_collector_log_folder_report_count(collector.value) == expected, "every report recorded is counted");

        const char* json = nullptr;
        Require(hsm_collector_get_log_folder_report_json(collector.value, 0, &json) == HSM_RESULT_NOT_FOUND && json == nullptr,
                "the first report is no longer kept");
        Require(hsm_collector_get_log_folder_report_json(collector.value, expected - 3, &json) == HSM_RESULT_NOT_FOUND,
                "only the last two are kept");
        Require(hsm_collector_get_log_folder_report_json(collector.value, expected, &json) == HSM_RESULT_NOT_FOUND,
                "past the count is not found");
        Contains(LogFolderReportJson(collector.value, expected - 2), "\"Folder\":\"/var/log/api-919\"");

        const char* last = nullptr;
        Require(hsm_collector_get_log_folder_report_json(collector.value, expected - 1, &last) == HSM_RESULT_OK && last != nullptr,
                "the last report is kept");
        Contains(last, "\"Folder\":\"" + last_folder + "\"");

        // The next Start records one more report; the pointer to the one before it is still the same text.
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start again");
        Require(hsm_collector_log_folder_report_count(collector.value) == expected + 1, "the Start's report is counted");
        Contains(last, "\"Folder\":\"" + last_folder + "\"");
        Contains(LogFolderReportJson(collector.value, expected), "\"Folder\":\"" + last_folder + "\"");
        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop again");
    }

    // The text of a recorded report is the calling thread's own copy: the last two a thread was given stay as they
    // are however many reports other threads make, and the C++ wrapper copies a whole text. For a ThreadSanitizer
    // and an AddressSanitizer build above all.
    void NativeLogFolderReportTextIsTheCallingThreadsOwn()
    {
        hsm::collector::CollectorOptions options;
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.computer_name = "host-a";
        options.module = "Api";
        hsm::collector::Collector collector(options);
        const auto folder = [](size_t i) { return "/var/log/a-folder-with-a-name-of-some-length/api-" + std::to_string(i); };

        collector.Start();
        Require(collector.ReportLogFolder(folder(0)) && collector.ReportLogFolder(folder(1)), "two reports");

        const char* older = nullptr;
        const char* newer = nullptr;
        Require(hsm_collector_get_log_folder_report_json(collector.handle(), 0, &older) == HSM_RESULT_OK, "the older of the two kept");
        Require(hsm_collector_get_log_folder_report_json(collector.handle(), 1, &newer) == HSM_RESULT_OK, "the newer of the two kept");
        const std::string older_text = older;
        const std::string newer_text = newer;
        Contains(older_text, "api-0\"");
        Contains(newer_text, "api-1\"");

        constexpr size_t kReports = 5000;
        std::atomic<size_t> refused{ 0 };
        std::atomic<bool> reported{ false };
        std::thread reporter([&] {
            for (size_t i = 2; i < kReports; ++i)
            {
                if (!collector.ReportLogFolder(folder(i)))
                    ++refused;
                const char* json = nullptr; // a read of this thread is its own, too
                hsm_collector_get_log_folder_report_json(collector.handle(), collector.LogFolderReportCount() - 1, &json);
            }
            reported = true;
        });

        size_t changed = 0;
        while (!reported)
            changed += older_text == older && newer_text == newer ? 0 : 1;
        reporter.join();
        Require(refused == 0, "every report is taken");
        Require(changed == 0, "the reports and reads of another thread leave the texts this thread was given");

        reported = false;
        std::thread again([&] {
            for (size_t i = 0; i < kReports; ++i)
                collector.ReportLogFolder(folder(i));
            reported = true;
        });
        size_t broken = 0;
        while (!reported)
        {
            std::string text;
            try
            {
                text = collector.LogFolderReportJson(collector.LogFolderReportCount() - 1);
            }
            catch (const std::exception&)
            {
                continue; // two more reports came since the count was read: no longer kept
            }
            if (text.rfind("{\"Command\":\"LogFolder\"", 0) != 0 || text.find("/api-") == std::string::npos || text.back() != '}')
                ++broken;
        }
        again.join();
        Require(broken == 0, "a text read while another thread reports is whole");
        collector.Stop();
    }

    // Sensor move (#1724): hsm_sensor_set_previous_paths puts the member right after EnumOptions —
    // byte-identical to WireFormatGoldenLockTests.Registration_with_previous_paths_matches_the_native_golden_bytes —
    // drops blank entries, and clearing the list removes the member again.
    void NativeWireRegistrationWithPreviousPathsMatchesNetByteLayout()
    {
        hsm_collector_options_t options{};
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.port = 443;
        auto collector = CreateCollector(options);

        SensorHandle sensor;
        Require(
            hsm_collector_create_int_sensor_with_options(collector.value, "p/move", 60000, 3, "d", &sensor.value) == HSM_RESULT_OK,
            "previous-paths sensor create");

        const char* paths[] = { "demo-server/System/CPU", nullptr, " \t ", "old/move" };
        Require(hsm_sensor_set_previous_paths(sensor.value, paths, 4) == HSM_RESULT_OK, "set previous paths");

        Require(
            std::string(hsm_sensor_test_wire_registration_json(sensor.value)) == "{\"Type\":0,\"Alerts\":null,\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":1,\"Description\":\"d\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,\"TTLs\":[600000000],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":null,\"EnableGrafana\":null,\"OriginalUnit\":3,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,\"PreviousPaths\":[\"demo-server/System/CPU\",\"old/move\"],\"Key\":null,\"Path\":\"p/move\"}",
            "AddOrUpdateSensorRequest wire layout with PreviousPaths");

        Require(hsm_sensor_set_previous_paths(sensor.value, nullptr, 0) == HSM_RESULT_OK, "clear previous paths");
        Require(
            std::string(hsm_sensor_test_wire_registration_json(sensor.value)).find("PreviousPaths") == std::string::npos,
            "a cleared list omits the member");

        Require(hsm_sensor_set_previous_paths(sensor.value, nullptr, 1) == HSM_RESULT_INVALID_ARGUMENT, "null array with a count");
        Require(hsm_sensor_set_previous_paths(nullptr, paths, 1) == HSM_RESULT_INVALID_ARGUMENT, "null sensor");
    }

    // Build the canonical alert scenario through the C ABI and assert the sensor's wire
    // registration is byte-identical to the .NET golden (WireFormatGoldenLockTests
    // .Registration_with_alerts_matches_the_native_golden_bytes). Locks AlertUpdateRequest field
    // order, numeric enums, the AlertIcon->emoji map escaped to ⚠, ConfirmationPeriod ticks,
    // the LastValue target serialized null, and the TTL-alert -> TTLs coupling.
    void NativeWireRegistrationWithAlertsMatchesNetByteLayout()
    {
        hsm_collector_options_t options{};
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.port = 443;
        // Empty module/computer_name so the registered path is exactly "p/alert".
        auto collector = CreateCollector(options);

        SensorHandle sensor;
        // Description "d", OriginalUnit MB(3), no plain TTL (the TTL alert drives TTLs).
        Require(
            hsm_collector_create_int_sensor_with_options(collector.value, "p/alert", 0, 3, "d", &sensor.value) == HSM_RESULT_OK,
            "alert sensor create");

        hsm_alert_t* data_alert = nullptr;
        Require(hsm_collector_create_alert(collector.value, HSM_ALERT_KIND_INSTANT, &data_alert) == HSM_RESULT_OK, "data alert create");
        hsm_alert_add_condition(data_alert, HSM_ALERT_COMBINATION_AND, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_GREATER_THAN, HSM_ALERT_TARGET_CONST, "42");
        hsm_alert_add_condition(data_alert, HSM_ALERT_COMBINATION_OR, HSM_ALERT_PROP_STATUS, HSM_ALERT_OP_IS_OK, HSM_ALERT_TARGET_LAST_VALUE, nullptr);
        hsm_alert_set_sensor_error(data_alert);
        hsm_alert_set_notification(data_alert, "spike", HSM_ALERT_DESTINATION_ALL_CHATS);
        hsm_alert_set_icon(data_alert, HSM_ALERT_ICON_WARNING);
        hsm_alert_set_confirmation_period(data_alert, 300000); // 300000 ms -> 3000000000 ticks
        Require(hsm_sensor_attach_alert(sensor.value, data_alert) == HSM_RESULT_OK, "attach data alert");

        hsm_alert_t* ttl_alert = nullptr;
        Require(hsm_collector_create_alert(collector.value, HSM_ALERT_KIND_TTL, &ttl_alert) == HSM_RESULT_OK, "ttl alert create");
        hsm_alert_set_inactivity_period(ttl_alert, 60000); // 60000 ms -> TTLs [600000000]
        hsm_alert_set_notification(ttl_alert, "inactive", HSM_ALERT_DESTINATION_FROM_PARENT);
        Require(hsm_sensor_attach_alert(sensor.value, ttl_alert) == HSM_RESULT_OK, "attach ttl alert");

        Require(
            std::string(hsm_sensor_test_wire_registration_json(sensor.value)) ==
                "{\"Type\":0,\"Alerts\":[{\"Conditions\":[{\"Combination\":0,\"Operation\":2,\"Property\":20,\"Target\":{\"Type\":0,\"Value\":\"42\"}},"
                "{\"Combination\":1,\"Operation\":22,\"Property\":0,\"Target\":{\"Type\":1,\"Value\":null}}],"
                "\"Status\":3,\"DestinationMode\":200,\"Template\":\"spike\",\"Icon\":\"\\u26A0\",\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":3000000000,\"ScheduledNotificationTime\":null,\"ScheduledRepeatMode\":null,\"ScheduledInstantSend\":null}],"
                "\"TtlAlerts\":[{\"Conditions\":[],\"Status\":1,\"DestinationMode\":3,\"Template\":\"inactive\",\"Icon\":null,\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":null,\"ScheduledRepeatMode\":null,\"ScheduledInstantSend\":null}],"
                "\"TtlAlert\":null,\"SensorType\":1,\"Description\":\"d\",\"DefaultChats\":null,\"KeepHistory\":null,\"SelfDestroy\":null,"
                "\"TTLs\":[600000000],\"TTL\":null,\"Statistics\":0,\"IsSingletonSensor\":null,\"AggregateData\":null,\"EnableGrafana\":null,"
                "\"OriginalUnit\":3,\"DisplayUnit\":0,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,"
                "\"Key\":null,\"Path\":\"p/alert\"}",
            "AddOrUpdateSensorRequest wire layout with alerts");
    }

    // Full SensorOptions surface (#1098 §6) through hsm_collector_create_sensor_with_options; the
    // sensor's wire registration must be byte-identical to the .NET golden
    // (WireFormatGoldenLockTests.Registration_full_options_match_the_native_golden_bytes).
    void NativeWireRegistrationFullOptionsMatchesNetByteLayout()
    {
        hsm_collector_options_t collector_options{};
        collector_options.access_key = "test-key";
        collector_options.server_address = "https://localhost";
        collector_options.port = 443;
        // Empty module/computer so the path stays exactly "comp/mod/full/opts" (the bare user path).
        auto collector = CreateCollector(collector_options);

        hsm_sensor_options_t options{};
        options.ttl_ms = 60000; // -> TTLs [600000000]
        options.unit = 3;       // MB
        options.description = "d";
        options.keep_history_ms = 600000;  // -> KeepHistory 6000000000
        options.self_destroy_ms = 1200000; // -> SelfDestroy 12000000000
        options.display_unit = 3;
        options.statistics = 1; // EMA
        options.is_singleton = 1;
        options.aggregate_data = 1;
        options.enable_grafana = 1;
        options.is_computer_sensor = false;
        options.sensor_location = 0; // Module

        SensorHandle sensor;
        Require(
            hsm_collector_create_sensor_with_options(collector.value, "comp/mod/full/opts", HSM_SENSOR_TYPE_INT, &options, &sensor.value) == HSM_RESULT_OK,
            "full options sensor create");

        Require(
            std::string(hsm_sensor_test_wire_registration_json(sensor.value)) ==
                "{\"Type\":0,\"Alerts\":null,\"TtlAlerts\":null,\"TtlAlert\":null,\"SensorType\":1,\"Description\":\"d\","
                "\"DefaultChats\":null,\"KeepHistory\":6000000000,\"SelfDestroy\":12000000000,\"TTLs\":[600000000],\"TTL\":null,"
                "\"Statistics\":1,\"IsSingletonSensor\":true,\"AggregateData\":true,\"EnableGrafana\":true,"
                "\"OriginalUnit\":3,\"DisplayUnit\":3,\"DefaultAlertsOptions\":0,\"IsForceUpdate\":false,\"EnumOptions\":null,"
                "\"Key\":null,\"Path\":\"comp/mod/full/opts\"}",
            "AddOrUpdateSensorRequest wire layout with full options");
    }

    // Scheduled-notification alert (ThenSendScheduledNotification) — ScheduledNotificationTime is
    // ISO-8601-Z, ScheduledRepeatMode/InstantSend are emitted. Pinned against the .NET golden
    // (WireFormatGoldenLockTests.Scheduled_notification_alert_matches_the_native_golden_bytes).
    // NOTE: native always renders Z (UTC); the managed DateTime's Kind drives its suffix, so a
    // non-UTC ScheduledNotificationTime would differ — the collector schedule API uses UTC.
    void NativeAlertScheduledNotificationMatchesNet()
    {
        auto collector = CreateCollector();
        hsm_alert_t* alert = nullptr;
        Require(hsm_collector_create_alert(collector.value, HSM_ALERT_KIND_INSTANT, &alert) == HSM_RESULT_OK, "create alert");
        Require(
            hsm_alert_set_scheduled_notification(alert, "sched", 1500, HSM_ALERT_REPEAT_HOURLY, true, HSM_ALERT_DESTINATION_FROM_PARENT) == HSM_RESULT_OK,
            "set scheduled notification");
        Require(
            std::string(hsm_alert_test_wire_json(alert)) ==
                "{\"Conditions\":[],\"Status\":1,\"DestinationMode\":3,\"Template\":\"sched\",\"Icon\":null,\"IsDisabled\":false,"
                "\"ConfirmationPeriod\":null,\"ScheduledNotificationTime\":\"1970-01-01T00:00:01.5Z\",\"ScheduledRepeatMode\":20,\"ScheduledInstantSend\":true}",
            "scheduled notification alert wire layout");
    }

    // Version.ToString() rules: trailing absent (-1) components are dropped, major.minor is the floor.
    void NativeVersionStringMatchesNet()
    {
        auto collector = CreateCollector();
        SensorHandle sensor;
        Require(hsm_collector_create_version_sensor(collector.value, "native/version/fmt", &sensor.value) == HSM_RESULT_OK, "version sensor create");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start");
        Require(hsm_sensor_add_version(sensor.value, 1, 2, 3, 4, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add 1.2.3.4");
        Require(hsm_sensor_add_version(sensor.value, 1, 2, -1, -1, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add 1.2");
        Require(hsm_sensor_add_version(sensor.value, 2, 0, 5, -1, HSM_SENSOR_STATUS_OK, nullptr) == HSM_RESULT_OK, "add 2.0.5");
        Require(WaitForSentCountEquals(collector.value, 3), "version values dispatched");

        Require(SentJson(collector.value, 0).find("\"Value\":\"1.2.3.4\"") != std::string::npos, "1.2.3.4");
        Require(SentJson(collector.value, 1).find("\"Value\":\"1.2\"") != std::string::npos, "1.2");
        Require(SentJson(collector.value, 2).find("\"Value\":\"2.0.5\"") != std::string::npos, "2.0.5 (revision dropped)");
    }

    // Prototype merge (DefaultPrototype.Merge): identity (is_computer) is PINNED by the prototype;
    // metadata (TTL, Description) takes the custom value when set, else the prototype default.
    void NativePrototypeMergePinsIdentityOverridesMetadata()
    {
        // Custom overrides TTL (120000 ms -> 1200000000 ticks) and Description; prototype's
        // is_computer (=> IsSingletonSensor:true) is pinned and cannot be overridden.
        const std::string overridden =
            hsm_collector_test_merge_registration_json(1, 60000, "proto", 120000, "custom", 1, "merge/test");
        Require(overridden.find("\"TTLTicks\":[1200000000]") != std::string::npos, "custom TTL overrides prototype");
        Require(overridden.find("\"Description\":\"custom\"") != std::string::npos, "custom description overrides prototype");
        Require(overridden.find("\"IsSingletonSensor\":true") != std::string::npos, "prototype is_computer pinned");

        // Custom leaves TTL (0) and Description unset -> both fall back to the prototype defaults.
        const std::string fallback =
            hsm_collector_test_merge_registration_json(1, 60000, "proto", 0, nullptr, 0, "merge/test");
        Require(fallback.find("\"TTLTicks\":[600000000]") != std::string::npos, "prototype TTL retained when custom unset");
        Require(fallback.find("\"Description\":\"proto\"") != std::string::npos, "prototype description retained when custom unset");
        Require(fallback.find("\"IsSingletonSensor\":true") != std::string::npos, "prototype is_computer still pinned");
    }

    void NativeHttpEndpointRoutingMatchesNet()
    {
        // Scheme defaulting mirrors Endpoints(CollectorOptions): bare host -> https; explicit
        // http stays http ONLY with AllowPlaintextTransport, otherwise upgraded to https; the
        // /api/sensors base path and explicit Port are always applied — except that a port equal
        // to the effective scheme's default (https 443, http 80) is dropped from the address,
        // exactly as the managed Uri renders it (#1590 default port, #1593 parity).
        Require(hsm::http::MakeEndpoints("localhost", 44330, false).connection_address ==
                    "https://localhost:44330/api/sensors",
                "bare host defaults to https");
        Require(hsm::http::MakeEndpoints("https://example.org", 443, false).connection_address ==
                    "https://example.org/api/sensors",
                "explicit https preserved, scheme-default port omitted");
        Require(hsm::http::MakeEndpoints("http://example.org", 80, false).connection_address ==
                    "https://example.org:80/api/sensors",
                "explicit http upgraded to https without plaintext opt-in");
        Require(hsm::http::MakeEndpoints("http://example.org", 8080, true).connection_address ==
                    "http://example.org:8080/api/sensors",
                "explicit http kept only with plaintext opt-in");
        Require(hsm::http::MakeEndpoints("http://example.org", 80, true).connection_address ==
                    "http://example.org/api/sensors",
                "http scheme-default port omitted with plaintext opt-in");
        // An embedded :port/path on the URL is dropped — the explicit Port wins (UriBuilder parity).
        Require(hsm::http::MakeEndpoints("https://host:1234/ignored", 44330, false).connection_address ==
                    "https://host:44330/api/sensors",
                "embedded port/path dropped, explicit port applied");

        const auto ep = hsm::http::MakeEndpoints("localhost", 44330, false);

        // Single-value routes (DataHandlers.GetUri), one per kind.
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_BOOLEAN, false) == ep.connection_address + "/bool", "bool route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_INT, false) == ep.connection_address + "/int", "int route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_DOUBLE, false) == ep.connection_address + "/double", "double route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_STRING, false) == ep.connection_address + "/string", "string route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_INT_BAR, false) == ep.connection_address + "/intBar", "intBar route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_DOUBLE_BAR, false) == ep.connection_address + "/doubleBar", "doubleBar route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_FILE, false) == ep.connection_address + "/file", "file route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_RATE, false) == ep.connection_address + "/rate", "rate route");
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_ENUM, false) == ep.connection_address + "/enum", "enum route");

        // A batch of values goes to /list regardless of kind.
        Require(hsm::http::RouteForSensorValue(ep, HSM_SENSOR_TYPE_BOOLEAN, true) == ep.connection_address + "/list", "value batch -> /list");

        // Commands: batch -> /commands, single AddOrUpdate -> /addOrUpdate.
        Require(hsm::http::RouteForCommand(ep, true) == ep.connection_address + "/commands", "command batch -> /commands");
        Require(hsm::http::RouteForCommand(ep, false) == ep.connection_address + "/addOrUpdate", "single command -> /addOrUpdate");

        Require(ep.TestConnection() == ep.connection_address + "/testConnection", "testConnection route");
    }

    void NativeHttpRetryPolicyMatchesNet()
    {
        const auto data = hsm::http::RetryPolicy::Data();         // bounded, exponential, 10 retries
        const auto commands = hsm::http::RetryPolicy::Commands(); // unbounded, linear

        // ShouldRetry parity with BaseHandlers.ShouldRetry (#1096 fix):
        // transport failure (exception-equivalent) is always retried on both pipelines.
        Require(data.ShouldRetry(/*transport_ok=*/false, 0), "data retries transport failure");
        Require(commands.ShouldRetry(/*transport_ok=*/false, 0), "commands retry transport failure");

        // 5xx is retried only on the bounded pipeline; the unbounded command pipeline must not
        // spin forever on a persistent server error.
        Require(data.ShouldRetry(true, 503), "data retries 5xx");
        Require(!commands.ShouldRetry(true, 503), "commands do NOT retry 5xx (would hang unbounded)");

        // 4xx is permanent on both; 2xx is success on both.
        Require(!data.ShouldRetry(true, 400), "data does not retry 4xx");
        Require(!data.ShouldRetry(true, 404), "data does not retry 4xx");
        Require(!data.ShouldRetry(true, 200), "2xx is success");
        Require(!commands.ShouldRetry(true, 400), "commands do not retry 4xx");

        // Attempt budget: bounded stops after 10 retries; unbounded never exhausts.
        Require(data.HasAttemptsLeft(10), "10th retry allowed");
        Require(!data.HasAttemptsLeft(11), "11th retry rejected");
        Require(commands.HasAttemptsLeft(1000000), "command retries never exhaust");

        // Exponential backoff: 1s, 2s, 4s, 8s ... clamped at 2min (Polly base*2^n, MaxDelay=120s).
        Require(data.DelayMs(0) == 1000, "exp retry#1 = 1s");
        Require(data.DelayMs(1) == 2000, "exp retry#2 = 2s");
        Require(data.DelayMs(2) == 4000, "exp retry#3 = 4s");
        Require(data.DelayMs(3) == 8000, "exp retry#4 = 8s");
        Require(data.DelayMs(7) == 120000, "exp clamps to 2min (128s -> 120s)");
        Require(data.DelayMs(20) == 120000, "exp stays clamped at 2min");

        // Linear backoff: 1s, 2s, 3s ... clamped at 2min (Polly base*(n+1)).
        Require(commands.DelayMs(0) == 1000, "lin retry#1 = 1s");
        Require(commands.DelayMs(1) == 2000, "lin retry#2 = 2s");
        Require(commands.DelayMs(2) == 3000, "lin retry#3 = 3s");
        Require(commands.DelayMs(119) == 120000, "lin retry#120 = 2min");
        Require(commands.DelayMs(200) == 120000, "lin clamps to 2min");
    }

    // Concatenate every recorded payload so a test can assert which values survived the queue.
    std::string AllSentPayloads(hsm_collector_t* collector)
    {
        std::string all;
        const auto count = hsm_collector_sent_count(collector);
        for (size_t index = 0; index < count; ++index)
        {
            all += SentJson(collector, index);
            all += '\n';
        }

        return all;
    }

    // Build options with explicit pipeline limits (mirrors create_collector_with_limits): a
    // recording sender, a small package size, and a short collect period for prompt dispatch.
    hsm_collector_options_t LimitsOptions(int32_t max_queue_size, int32_t max_values_in_package, int32_t period_ms)
    {
        auto options = TestOptions();
        options.max_queue_size = max_queue_size;
        options.max_values_in_package = max_values_in_package;
        options.package_collect_period_ms = period_ms;
        return options;
    }

    // #1088 (retry meets a FULL buffer): a failed batch that comes back to an already-full queue is
    // dropped — the retry is the oldest data, so it is dropped rather than evicting a queued value.
    // This is the ONLY case a retry is ever dropped; below capacity the retry is always kept (see
    // NativeRetryBelowCapacityIsAlwaysRedelivered).
    //
    // Deterministic staging via the hang seam: the send of the first batch hangs in flight, holding
    // it "out" of the queue while the queue is refilled to capacity, then the hang is released as a
    // failure so the batch re-enqueues into a full queue.
    void NativeRetryMeetingFullQueueIsDroppedNotEvictingQueuedValues()
    {
        // queue cap 4, batch 2, short period. Values: 1,2 (first batch, hangs in flight) | 3,4 (left
        // queued) | 5,6 (added while [1,2] hangs) -> buffer full at 4 when [1,2] comes back.
        const auto options = LimitsOptions(/*max_queue_size=*/4, /*max_values_in_package=*/2, /*period_ms=*/20);
        CollectorHandle collector = CreateCollector(options);
        SensorHandle sensor = CreateIntSensor(collector.value, "pipeline/1088");

        hsm_collector_set_send_hang(collector.value, true);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        for (int value : { 1, 2, 3, 4 })
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add failed");

        // Generous barrier over the 20ms period: the worker has woken, popped [1,2], and is now
        // hanging in flight. 3,4 remain queued.
        std::this_thread::sleep_for(std::chrono::milliseconds(300));

        // Added while the first batch hangs -> these fill the queue back to capacity (4).
        for (int value : { 5, 6 })
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add failed");

        // Release the hang AS A FAILURE so [1,2] re-enqueues into a FULL queue -> #1088 backstop
        // drops both (they are the oldest data). Then 3,4,5,6 send cleanly.
        hsm_collector_set_send_fail_next(collector.value, 1);
        hsm_collector_set_send_hang(collector.value, false);

        Require(WaitForSentCountEquals(collector.value, 4), "exactly the four survivors should be delivered");

        const auto sent = AllSentPayloads(collector.value);
        NotContains(sent, "\"Value\":1,");
        NotContains(sent, "\"Value\":2,");
        Contains(sent, "\"Value\":3,");
        Contains(sent, "\"Value\":4,");
        Contains(sent, "\"Value\":5,");
        Contains(sent, "\"Value\":6,");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // Monitoring-history contract: BELOW capacity a failed retry is NEVER dropped, even when fresher
    // values arrived while its send was in flight. Every value is delivered (at-least-once); the only
    // drop path is a full buffer (NativeRetryMeetingFullQueueIsDroppedNotEvictingQueuedValues).
    void NativeRetryBelowCapacityIsAlwaysRedelivered()
    {
        // Huge cap (capacity never bites), batch 1 so value 1 is the lone in-flight retry. 2,3 arrive
        // while 1's send hangs — under the old #1090 filter 1 would have been dropped; now it is kept.
        const auto options = LimitsOptions(/*max_queue_size=*/20000, /*max_values_in_package=*/1, /*period_ms=*/20);
        CollectorHandle collector = CreateCollector(options);
        SensorHandle sensor = CreateIntSensor(collector.value, "pipeline/at-least-once");

        hsm_collector_set_send_hang(collector.value, true);
        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");

        Require(hsm_sensor_add_int(sensor.value, 1, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add failed");

        // Barrier: the worker has popped [1] and is hanging in flight.
        std::this_thread::sleep_for(std::chrono::milliseconds(300));

        // Fresher values arrive while 1 is in flight (and become the queue head).
        for (int value : { 2, 3 })
            Require(hsm_sensor_add_int(sensor.value, value, HSM_SENSOR_STATUS_OK, "") == HSM_RESULT_OK, "add failed");

        // Release as a failure: [1] re-enqueues. The buffer is far below capacity, so 1 is KEPT and
        // retried — all three values are delivered, none dropped.
        hsm_collector_set_send_fail_next(collector.value, 1);
        hsm_collector_set_send_hang(collector.value, false);

        Require(WaitForSentCountEquals(collector.value, 3), "all three values must be delivered (at-least-once)");

        const auto sent = AllSentPayloads(collector.value);
        Contains(sent, "\"Value\":1,");
        Contains(sent, "\"Value\":2,");
        Contains(sent, "\"Value\":3,");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");
    }

    // ---- #1100 public C++ wrapper tests -----------------------------------------------------
    // The RAII wrapper (hsm_collector.hpp) is a thin convenience layer over the C ABI; it must add
    // NO wire behavior. These tests pin that by building twin sensors — one via the wrapper, one via
    // the raw C ABI on an identically-configured collector — and asserting byte-identical
    // registration payloads (hsm_sensor_test_wire_registration_json is deterministic, no
    // per-post timestamp), plus the RAII lifetime and std::function-bridging contracts.

    namespace hc = hsm::collector;

    hc::CollectorOptions WrapperTestOptions()
    {
        hc::CollectorOptions options;
        options.access_key = "test-key";
        options.server_address = "https://localhost";
        options.port = 443;
        options.module = "conformance-module";
        options.computer_name = "conformance-host";
        options.max_values_in_package = 50;
        options.package_collect_period_ms = 20;
        return options;
    }

    void RequireSameRegistration(hsm_sensor_t* wrapper_sensor, hsm_sensor_t* abi_sensor, const char* what)
    {
        const std::string wrapper_json = hsm_sensor_test_wire_registration_json(wrapper_sensor);
        const std::string abi_json = hsm_sensor_test_wire_registration_json(abi_sensor);
        if (wrapper_json != abi_json)
            throw std::runtime_error(
                std::string("wrapper/ABI registration mismatch for ") + what + "\nwrapper: " + wrapper_json + "\nABI:     " + abi_json);
    }

    // Build twin sensors (wrapper + raw ABI) for every sensor type and assert the registration
    // payloads are byte-identical — proving the wrapper's type/options/enum lowering matches the ABI.
    void NativeWrapperRegistrationMatchesAbi()
    {
        CollectorHandle abi = CreateCollector(); // raw ABI side (TestOptions == WrapperTestOptions)
        hc::Collector wrapper(WrapperTestOptions());

        // Plain instant sensors.
        {
            SensorHandle a = CreateBoolSensor(abi.value, "w/bool");
            auto w = wrapper.CreateBoolSensor("w/bool");
            RequireSameRegistration(w.handle(), a.value, "bool");
        }
        {
            SensorHandle a = CreateIntSensor(abi.value, "w/int");
            auto w = wrapper.CreateIntSensor("w/int");
            RequireSameRegistration(w.handle(), a.value, "int");
        }
        {
            SensorHandle a = CreateDoubleSensor(abi.value, "w/double");
            auto w = wrapper.CreateDoubleSensor("w/double");
            RequireSameRegistration(w.handle(), a.value, "double");
        }
        {
            SensorHandle a = CreateStringSensor(abi.value, "w/string");
            auto w = wrapper.CreateStringSensor("w/string");
            RequireSameRegistration(w.handle(), a.value, "string");
        }

        // Enum sensor with an EnumOptions table.
        {
            hsm_enum_option_t opts[2] = {
                { 1, "A", 10, "da" },
                { 2, "B", 20, "db" },
            };
            hsm_sensor_t* as = nullptr;
            Require(
                hsm_collector_create_enum_sensor_with_options(abi.value, "w/enum", "e", opts, 2, &as) == HSM_RESULT_OK,
                "abi enum create");
            SensorHandle a{ as };

            std::vector<hc::EnumOption> w_opts = {
                { 1, "A", 10, "da" },
                { 2, "B", 20, "db" },
            };
            auto w = wrapper.CreateEnumSensor("w/enum", "e", w_opts);
            RequireSameRegistration(w.handle(), a.value, "enum-with-options");
        }

        // TimeSpan / Version instant sensors.
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_timespan_sensor(abi.value, "w/ts", &as) == HSM_RESULT_OK, "abi timespan create");
            SensorHandle a{ as };
            auto w = wrapper.CreateTimeSpanSensor("w/ts");
            RequireSameRegistration(w.handle(), a.value, "timespan");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_version_sensor(abi.value, "w/ver", &as) == HSM_RESULT_OK, "abi version create");
            SensorHandle a{ as };
            auto w = wrapper.CreateVersionSensor("w/ver");
            RequireSameRegistration(w.handle(), a.value, "version");
        }

        // Full SensorOptions surface — proves SensorOptions::ToNative() matches a hand-built struct.
        {
            hsm_sensor_options_t ro = hsm_sensor_options_default();
            ro.ttl_ms = 60000;
            ro.unit = 3; // MB
            ro.description = "d";
            ro.keep_history_ms = 600000;
            ro.self_destroy_ms = 1200000;
            ro.display_unit = 3;
            ro.statistics = 1; // EMA
            ro.is_singleton = 1;
            ro.aggregate_data = 1;
            ro.enable_grafana = 1;
            hsm_sensor_t* as = nullptr;
            Require(
                hsm_collector_create_sensor_with_options(abi.value, "w/opts", HSM_SENSOR_TYPE_INT, &ro, &as) == HSM_RESULT_OK,
                "abi options create");
            SensorHandle a{ as };

            hc::SensorOptions wo;
            wo.ttl = std::chrono::milliseconds(60000);
            wo.unit = hc::Unit::MB;
            wo.description = "d";
            wo.keep_history = std::chrono::milliseconds(600000);
            wo.self_destroy = std::chrono::milliseconds(1200000);
            wo.display_unit = hc::Unit::MB;
            wo.ema_statistics = true;
            wo.is_singleton = true;
            wo.aggregate_data = true;
            wo.enable_grafana = true;
            auto w = wrapper.CreateIntSensor("w/opts", wo);
            RequireSameRegistration(w.handle(), a.value, "int-with-options");
        }

        // Last-value, bar, rate, file, service-commands.
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_last_value_int_sensor(abi.value, "w/lvi", 7, &as) == HSM_RESULT_OK, "abi lv create");
            SensorHandle a{ as };
            auto w = wrapper.CreateLastValueIntSensor("w/lvi", 7);
            RequireSameRegistration(w.handle(), a.value, "last-value-int");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_int_bar_sensor(abi.value, "w/ibar", 300000, 15000, &as) == HSM_RESULT_OK, "abi ibar create");
            SensorHandle a{ as };
            hc::BarOptions bo;
            bo.bar_period = std::chrono::milliseconds(300000);
            bo.post_period = std::chrono::milliseconds(15000);
            auto w = wrapper.CreateIntBarSensor("w/ibar", bo);
            RequireSameRegistration(w.handle(), a.value, "int-bar");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_double_bar_sensor(abi.value, "w/dbar", 300000, 15000, 2, &as) == HSM_RESULT_OK, "abi dbar create");
            SensorHandle a{ as };
            hc::BarOptions bo;
            bo.bar_period = std::chrono::milliseconds(300000);
            bo.post_period = std::chrono::milliseconds(15000);
            bo.precision = 2;
            auto w = wrapper.CreateDoubleBarSensor("w/dbar", bo);
            RequireSameRegistration(w.handle(), a.value, "double-bar");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_rate_sensor(abi.value, "w/rate", 15000, &as) == HSM_RESULT_OK, "abi rate create");
            SensorHandle a{ as };
            auto w = wrapper.CreateRateSensor("w/rate");
            RequireSameRegistration(w.handle(), a.value, "rate");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_file_sensor(abi.value, "w/file", "name", "ext", &as) == HSM_RESULT_OK, "abi file create");
            SensorHandle a{ as };
            auto w = wrapper.CreateFileSensor("w/file", "name", "ext");
            RequireSameRegistration(w.handle(), a.value, "file");
        }
        {
            hsm_sensor_t* as = nullptr;
            Require(hsm_collector_create_service_commands_sensor(abi.value, &as) == HSM_RESULT_OK, "abi service-cmd create");
            SensorHandle a{ as };
            auto w = wrapper.CreateServiceCommandsSensor();
            RequireSameRegistration(w.handle(), a.value, "service-commands");
        }
    }

    // Build the same canonical data+TTL alert via the fluent AlertBuilder AND via the raw alert ABI
    // on twin sensors; the registration payloads must be byte-identical (AlertBuilder lowers exactly).
    void NativeWrapperAlertBuilderMatchesAbi()
    {
        CollectorHandle abi = CreateCollector();
        hc::Collector wrapper(WrapperTestOptions());

        hsm_sensor_options_t ro = hsm_sensor_options_default();
        ro.unit = 3; // MB
        ro.description = "d";
        hsm_sensor_t* as = nullptr;
        Require(
            hsm_collector_create_sensor_with_options(abi.value, "p/alert", HSM_SENSOR_TYPE_INT, &ro, &as) == HSM_RESULT_OK,
            "abi alert sensor create");
        SensorHandle a{ as };

        hsm_alert_t* data = nullptr;
        Require(hsm_collector_create_alert(abi.value, HSM_ALERT_KIND_INSTANT, &data) == HSM_RESULT_OK, "abi data alert");
        hsm_alert_add_condition(data, HSM_ALERT_COMBINATION_AND, HSM_ALERT_PROP_VALUE, HSM_ALERT_OP_GREATER_THAN, HSM_ALERT_TARGET_CONST, "42");
        hsm_alert_add_condition(data, HSM_ALERT_COMBINATION_OR, HSM_ALERT_PROP_STATUS, HSM_ALERT_OP_IS_OK, HSM_ALERT_TARGET_LAST_VALUE, nullptr);
        hsm_alert_set_sensor_error(data);
        hsm_alert_set_notification(data, "spike", HSM_ALERT_DESTINATION_ALL_CHATS);
        hsm_alert_set_icon(data, HSM_ALERT_ICON_WARNING);
        hsm_alert_set_confirmation_period(data, 300000);
        Require(hsm_sensor_attach_alert(a.value, data) == HSM_RESULT_OK, "abi attach data");

        hsm_alert_t* ttl = nullptr;
        Require(hsm_collector_create_alert(abi.value, HSM_ALERT_KIND_TTL, &ttl) == HSM_RESULT_OK, "abi ttl alert");
        hsm_alert_set_inactivity_period(ttl, 60000);
        hsm_alert_set_notification(ttl, "inactive", HSM_ALERT_DESTINATION_FROM_PARENT);
        Require(hsm_sensor_attach_alert(a.value, ttl) == HSM_RESULT_OK, "abi attach ttl");

        hc::SensorOptions wo;
        wo.unit = hc::Unit::MB;
        wo.description = "d";
        auto w = wrapper.CreateIntSensor("p/alert", wo);

        auto w_data = wrapper.CreateAlert(hc::AlertKind::Instant)
                          .If(hc::AlertProperty::Value, hc::AlertOperation::GreaterThan, "42")
                          .IfLastValue(hc::AlertProperty::Status, hc::AlertOperation::IsOk, hc::AlertCombination::Or)
                          .AsSensorError()
                          .ThenNotify("spike", hc::AlertDestination::AllChats)
                          .WithIcon(hc::AlertIcon::Warning)
                          .WithConfirmationPeriod(std::chrono::milliseconds(300000));
        w.AttachAlert(w_data);

        auto w_ttl = wrapper.CreateAlert(hc::AlertKind::Ttl)
                         .WithInactivityPeriod(std::chrono::milliseconds(60000))
                         .ThenNotify("inactive", hc::AlertDestination::FromParent);
        w.AttachAlert(w_ttl);

        RequireSameRegistration(w.handle(), a.value, "alert-builder");
    }

    // The value-add path forwards 1:1 to the ABI: a wrapper-posted value reaches the sender.
    void NativeWrapperValuePathPostsThrough()
    {
        hc::Collector c(WrapperTestOptions());
        auto sensor = c.CreateIntSensor("w/path/int");
        c.Start();
        sensor.AddValue(123, hc::SensorStatus::Ok, "hi");
        Require(WaitForSentCountEquals(c.handle(), 1), "wrapper value was not dispatched");
        Contains(c.SentJson(0), "\"Value\":123,");
        c.Stop();
    }

    // RAII: moving a sensor and the collector keeps the underlying handles valid and posting; Dispose
    // is terminal.
    void NativeWrapperLifetimeMoveSemantics()
    {
        hc::Collector c(WrapperTestOptions());
        auto sensor = c.CreateIntSensor("w/move/int");

        hc::IntSensor moved_sensor = std::move(sensor);
        hc::Collector moved_collector = std::move(c);

        moved_collector.Start();
        moved_sensor.AddValue(5);
        Require(WaitForSentCountEquals(moved_collector.handle(), 1), "moved wrapper must still post");
        moved_collector.Stop();

        moved_collector.Dispose();
        Require(moved_collector.Status() == hc::CollectorStatus::Disposed, "dispose must be terminal");
    }

    // Every std::function callback fires through its trampoline: lifecycle listener, logger,
    // function sensor, and the metric-source factory (with recreate-on-throw).
    void NativeWrapperCallbacksBridgeStdFunction()
    {
        auto options = WrapperTestOptions();
        options.exception_deduplicator_window_ms = 0; // log every error
        hc::Collector c(options);

        std::vector<hc::CollectorStatus> transitions;
        c.AddLifecycleListener([&](hc::CollectorStatus status) { transitions.push_back(status); });

        std::vector<std::string> logs;
        c.SetLogger([&](hc::LogLevel, const std::string& message) { logs.push_back(message); });

        std::atomic<int> calls{ 0 };
        auto fn = c.CreateFunctionSensor("w/fn", std::chrono::milliseconds(20), [&]() -> std::int32_t { return ++calls; });

        c.Start();
        Require(WaitForSentCountAtLeast(c.handle(), 1, 2000), "function sensor must post through the wrapper");
        hsm_collector_test_log_error(c.handle(), "wrapper-log");
        c.Stop();

        Require(!transitions.empty(), "lifecycle listener must fire through the wrapper");
        Require(calls.load() > 0, "function sensor callback must be invoked");
        bool saw_log = false;
        for (const auto& message : logs)
            if (message.find("wrapper-log") != std::string::npos)
                saw_log = true;
        Require(saw_log, "logger must receive the error through the wrapper");

        // Metric-source factory via std::function: first source throws on its 2nd read -> recreate.
        int creates = 0;
        c.SetMetricSourceFactory([&](const std::string&) -> std::unique_ptr<hc::IMetricSource> {
            ++creates;
            const bool first = creates == 1;
            struct Source : hc::IMetricSource
            {
                int reads = 0;
                bool first;
                explicit Source(bool f)
                    : first(f)
                {
                }
                std::optional<double> Read() override
                {
                    ++reads;
                    if (first && reads == 2)
                        throw std::runtime_error("boom");
                    return static_cast<double>(reads);
                }
            };
            return std::make_unique<Source>(first);
        });

        double values[8] = { 0 };
        std::int32_t recreated = -1;
        const std::int32_t collected = hsm_collector_test_drive_metric_source(c.handle(), "w/metric", 4, values, &recreated);
        Require(collected == 3, "metric factory must yield three OK samples through the wrapper");
        Require(recreated == 1, "metric factory must recreate once on the thrown read error");
        Require(creates == 2, "metric factory std::function invoked for initial + recreate");
    }

    // ------- SelectTopN unit tests (cpu_top.cpp — portable, no Win32 needed) ---------

    static hsm::collector::CpuUsage MakeCpuUsage(const char* name, double percent)
    {
        hsm::collector::CpuUsage u;
        u.name = name;
        u.percent = percent;
        return u;
    }

    static void SelectTopNSelectsBusiestAboveThreshold()
    {
        using namespace hsm::collector;

        std::map<std::string, CpuUsage> by_name;
        by_name["chrome.exe"] = MakeCpuUsage("chrome.exe", 20.0);
        by_name["node.exe"] = MakeCpuUsage("node.exe", 15.0);
        by_name["git.exe"] = MakeCpuUsage("git.exe", 0.5); // below 1.0% threshold
        by_name["devenv.exe"] = MakeCpuUsage("devenv.exe", 5.0);
        by_name["code.exe"] = MakeCpuUsage("code.exe", 10.0);

        // Top 3, threshold 1.0% — git.exe excluded, rest ordered by percent desc.
        auto top3 = SelectTopN(by_name, 3, 1.0);
        Require(top3.size() == 3, "SelectTopN: count cap should yield 3");
        Require(top3[0].name == "chrome.exe", "SelectTopN: busiest first");
        Require(top3[1].name == "node.exe", "SelectTopN: second busiest");
        Require(top3[2].name == "code.exe", "SelectTopN: third busiest");

        // Threshold filters — requesting more than available above threshold.
        auto topAll = SelectTopN(by_name, 10, 1.0);
        Require(topAll.size() == 4, "SelectTopN: threshold=1.0 excludes git.exe");
        for (const auto& u : topAll)
            Require(u.percent >= 1.0, "SelectTopN: every returned entry must be >= threshold");

        // count=0 returns empty.
        Require(SelectTopN(by_name, 0, 0.0).empty(), "SelectTopN: count=0 must return empty");

        // count<0 returns empty.
        Require(SelectTopN(by_name, -1, 0.0).empty(), "SelectTopN: count<0 must return empty");

        // Tie-break: equal percent -> ascending by name for stable output.
        std::map<std::string, CpuUsage> tied;
        tied["z.exe"] = MakeCpuUsage("z.exe", 5.0);
        tied["a.exe"] = MakeCpuUsage("a.exe", 5.0);
        tied["m.exe"] = MakeCpuUsage("m.exe", 5.0);
        auto tie3 = SelectTopN(tied, 3, 0.0);
        Require(tie3.size() == 3, "SelectTopN tie-break: 3 entries");
        Require(tie3[0].name == "a.exe", "SelectTopN tie-break: a before m");
        Require(tie3[1].name == "m.exe", "SelectTopN tie-break: m before z");
        Require(tie3[2].name == "z.exe", "SelectTopN tie-break: z last");
    }

    // Rate API parity with the managed RateSensorOptions: the default cadence (1 minute, not the
    // generic 15 s), the M1/M5 convenience creators (which always register an empty Description, vs
    // null for a bare CreateRateSensor), and the full registration surface lowered onto a rate sensor.
    void NativeRateOptionsParity()
    {
        Require(
            hc::RateOptions{}.post_period == std::chrono::minutes(1),
            "RateOptions default post period must be 1 minute (managed RateSensorOptions parity)");

        hc::Collector collector(WrapperTestOptions());

        // Bare CreateRateSensor: OriginalUnit ValueInSecond (3000), DisplayUnit 0, Description null.
        auto def = collector.CreateRateSensor("rate/def");
        const std::string def_json = hsm_sensor_test_wire_registration_json(def.handle());
        Contains(def_json, "\"SensorType\":9");
        Contains(def_json, "\"OriginalUnit\":3000");
        Contains(def_json, "\"DisplayUnit\":0");
        Contains(def_json, "\"Description\":null");

        // M1/M5: empty Description (the managed convenience overloads set Description = "").
        auto m1 = collector.CreateM1RateSensor("rate/m1");
        Contains(hsm_sensor_test_wire_registration_json(m1.handle()), "\"Description\":\"\"");
        auto m5 = collector.CreateM5RateSensor("rate/m5");
        Contains(hsm_sensor_test_wire_registration_json(m5.handle()), "\"Description\":\"\"");

        // Full surface lowers onto the rate registration (TTL / unit / display-unit / aggregate / EMA).
        hc::RateOptions opts;
        opts.ttl = std::chrono::milliseconds(120000);
        opts.unit = hc::Unit::MB;
        opts.display_unit = hc::RateDisplayUnit::PerMinute;
        opts.aggregate_data = true;
        opts.ema_statistics = true;
        auto full = collector.CreateRateSensor("rate/full", opts);
        const std::string full_json = hsm_sensor_test_wire_registration_json(full.handle());
        Contains(full_json, "\"OriginalUnit\":3,");
        Contains(full_json, "\"DisplayUnit\":1");
        Contains(full_json, "\"AggregateData\":true");
        Contains(full_json, "\"Statistics\":1");
        Contains(full_json, "\"TTLs\":[1200000000]");
    }

#if defined(_WIN32)
    // The opt-in TCP connection failure rate sensor registers a Rate sensor (type 9) synchronously at
    // Start, anchored under .computer/Network, displayed per minute. The live PDH/Win32 delta is
    // non-deterministic host state, so only the registration is asserted — the same approach the
    // network-speed / top-CPU owned-thread features take (no deterministic value assertion).
    void NativeTcpFailureRateSensorRegisters()
    {
        hc::Collector collector(WrapperTestOptions());
        collector.EnableTcpConnectionFailureRateSensor(std::chrono::milliseconds(60000));
        collector.Start();

        bool found = false;
        for (std::size_t i = 0; i < collector.RegistrationCount(); ++i)
        {
            const std::string json = collector.RegistrationJson(i);
            if (json.find("Connection failures rate") != std::string::npos)
            {
                Contains(json, "\"SensorType\":9");
                Contains(json, "\"OriginalUnit\":3000");
                Contains(json, "\"DisplayUnit\":1");
                // Threshold alert rides the registration: Value (20) > (2) const "1", Error, 5-min confirm.
                Contains(json, "\"Operation\":2,\"Property\":20");
                Contains(json, "\"Target\":{\"Type\":0,\"Value\":\"1\"}");
                Contains(json, "\"ConfirmationPeriod\":3000000000");
                Contains(json, "TCP connection failures elevated");
                found = true;
            }
        }
        collector.Stop();
        Require(found, "TCP connection failure rate sensor must register a Rate sensor at Start");
    }
#endif

    // --- TcpFailureRateAccumulator: the portable baseline/delta/wrap/quiet math behind the TCP-failure-
    // rate sampler. The OS read (GetTcpStatisticsEx) is the only Windows-specific part; these cases drive
    // the accumulator with synthetic per-family readings so every branch is verified cross-platform.
    hsm::collector::TcpFailureRateAccumulator::FamilyReading TcpRead(std::uint64_t attempt_fails)
    {
        return { true, attempt_fails };
    }

    hsm::collector::TcpFailureRateAccumulator::FamilyReading TcpUnreadable()
    {
        return { false, 0 };
    }

    void RequireTcpDelta(const std::optional<double>& actual, double expected, const char* message)
    {
        Require(actual.has_value(), message);
        Require(actual.value() == expected, message);
    }

    void RequireTcpNothing(const std::optional<double>& actual, const char* message)
    {
        Require(!actual.has_value(), message);
    }

    // First readable tick seeds each family's baseline and posts nothing (a fresh sampler has no prior).
    void TcpFailureAccumulatorSeedsBaselineFirstTick()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        RequireTcpNothing(acc.Accumulate(TcpRead(100), TcpRead(5)),
                          "first readable tick must seed the baseline and return nullopt");
    }

    // After seeding, a growing counter posts the per-tick delta.
    void TcpFailureAccumulatorReturnsDeltaAfterSeed()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(0)); // seed v4=100, v6=0
        RequireTcpDelta(acc.Accumulate(TcpRead(107), TcpRead(0)), 7.0,
                        "delta after seed must equal the counter increase");
    }

    // IPv4 and IPv6 deltas are summed into one posted value.
    void TcpFailureAccumulatorSumsBothFamilies()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(200)); // seed
        RequireTcpDelta(acc.Accumulate(TcpRead(103), TcpRead(205)), 8.0,
                        "posted value must be the IPv4 (+3) and IPv6 (+5) deltas summed");
    }

    // A quiet interval (no new failures) posts nothing, so the rate window stays 0.
    void TcpFailureAccumulatorQuietIntervalReturnsNullopt()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(200)); // seed
        RequireTcpNothing(acc.Accumulate(TcpRead(100), TcpRead(200)),
                          "an unchanged counter must post nothing (zero delta)");
    }

    // A counter reset/wrap (current < prev) contributes 0 and re-baselines — never a false spike — and
    // the next tick resumes the delta from the post-reset baseline.
    void TcpFailureAccumulatorCounterResetContributesZero()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(200)); // seed
        RequireTcpNothing(acc.Accumulate(TcpRead(5), TcpRead(200)),
                          "a reset family must contribute 0 (no false spike), not dump its whole count");
        RequireTcpDelta(acc.Accumulate(TcpRead(8), TcpRead(200)), 3.0,
                        "delta must resume from the post-reset baseline (8 - 5), not the old one");
    }

    // A reset in one family does not mask the other family's real progress in the same tick.
    void TcpFailureAccumulatorResetInOneFamilyKeepsOtherDelta()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(200)); // seed
        RequireTcpDelta(acc.Accumulate(TcpRead(1), TcpRead(205)), 5.0,
                        "v4 reset contributes 0 while v6's +5 delta is still counted");
    }

    // An unreadable family keeps its own baseline: it contributes 0 for the blackout tick and, when it
    // returns, resumes from its pre-blackout baseline instead of dumping its cumulative count as a spike.
    void TcpFailureAccumulatorUnreadableFamilyKeepsBaseline()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(50)); // seed
        RequireTcpDelta(acc.Accumulate(TcpUnreadable(), TcpRead(52)), 2.0,
                        "an unreadable family contributes 0 while the readable one still posts its delta");
        RequireTcpDelta(acc.Accumulate(TcpRead(105), TcpRead(52)), 5.0,
                        "the returning family resumes from its own baseline (105 - 100), no false spike");
    }

    // Both families unreadable posts nothing and preserves both baselines across the blackout.
    void TcpFailureAccumulatorNeitherReadableReturnsNullopt()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        acc.Accumulate(TcpRead(100), TcpRead(200)); // seed
        RequireTcpNothing(acc.Accumulate(TcpUnreadable(), TcpUnreadable()),
                          "neither family readable must post nothing");
        RequireTcpDelta(acc.Accumulate(TcpRead(104), TcpRead(206)), 10.0,
                        "baselines must survive a fully-unreadable tick (+4 and +6 posted afterwards)");
    }

    // Each family seeds independently: a family absent at first seeds only when it first appears, while
    // the other family posts deltas throughout.
    void TcpFailureAccumulatorFamiliesSeedIndependently()
    {
        hsm::collector::TcpFailureRateAccumulator acc;
        RequireTcpNothing(acc.Accumulate(TcpRead(100), TcpUnreadable()),
                          "v4 seeds while v6 is absent -> nothing posted");
        RequireTcpDelta(acc.Accumulate(TcpRead(103), TcpUnreadable()), 3.0,
                        "v4 posts its delta while v6 has never been seen");
        RequireTcpNothing(acc.Accumulate(TcpRead(103), TcpRead(500)),
                          "v6's first appearance seeds its own baseline; v4 flat -> nothing posted");
        RequireTcpDelta(acc.Accumulate(TcpRead(103), TcpRead(504)), 4.0,
                        "v6 posts its delta from its own late baseline (504 - 500)");
    }

    // --- TcpFailureRateSampler: the portable seam between the family readers and the error report
    // (#1752). WindowsTcpFailureSampler only binds the two GetTcpStatisticsEx reads to it, so these
    // cases drive it with scripted readings and a recording reporter on every platform.

    // Neither family readable: reported on every such tick, the seeding one included, with the text
    // the managed monitor reports. Nothing is posted and both baselines survive the blackout.
    void TcpFailureSamplerReportsWhenNeitherFamilyIsReadable()
    {
        bool readable = false;
        std::uint64_t v4 = 100;
        std::uint64_t v6 = 200;
        std::vector<std::string> reports;
        hsm::collector::TcpFailureRateSampler sampler(
            [&] { return readable ? TcpRead(v4) : TcpUnreadable(); },
            [&] { return readable ? TcpRead(v6) : TcpUnreadable(); },
            [&](const std::string& message) { reports.push_back(message); });

        RequireTcpNothing(sampler.Sample(), "an unreadable seeding tick must post nothing");
        Require(reports.size() == 1, "the seeding tick must report that neither family could be read");
        Require(reports[0] == hsm::collector::kTcpNeitherFamilyReadableError, "the report must carry the shared message");
        Contains(reports[0], "neither IPv4 nor IPv6");

        readable = true;
        RequireTcpNothing(sampler.Sample(), "the first readable tick seeds the baselines");
        Require(reports.size() == 1, "a readable tick must report nothing");

        readable = false;
        RequireTcpNothing(sampler.Sample(), "neither family readable must post nothing");
        RequireTcpNothing(sampler.Sample(), "neither family readable must post nothing");
        Require(reports.size() == 3, "every tick on which neither family could be read must be reported");

        readable = true;
        v4 = 104;
        v6 = 206;
        RequireTcpDelta(sampler.Sample(), 10.0, "the baselines must survive the reported blackout (+4 and +6)");
        Require(reports.size() == 3, "a readable tick must report nothing");
    }

    // One unreadable family is not a fault (IPv6 not installed, for one): it sits the tick out
    // quietly while the other family's delta is still posted. Nor is a fully readable tick one.
    void TcpFailureSamplerStaysQuietWhenOneFamilyIsReadable()
    {
        bool v4_readable = true;
        bool v6_readable = true;
        std::uint64_t v4 = 100;
        std::uint64_t v6 = 50;
        std::vector<std::string> reports;
        hsm::collector::TcpFailureRateSampler sampler(
            [&] { return v4_readable ? TcpRead(v4) : TcpUnreadable(); },
            [&] { return v6_readable ? TcpRead(v6) : TcpUnreadable(); },
            [&](const std::string& message) { reports.push_back(message); });

        RequireTcpNothing(sampler.Sample(), "the first tick seeds the baselines");

        v4_readable = false;
        v6 = 52;
        RequireTcpDelta(sampler.Sample(), 2.0, "IPv6 still posts its delta while IPv4 cannot be read");

        v4_readable = true;
        v6_readable = false;
        v4 = 105;
        RequireTcpDelta(sampler.Sample(), 5.0, "IPv4 still posts its delta while IPv6 cannot be read");

        v6_readable = true;
        v6 = 53;
        RequireTcpDelta(sampler.Sample(), 1.0, "both families readable posts the summed delta");

        Require(reports.empty(), "a tick with at least one readable family must report nothing");
    }

    // The report goes to the collector's deduplicated error channel, the one the sampler loop hands
    // it to: a blackout of any length is one line per window, not one per tick.
    void TcpFailureSamplerReportCollapsesInTheCollectorErrorChannel()
    {
        std::vector<std::string> logs;
        auto options = TestOptions();
        options.exception_deduplicator_window_ms = 3600000; // 1 h: nothing expires during the test
        auto collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t, const char* message, void* ud) {
                static_cast<std::vector<std::string>*>(ud)->emplace_back(message);
            },
            &logs);

        hsm_collector_t* handle = collector.value;
        hsm::collector::TcpFailureRateSampler sampler(
            [] { return TcpUnreadable(); },
            [] { return TcpUnreadable(); },
            [handle](const std::string& message) { hsm_collector_test_log_error(handle, message.c_str()); });

        for (int i = 0; i < 5; ++i)
            RequireTcpNothing(sampler.Sample(), "neither family readable must post nothing");

        Require(logs.size() == 1, "a run of unreadable ticks within the window must collapse to one error line");
        Require(logs[0] == hsm::collector::kTcpNeitherFamilyReadableError, "the first occurrence is logged verbatim");
    }

#if defined(_WIN32)
    // #1752: the sensor is asked for more than once. The first period stays, as in the managed
    // AddNetworkConnectionFailuresRate: the same period again is silent, another period is reported
    // once and not applied. The call keeps the result code it always had for a repeat before Start
    // (HSM_RESULT_OK), and a call after Start is still HSM_RESULT_INVALID_STATE. The registration
    // does not carry the period, so the period that won is read through the test seam.
    void NativeTcpFailureRateRepeatedEnableKeepsTheFirstPeriod()
    {
        std::vector<std::pair<hsm_log_level_t, std::string>> logs;
        auto options = TestOptions();
        options.exception_deduplicator_window_ms = 3600000; // 1 h: nothing expires during the test
        auto collector = CreateCollector(options);
        hsm_collector_set_logger(
            collector.value,
            [](hsm_log_level_t level, const char* message, void* ud) {
                static_cast<std::vector<std::pair<hsm_log_level_t, std::string>>*>(ud)->emplace_back(level, message);
            },
            &logs);

        const auto not_applied_reports = [&logs] {
            std::vector<std::string> found;
            for (const auto& [level, message] : logs)
                if (level == HSM_LOG_LEVEL_ERROR && message.find("TCP connection failure rate sensor was already enabled") != std::string::npos)
                    found.push_back(message);
            return found;
        };

        Require(hsm_collector_test_tcp_failure_rate_period_ms(collector.value) == 0, "the sensor must start out disabled");

        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 60000) == HSM_RESULT_OK, "the first enable failed");
        Require(hsm_collector_test_tcp_failure_rate_period_ms(collector.value) == 60000, "the first request sets the period");

        // The same request again changes nothing and is nothing to report.
        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 60000) == HSM_RESULT_OK, "repeating the same period must succeed");
        Require(hsm_collector_test_tcp_failure_rate_period_ms(collector.value) == 60000, "the period must be unchanged by the same request");
        Require(not_applied_reports().empty(), "the same period again must be silent");

        // Another period: not applied, reported once, and the call still succeeds.
        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 5000) == HSM_RESULT_OK, "a repeat with another period must keep succeeding");
        Require(hsm_collector_test_tcp_failure_rate_period_ms(collector.value) == 60000, "the first period must stay when another one is asked for");
        {
            const auto reports = not_applied_reports();
            Require(reports.size() == 1, "a request with another period must be reported once");
            Contains(reports[0], "already enabled with a period of 60000 ms");
            Contains(reports[0], "the period of 5000 ms of the second request is not applied");
        }
        Require(std::string(hsm_collector_last_error(collector.value)).empty(), "a successful repeat must leave no last error");

        // A period that cannot be used is refused on a repeated call as on the first.
        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 0) == HSM_RESULT_INVALID_ARGUMENT, "a zero period must be refused on a repeat too");

        Require(hsm_collector_start(collector.value) == HSM_RESULT_OK, "start failed");
        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 5000) == HSM_RESULT_INVALID_STATE, "a call after Start must still be refused");

        std::size_t registered = 0;
        for (std::size_t i = 0; i < hsm_collector_registration_count(collector.value); ++i)
        {
            const char* json = nullptr;
            Require(hsm_collector_get_registration_json(collector.value, i, &json) == HSM_RESULT_OK, "registration read failed");
            if (std::string(json).find("Connection failures rate") != std::string::npos)
                ++registered;
        }
        Require(registered == 1, "repeated requests must leave exactly one rate sensor");

        Require(hsm_collector_stop(collector.value) == HSM_RESULT_OK, "stop failed");

        // The first period is the collector's for good, as the managed monitor stays in the
        // storage across a stop: a request between two runs does not replace it either.
        Require(hsm_collector_enable_tcp_connection_failure_rate_sensor(collector.value, 7000) == HSM_RESULT_OK, "a repeat after Stop must succeed");
        Require(hsm_collector_test_tcp_failure_rate_period_ms(collector.value) == 60000, "the first period must stay across a stop");
        Require(not_applied_reports().size() == 2, "the request after Stop must be reported as not applied");
    }
#endif

    // ---- Linux /proc parsers (#1414) ------------------------------------------------------------
    // Algorithm-equivalence fixtures for the Linux metric sources. Rule #10 requires the native and
    // managed sensors to read the same OS truth AND run a mirrored algorithm. For the proc_stat_* and
    // proc_meminfo_* cases the SAMPLE TEXT AND EXPECTED NUMBERS are copied verbatim from the managed
    // reference suite (src/collector/HSMDataCollector.Tests/ProcParsersTests.cs), so the two
    // implementations are asserted against the same fixture values. The proc_self_stat_* and
    // process_cpu_usage_* cases have NO managed counterpart (the managed sensors read those fields
    // through System.Diagnostics.Process), so they pin the native side against the documented
    // /proc/<pid>/stat layout and the UnixProcessCpu formula instead. Portable: pure functions over
    // sample text, so they run on every CI lane, not only Linux.

    void RequireProcDouble(const std::optional<double>& actual, double expected, const char* message)
    {
        Require(actual.has_value(), message);
        Require(std::fabs(actual.value() - expected) < 1e-9, message);
    }

    // ProcParsersTests.ProcStat_parses_aggregate_cpu_line: idle is the idle field ONLY (iowait counts
    // as busy); total sums every field. Per-core "cpu0" lines must not disturb the aggregate.
    void ProcStatParsesAggregateCpuLine()
    {
        const auto times = hsm::collector::ParseProcStatCpuTimes(
            "cpu  100 0 50 1000 20 0 5 0 0 0\ncpu0 50 0 25 500 10 0 2 0 0 0\n");
        Require(times.has_value(), "aggregate cpu line must parse");
        Require(times->idle == 1000.0, "idle must be the idle field only (iowait stays busy)");
        Require(times->total == 1175.0, "total must be 100+0+50+1000+20+0+5 = 1175");
    }

    // ProcParsersTests.ProcStat_excludes_guest_fields_from_total: Linux folds guest into user and
    // guest_nice into nice, so counting them again would inflate the total.
    void ProcStatExcludesGuestFieldsFromTotal()
    {
        const auto times = hsm::collector::ParseProcStatCpuTimes("cpu  100 20 50 1000 20 0 5 0 30 10\n");
        Require(times.has_value(), "guest-carrying cpu line must parse");
        Require(times->idle == 1000.0, "idle unchanged by the guest fields");
        Require(times->total == 1195.0, "guest(30)/guest_nice(10) must be excluded -> 1195");
    }

    // ProcParsersTests.ProcStat_handles_crlf + ProcStat_ignores_per_core_lines_and_requires_aggregate_first
    // + ProcStat_returns_null_for_unparseable_input.
    void ProcStatRejectsNonAggregateAndMalformedInput()
    {
        const auto crlf = hsm::collector::ParseProcStatCpuTimes("cpu  100 0 50 1000 20 0 5 0 0 0\r\n");
        Require(crlf.has_value() && crlf->idle == 1000.0 && crlf->total == 1175.0, "CRLF input must parse identically");

        Require(!hsm::collector::ParseProcStatCpuTimes("cpu0 50 0 25 500 10 0 2 0 0 0\ncpu  100 0 50 1000 20 0 5 0 0 0\n").has_value(),
                "a leading per-core line must not be read as the aggregate");
        Require(!hsm::collector::ParseProcStatCpuTimes("").has_value(), "empty content -> no value");
        Require(!hsm::collector::ParseProcStatCpuTimes("garbage line\n").has_value(), "non-cpu line -> no value");
        Require(!hsm::collector::ParseProcStatCpuTimes("cpu  100 abc 50 1000\n").has_value(), "non-numeric field -> no value");
    }

    // ProcParsersTests.CpuUsage_first_sample_after_baseline_computes_busy_percent / _full_load_ /
    // _idle_reads_zero_percent: the normal delta path.
    void ProcStatCpuUsageComputesBusyPercentFromDelta()
    {
        hsm::collector::ProcStatCpuUsage half("cpu 100 0 0 900 0 0 0 0 0 0\n");
        // total +100, idle +50 -> 50% busy.
        RequireProcDouble(half.NextBusyPercent("cpu 150 0 0 950 0 0 0 0 0 0\n"), 50.0, "50% busy from a half-idle delta");

        hsm::collector::ProcStatCpuUsage full("cpu 100 0 0 900 0 0 0 0 0 0\n");
        RequireProcDouble(full.NextBusyPercent("cpu 200 0 0 900 0 0 0 0 0 0\n"), 100.0, "idle flat -> 100% busy");

        hsm::collector::ProcStatCpuUsage idle("cpu 100 0 0 900 0 0 0 0 0 0\n");
        RequireProcDouble(idle.NextBusyPercent("cpu 100 0 0 1000 0 0 0 0 0 0\n"), 0.0, "all-idle delta -> 0% busy");

        // ProcParsersTests.CpuUsage_counts_iowait_as_busy.
        hsm::collector::ProcStatCpuUsage iowait("cpu 0 0 0 1000 0 0 0 0 0 0\n");
        RequireProcDouble(iowait.NextBusyPercent("cpu 0 0 0 1000 100 0 0 0 0 0\n"), 100.0, "iowait counts as busy");
    }

    // ProcParsersTests.CpuUsage_clamps_lower_bound_to_zero: a CPU going offline can make the idle
    // delta exceed the total delta; the raw busy% is then negative and must clamp to 0 rather than
    // post a nonsensical value.
    void ProcStatCpuUsageClampsAndSkipsDegenerateSamples()
    {
        hsm::collector::ProcStatCpuUsage clamp("cpu 100 0 0 1000 0 0 0 0 0 0\n");
        RequireProcDouble(clamp.NextBusyPercent("cpu 0 0 0 1120 0 0 0 0 0 0\n"), 0.0,
                          "idleDelta > totalDelta (CPU-count change) must clamp to 0, not go negative");

        // ProcParsersTests.CpuUsage_returns_null_on_counter_reset_negative_delta.
        hsm::collector::ProcStatCpuUsage reset("cpu 500 0 0 1000 0 0 0 0 0 0\n");
        Require(!reset.NextBusyPercent("cpu 10 0 0 100 0 0 0 0 0 0\n").has_value(),
                "a counter reset (totals moved backwards) must post nothing");

        // ProcParsersTests.CpuUsage_returns_null_when_no_time_elapsed.
        hsm::collector::ProcStatCpuUsage flat("cpu 100 0 0 900 0 0 0 0 0 0\n");
        Require(!flat.NextBusyPercent("cpu 100 0 0 900 0 0 0 0 0 0\n").has_value(),
                "an identical sample (zero elapsed interval) must post nothing");

        // ProcParsersTests.CpuUsage_returns_null_when_current_sample_unparseable.
        hsm::collector::ProcStatCpuUsage broken("cpu 100 0 0 900 0 0 0 0 0 0\n");
        Require(!broken.NextBusyPercent("garbage").has_value(), "an unparseable sample must post nothing");

        // An unparseable BASELINE leaves the sampler without a baseline: the next good sample only
        // seeds it (UnixTotalCpu's constructor swallows an unreadable /proc/stat the same way).
        hsm::collector::ProcStatCpuUsage unseeded("");
        Require(!unseeded.NextBusyPercent("cpu 100 0 0 900 0 0 0 0 0 0\n").has_value(),
                "without a baseline the first good sample only seeds");
        RequireProcDouble(unseeded.NextBusyPercent("cpu 200 0 0 900 0 0 0 0 0 0\n"), 100.0,
                          "the sample after the late seed posts normally");
    }

    // ProcParsersTests.ProcMeminfo_parses_mem_available_kb / _handles_crlf_and_extra_spacing.
    void ProcMeminfoPrefersMemAvailable()
    {
        const auto available = hsm::collector::ParseMeminfoAvailableKb(
            "MemTotal:       16384000 kB\n"
            "MemFree:         1000000 kB\n"
            "MemAvailable:    8192000 kB\n"
            "Buffers:          200000 kB\n");
        Require(available.has_value() && available.value() == 8192000, "MemAvailable must win over the estimate");

        const auto crlf = hsm::collector::ParseMeminfoAvailableKb("MemTotal:  16384000 kB\r\nMemAvailable:     500 kB\r\n");
        Require(crlf.has_value() && crlf.value() == 500, "CRLF + extra spacing must parse");
    }

    // ProcParsersTests.ProcMeminfo_estimates_available_when_mem_available_is_absent /
    // _estimate_is_never_negative / _returns_null_when_unparseable_or_no_available_fields.
    void ProcMeminfoFallsBackWhenMemAvailableMissing()
    {
        const auto estimate = hsm::collector::ParseMeminfoAvailableKb(
            "MemTotal:       16384000 kB\n"
            "MemFree:         1000000 kB\n"
            "Buffers:          200000 kB\n"
            "Cached:          3000000 kB\n"
            "SReclaimable:     400000 kB\n"
            "Shmem:            100000 kB\n");
        Require(estimate.has_value() && estimate.value() == 4500000,
                "free+buffers+cached+sreclaimable-shmem must be the fallback");

        const auto clamped = hsm::collector::ParseMeminfoAvailableKb("MemFree: 10 kB\nShmem:   20 kB\n");
        Require(clamped.has_value() && clamped.value() == 0, "the estimate must never go negative");

        Require(!hsm::collector::ParseMeminfoAvailableKb("").has_value(), "empty meminfo -> no value");
        Require(!hsm::collector::ParseMeminfoAvailableKb("MemAvailable:    notanumber kB\n").has_value(),
                "an unparseable MemAvailable with no fallback fields -> no value");
        Require(!hsm::collector::ParseMeminfoAvailableKb("MemTotal: 16384000 kB\n").has_value(),
                "MemTotal alone is not an availability signal -> no value");
    }

    // /proc/<pid>/stat is what .NET's Process reads on Linux for TotalProcessorTime and WorkingSet64.
    // The comm field is parenthesized and may contain spaces AND parentheses, so field splitting must
    // start after the LAST ')' — a naive split would shift every field and silently mis-report.
    void ProcSelfStatParsesCpuTicksAndRss()
    {
        // pid=42, comm="(weird name)", then fields 3..24 with utime=111, stime=222, rss=333 pages.
        const std::string sample =
            "42 ((weird name)) S 1 42 42 0 -1 4194304 900 0 0 0 111 222 0 0 20 0 8 0 12345 999424 333 "
            "18446744073709551615 1 1 0 0 0 0 0 0 0 0 0 0 17 2 0 0 0 0 0\n";

        const auto stat = hsm::collector::ParseProcSelfStat(sample);
        Require(stat.has_value(), "a well-formed /proc/self/stat line must parse");
        Require(stat->utime_ticks == 111, "utime must come from field 14");
        Require(stat->stime_ticks == 222, "stime must come from field 15");
        Require(stat->rss_pages == 333, "rss must come from field 24");

        Require(!hsm::collector::ParseProcSelfStat("").has_value(), "empty stat -> no value");
        Require(!hsm::collector::ParseProcSelfStat("42 (proc) S 1 2 3\n").has_value(), "a truncated stat line -> no value");
        Require(!hsm::collector::ParseProcSelfStat("42 no-parenthesis S 1 2 3\n").has_value(), "a malformed stat line -> no value");
    }

    // UnixProcessCpu: (cpuUsedMs / wallMs) * 100, NOT divided by core count and NOT clamped.
    void ProcessCpuUsageMirrorsManagedPercentMath()
    {
        hsm::collector::ProcessCpuUsage usage(100.0); // 100 clock ticks per second (the usual _SC_CLK_TCK)

        Require(!usage.NextCpuPercent(0, 1000).has_value(), "the first sample only seeds the baseline");

        // +50 ticks = 500 ms of CPU over a 1000 ms wall interval -> 50%.
        RequireProcDouble(usage.NextCpuPercent(50, 2000), 50.0, "half a core over the interval reads 50%");

        // +200 ticks = 2000 ms of CPU over a 1000 ms wall interval -> 200% (two saturated cores).
        RequireProcDouble(usage.NextCpuPercent(250, 3000), 200.0, "two saturated cores read 200%, not 100%");

        // A zero-length interval would divide by zero: post nothing instead.
        Require(!usage.NextCpuPercent(300, 3000).has_value(), "a zero elapsed interval must post nothing");

        // A sub-tick interval (2 ms against a 10 ms tick) cannot express a meaningful ratio: one
        // quantized tick would read as 500%. The factory primes the baseline during Start and the
        // first read follows within milliseconds, so this is the case that must post nothing.
        hsm::collector::ProcessCpuUsage primed(100.0);
        (void)primed.NextCpuPercent(0, 5000);
        Require(!primed.NextCpuPercent(1, 5002).has_value(), "a sub-tick interval must post nothing, not 500%");
        RequireProcDouble(primed.NextCpuPercent(51, 6002), 50.0, "the next full interval posts normally");
    }

    // A user/agent can raise the built-in Total CPU sensor to Error (on top of its default Warning) by
    // attaching an extra EmaMean > threshold alert before Start — WITHOUT touching the shared default
    // catalog. add_default_sensor is idempotent by path, AttachAlert rebuilds the registration in place,
    // and it rides the AddOrUpdate emitted at Start. Mirrors what the agent does. Cross-platform.
    void NativeTotalCpuErrorAlertAttaches()
    {
        hc::Collector collector(WrapperTestOptions());

        const hc::Alert alert =
            collector.CreateAlert(hc::AlertKind::Bar)
                .If(hc::AlertProperty::EmaMean, hc::AlertOperation::GreaterThan, "50")
                .AsSensorError()
                .ThenNotify("[$product]$path CPU sustained above 50% (EMA mean $value$unit)")
                .WithIcon(hc::AlertIcon::Error)
                .WithConfirmationPeriod(std::chrono::minutes(5))
                .Build();

        hsm_sensor_t* cpu = nullptr;
        Require(
            hsm_collector_add_default_sensor(collector.handle(), HSM_DEFAULT_TOTAL_CPU, nullptr, &cpu) == HSM_RESULT_OK && cpu != nullptr,
            "Total CPU default sensor must be addable");
        hsm_sensor_attach_alert(cpu, alert.handle());
        hsm_sensor_release(cpu);

        collector.Start();

        bool found = false;
        for (std::size_t i = 0; i < collector.RegistrationCount(); ++i)
        {
            const std::string json = collector.RegistrationJson(i);
            if (json.find("Total CPU") != std::string::npos)
            {
                // The attached Error alert rides the registration alongside the built-in Warning:
                // EmaMean (213) property, Error (3) status, 5-min confirmation, our template.
                Contains(json, "\"Property\":213");
                Contains(json, "\"Status\":3");
                Contains(json, "\"ConfirmationPeriod\":3000000000");
                Contains(json, "CPU sustained above 50%");
                found = true;
            }
        }
        collector.Stop();
        Require(found, "Total CPU registration must carry the attached Error alert");
    }

    const std::map<std::string, std::function<void(const std::string&)>>& Tests()
    {
        static const std::map<std::string, std::function<void(const std::string&)>> tests = {
#if defined(HSM_COLLECTOR_HTTP)
            { "native_http_transport_posts_to_capture_server", [](const std::string&) { NativeHttpTransportPostsToCaptureServer(); } },
            { "native_http_transport_reuses_connection", [](const std::string&) { NativeHttpTransportReusesConnection(); } },
            { "native_http_transport_retires_connection_after_its_lifetime", [](const std::string&) { NativeHttpTransportRetiresConnectionAfterItsLifetime(); } },
            { "native_http_transport_concurrent_posts_then_reuse", [](const std::string&) { NativeHttpTransportConcurrentPostsThenReuse(); } },
            { "native_http_transport_cancelled_send_never_leaves", [](const std::string&) { NativeHttpTransportCancelledSendNeverLeaves(); } },
            { "native_http_transport_recovers_after_timeout", [](const std::string&) { NativeHttpTransportRecoversAfterTimeout(); } },
            { "native_http_transport_survives_server_dropping_kept_connection", [](const std::string&) { NativeHttpTransportSurvivesServerDroppingKeptConnection(); } },
            // (#2006) The address line of Start; the names carry the transport so the HTTP lane's
            // ctest filter of CI reaches them. No server and no WebSocket needed.
            { "native_http_start_says_the_server_address", [](const std::string&) { NativeHttpStartSaysTheServerAddress(); } },
            { "native_session_start_says_the_server_address", [](const std::string&) { NativeSessionStartSaysTheServerAddress(); } },
            { "native_http_start_line_carries_no_userinfo", [](const std::string&) { NativeHttpStartLineCarriesNoUserinfo(); } },
            { "native_ws_reports_libcurl_support", [](const std::string&) { NativeWsReportsLibcurlSupport(); } },
            { "native_ws_fixture_accept_key_matches_rfc", [](const std::string&) { NativeWsFixtureAcceptKeyMatchesRfc(); } },
            { "native_ws_opens_with_headers_and_subprotocol", [](const std::string&) { NativeWsOpensWithHeadersAndSubprotocol(); } },
            { "native_ws_tolerates_interim_response_and_outlives_open_timeout", [](const std::string&) { NativeWsToleratesInterimResponseAndOutlivesOpenTimeout(); } },
            { "native_ws_lingering_close_reaches_server", [](const std::string&) { NativeWsLingeringCloseReachesServer(); } },
            { "native_ws_round_trips_text_messages", [](const std::string&) { NativeWsRoundTripsTextMessages(); } },
            { "native_ws_receives_server_push_while_idle", [](const std::string&) { NativeWsReceivesServerPushWhileIdle(); } },
            { "native_ws_detects_server_close_and_drop", [](const std::string&) { NativeWsDetectsServerCloseAndDrop(); } },
            { "native_ws_refused_upgrade_reports_status", [](const std::string&) { NativeWsRefusedUpgradeReportsStatus(); } },
            { "native_ws_tells_a_close_frame_from_a_tcp_close", [](const std::string&) { NativeWsTellsACloseFrameFromATcpClose(); } },
            { "native_ws_assembles_fragmented_messages", [](const std::string&) { NativeWsAssemblesFragmentedMessages(); } },
            { "native_ws_cancel_unblocks_receive", [](const std::string&) { NativeWsCancelUnblocksReceive(); } },
            { "native_ws_refuses_binary_and_oversized_messages", [](const std::string&) { NativeWsRefusesBinaryAndOversizedMessages(); } },
            { "native_ws_live_probe", [](const std::string&) { NativeWsLiveProbe(); } },
            { "native_ws_live_stalled_send", [](const std::string&) { NativeWsLiveStalledSend(); } },
            { "native_ws_sends_binary_frames_intact", [](const std::string&) { NativeWsSendsBinaryFramesIntact(); } },
            { "native_ws_every_write_waits_for_the_socket", [](const std::string&) { NativeWsEveryWriteWaitsForTheSocket(); } },
            { "native_ws_send_to_a_peer_that_stops_reading", [](const std::string&) { NativeWsSendToAPeerThatStopsReading(); } },
            { "native_ws_close_writes_nothing_to_a_full_socket", [](const std::string&) { NativeWsCloseWritesNothingToAFullSocket(); } },
            { "native_ws_send_stops_at_its_deadline", [](const std::string&) { NativeWsSendStopsAtItsDeadline(); } },
            { "native_ws_receive_cap_is_set_per_connection", [](const std::string&) { NativeWsReceiveCapIsSetPerConnection(); } },
            { "native_ws_second_connection_opens_beside_the_session", [](const std::string&) { NativeWsSecondConnectionOpensBesideTheSession(); } },
            { "native_ws_second_connection_refusal_reports_its_status", [](const std::string&) { NativeWsSecondConnectionRefusalReportsItsStatus(); } },
            { "native_session_delivers_registrations_and_values", [](const std::string&) { NativeSessionDeliversRegistrationsAndValues(); } },
            { "native_session_queues_while_refused_and_delivers_after_connect", [](const std::string&) { NativeSessionQueuesWhileRefusedAndDeliversAfterConnect(); } },
            { "native_session_reconnects_after_a_drop", [](const std::string&) { NativeSessionReconnectsAfterADrop(); } },
            { "native_session_logs_how_a_session_ended", [](const std::string&) { NativeSessionLogsHowASessionEnded(); } },
            { "native_session_logs_open_failures_by_kind", [](const std::string&) { NativeSessionLogsOpenFailuresByKind(); } },
            { "native_session_ack_timeout_reopens_and_resends", [](const std::string&) { NativeSessionAckTimeoutReopensAndResends(); } },
            { "native_session_splits_a_batch_to_the_frame_limit", [](const std::string&) { NativeSessionSplitsABatchToTheFrameLimit(); } },
            { "native_session_partly_delivered_batch_is_not_sent_twice", [](const std::string&) { NativeSessionPartlyDeliveredBatchIsNotSentTwice(); } },
            { "native_session_splits_a_registration_batch_to_the_frame_limit", [](const std::string&) { NativeSessionSplitsARegistrationBatchToTheFrameLimit(); } },
            { "native_session_split_registration_retries_only_the_failed_part",
              [](const std::string&) { NativeSessionSplitRegistrationRetriesOnlyTheFailedPart(); } },
            { "native_session_delivers_file_values", [](const std::string&) { NativeSessionDeliversFileValues(); } },
            { "native_session_hands_pushed_directives_to_the_host", [](const std::string&) { NativeSessionHandsPushedDirectivesToTheHost(); } },
            { "native_session_oversized_value_is_dropped_once", [](const std::string&) { NativeSessionOversizedValueIsDroppedOnce(); } },
            { "native_session_value_at_the_frame_limit_does_not_stall_the_sender",
              [](const std::string&) { NativeSessionValueAtTheFrameLimitDoesNotStallTheSender(); } },
            { "native_session_transport_request_contract", [](const std::string&) { NativeSessionTransportRequestContract(); } },
            { "native_session_reports_session_id_and_generation", [](const std::string&) { NativeSessionReportsSessionIdAndGeneration(); } },
            { "native_session_reconnect_backoff_keeps_its_formula", [](const std::string&) { NativeSessionReconnectBackoffKeepsItsFormula(); } },
            { "native_http_live_send_posts_to_capture_server", [](const std::string&) { NativeHttpLiveSendPostsToCaptureServer(); } },
            { "native_http_posts_file_values_in_the_wire_format", [](const std::string&) { NativeHttpPostsFileValuesInTheWireFormat(); } },
            { "native_http_hands_header_directives_to_the_host", [](const std::string&) { NativeHttpHandsHeaderDirectivesToTheHost(); } },
            { "native_http_server_get_fetches_with_the_collectors_headers", [](const std::string&) { NativeHttpServerGetFetchesWithTheCollectorsHeaders(); } },
            { "native_http_registers_sensors_on_start", [](const std::string&) { NativeHttpRegistersSensorsOnStart(); } },
            { "native_http_registration_failure_logs_status", [](const std::string&) { NativeHttpRegistrationFailureLogsStatus(); } },
            { "native_http_stop_drain_delivers_to_healthy_server", [](const std::string&) { NativeHttpStopDrainDeliversToHealthyServer(); } },
            { "native_http_stop_is_bounded_against_hung_server", [](const std::string&) { NativeHttpStopIsBoundedAgainstHungServer(); } },
            { "native_http_dispose_is_bounded_against_hung_server", [](const std::string&) { NativeHttpDisposeIsBoundedAgainstHungServer(); } },
            { "native_http_stop_start_stop_delivers", [](const std::string&) { NativeHttpStopStartStopDelivers(); } },
            { "native_http_registers_sensors_created_while_running", [](const std::string&) { NativeHttpRegistersSensorsCreatedWhileRunning(); } },
            { "native_http_alert_after_runtime_registration_reregisters", [](const std::string&) { NativeHttpAlertAttachedAfterRuntimeRegistrationReRegisters(); } },
            { "native_http_rejected_runtime_registration_is_not_retried", [](const std::string&) { NativeHttpRejectedRuntimeRegistrationIsNotRetried(); } },
            { "native_http_connect_registration_is_retried_after_5xx", [](const std::string&) { NativeHttpConnectRegistrationIsRetriedAfter5xx(); } },
            { "native_http_restart_registration_is_retried_after_5xx", [](const std::string&) { NativeHttpRestartRegistrationIsRetriedAfter5xx(); } },
            { "native_http_recovery_log_credits_only_retried_registrations", [](const std::string&) { NativeHttpRecoveryLogCreditsOnlyRetriedRegistrations(); } },
            { "native_http_log_folder_of_another_module", [](const std::string&) { NativeHttpLogFolderOfAnotherModule(); } },
            { "native_http_log_folder_report_goes_alone_after_registrations", [](const std::string&) { NativeHttpLogFolderReportGoesAloneAfterRegistrations(); } },
            { "native_http_log_folder_refusal_is_final_and_logged", [](const std::string&) { NativeHttpLogFolderRefusalIsFinalAndLogged(); } },
            { "native_http_log_folder_is_retried_after_5xx", [](const std::string&) {
                 NativeHttpLogFolderIsRetriedAfter5xx(503);
                 NativeHttpLogFolderIsRetriedAfter5xx(500);
             } },
            { "native_http_unanswered_log_folder_holds_nothing", [](const std::string&) { NativeHttpUnansweredLogFolderHoldsNothing(); } },
            { "native_http_log_folder_not_taken_in_the_stop_drain_waits_for_the_next_start", [](const std::string&) { NativeHttpLogFolderNotTakenInTheStopDrainWaitsForTheNextStart(); } },
            { "native_http_log_folder_retry_delays_match_net", [](const std::string&) { NativeLogFolderRetryDelaysMatchNet(); } },
            { "native_http_log_folder_kinds_travel_with_the_folder_and_survive_a_retry", [](const std::string&) { NativeHttpLogFolderKindsTravelWithTheFolderAndSurviveARetry(); } },
            { "native_session_log_folder_report_is_a_commands_frame_of_its_own", [](const std::string&) { NativeSessionLogFolderReportIsACommandsFrameOfItsOwn(); } },
            { "native_session_log_folder_report_from_the_starting_callback_arrives_once", [](const std::string&) { NativeSessionLogFolderReportFromTheStartingCallbackArrivesOnce(); } },
            { "native_session_log_folder_reports_from_another_thread_while_starting_and_stopping", [](const std::string&) { NativeSessionLogFolderReportsFromAnotherThreadWhileStartingAndStopping(); } },
            { "native_http_log_folder_report_from_the_starting_callback_goes_after_the_registrations", [](const std::string&) { NativeHttpLogFolderReportFromTheStartingCallbackGoesAfterTheRegistrations(); } },
            { "native_transports_say_whether_a_cancelled_request_left", [](const std::string&) { NativeTransportsSayWhetherACancelledRequestLeft(); } },
            { "native_session_log_folder_report_right_before_a_stop_arrives_once", [](const std::string&) { NativeSessionLogFolderReportRightBeforeAStopArrivesOnce(); } },
#endif
            { "native_http_endpoint_routing_matches_net", [](const std::string&) { NativeHttpEndpointRoutingMatchesNet(); } },
            { "native_http_retry_policy_matches_net", [](const std::string&) { NativeHttpRetryPolicyMatchesNet(); } },
            { "native_wire_timespan_and_version_match_net", [](const std::string&) { NativeWireTimeSpanAndVersionMatchNet(); } },
            { "native_wire_registration_json_matches_net_byte_layout", [](const std::string&) { NativeWireRegistrationJsonMatchesNetByteLayout(); } },
            { "native_wire_log_folder_json_matches_net_byte_layout", [](const std::string&) { NativeWireLogFolderJsonMatchesNetByteLayout(); } },
            { "native_log_folder_report_text_is_the_calling_threads_own", [](const std::string&) { NativeLogFolderReportTextIsTheCallingThreadsOwn(); } },
            { "native_log_folder_reports_stay_bounded", [](const std::string&) { NativeLogFolderReportsStayBounded(); } },
            { "native_wire_registration_with_previous_paths_matches_net_byte_layout", [](const std::string&) { NativeWireRegistrationWithPreviousPathsMatchesNetByteLayout(); } },
            { "native_default_sensor_wire_matches_net", [](const std::string&) { NativeDefaultSensorWireMatchesNet(); } },
            { "native_default_sensor_group_composition", [](const std::string&) { NativeDefaultSensorGroupComposition(); } },
            { "native_module_version_sensors_emit_start_value", [](const std::string&) { NativeModuleVersionSensorsEmitStartValueOnStart(); } },
            { "native_module_version_skips_product_when_missing", [](const std::string&) { NativeModuleVersionSkipsProductWhenVersionMissing(); } },
            { "native_default_sensors_wire_golden", [](const std::string& path) { NativeDefaultSensorsWireGolden(path); } },
            { "dump_default_sensors_golden", [](const std::string&) { DumpDefaultSensorsGolden(); } },
            { "native_metric_source_seam_lifecycle", [](const std::string&) { NativeMetricSourceSeamLifecycle(); } },
            { "native_metric_source_drives_default_bar_sensor", [](const std::string&) { NativeMetricSourceDrivesDefaultBarSensor(); } },
            { "native_metric_source_drives_custom_double_sensor", [](const std::string&) { NativeMetricSourceDrivesCustomDoubleSensor(); } },
            { "native_metric_sample_error_is_reported", [](const std::string&) { NativeMetricSampleErrorIsReported(); } },
            { "native_metric_timespan_source_posts_typed_value", [](const std::string&) { NativeMetricTimeSpanSourcePostsTypedValue(); } },
            { "native_disk_prediction_calibrates_then_predicts", [](const std::string&) { NativeDiskPredictionCalibratesThenPredicts(); } },
            { "native_disk_prediction_decays_when_drain_stops", [](const std::string&) { NativeDiskPredictionDecaysWhenDrainStops(); } },
            { "native_disk_prediction_reports_growth_when_space_is_freed", [](const std::string&) { NativeDiskPredictionReportsGrowthWhenSpaceIsFreed(); } },
            { "native_disk_prediction_relaxes_when_free_space_flaps", [](const std::string&) { NativeDiskPredictionRelaxesWhenFreeSpaceFlaps(); } },
            { "native_disk_prediction_reports_no_drain_on_idle_disk", [](const std::string&) { NativeDiskPredictionReportsNoDrainOnIdleDisk(); } },
            { "native_disk_prediction_clamps_absurdly_slow_drain", [](const std::string&) { NativeDiskPredictionClampsAbsurdlySlowDrain(); } },
            { "native_disk_prediction_calibration_counts_measurements", [](const std::string&) { NativeDiskPredictionCalibrationCountsMeasurements(); } },
            { "native_disk_prediction_matches_the_reported_host", [](const std::string&) { NativeDiskPredictionMatchesTheReportedHost(); } },
            { "native_disk_prediction_barely_moves_on_a_ten_minute_burst", [](const std::string&) { NativeDiskPredictionBarelyMovesOnATenMinuteBurst(); } },
            { "native_metric_bar_partial_posts_keep_open_time", [](const std::string&) { NativeMetricBarPartialPostsKeepOpenTime(); } },
            { "native_metric_bar_rolls_over_at_window_boundary", [](const std::string&) { NativeMetricBarRollsOverAtWindowBoundary(); } },
            { "native_metric_bar_flushes_partial_on_stop", [](const std::string&) { NativeMetricBarFlushesPartialOnStop(); } },
            { "native_built_in_push_bar_posts_partials", [](const std::string&) { NativeBuiltInPushBarPostsPartials(); } },
            { "native_built_in_push_bar_publishes_are_ordered", [](const std::string&) { NativeBuiltInPushBarPublishesAreOrdered(); } },
#if defined(_WIN32)
            { "native_windows_metric_sources_produce_live_value", [](const std::string&) { NativeWindowsMetricSourcesProduceLiveValue(); } },
            { "native_windows_disk_binds_only_lettered_rows", [](const std::string&) { NativeWindowsDiskBindsOnlyLetteredRows(); } },
            { "native_windows_process_metric_resolves_current_process", [](const std::string&) { NativeWindowsProcessMetricResolvesCurrentProcess(); } },
            { "native_windows_info_sensors_emit_values", [](const std::string&) { NativeWindowsInfoSensorsEmitValues(); } },
            { "native_service_status_sensor_emits_running_for_critical_service", [](const std::string&) { NativeServiceStatusSensorEmitsRunningForCriticalService(); } },
            { "native_service_status_sensor_reports_missing_service", [](const std::string&) { NativeServiceStatusSensorReportsMissingService(); } },
            { "native_linux_metric_sources_rejected_off_linux", [](const std::string&) { NativeLinuxMetricSourcesRejectedOffLinux(); } },
#endif
#if defined(__linux__)
            { "native_linux_metric_sources_produce_live_value", [](const std::string&) { NativeLinuxMetricSourcesProduceLiveValue(); } },
            { "native_linux_process_metrics_produce_live_value", [](const std::string&) { NativeLinuxProcessMetricsProduceLiveValue(); } },
            { "native_linux_free_disk_binds_only_the_unix_row", [](const std::string&) { NativeLinuxFreeDiskBindsOnlyTheUnixRow(); } },
            { "native_linux_disk_prediction_produces_live_value", [](const std::string&) { NativeLinuxDiskPredictionProducesLiveValue(); } },
#endif
            { "native_collector_self_monitoring_emits", [](const std::string&) { NativeCollectorSelfMonitoringEmits(); } },
            { "native_package_content_size_reports_kilobytes", [](const std::string&) { NativePackageContentSizeReportsKilobytes(); } },
            { "native_package_process_time_is_the_average_queue_wait", [](const std::string&) { NativePackageProcessTimeIsTheAverageQueueWait(); } },
            { "native_package_process_time_keeps_the_first_enqueue_across_a_retry", [](const std::string&) { NativePackageProcessTimeKeepsTheFirstEnqueueAcrossARetry(); } },
            { "native_requeue_drop_at_capacity_counts_as_overflow", [](const std::string&) { NativeRequeueDropAtCapacityCountsAsOverflow(); } },
            { "native_late_stop_drop_is_logged_and_not_inherited_by_the_next_run", [](const std::string&) { NativeLateStopDropIsLoggedAndNotInheritedByTheNextRun(); } },
            { "native_stop_overflow_log_without_the_queue_sensor_names_the_run", [](const std::string&) { NativeStopOverflowLogWithoutTheQueueSensorNamesTheRun(); } },
            { "native_queue_stat_descriptions_match_managed", [](const std::string&) { NativeQueueStatDescriptionsMatchManaged(); } },
            { "native_service_alive_beats_on_its_own_period", [](const std::string&) { NativeServiceAliveBeatsOnItsOwnPeriod(); } },
            { "native_self_monitoring_group_from_listener_does_not_deadlock", [](const std::string&) { NativeSelfMonitoringGroupFromListenerDoesNotDeadlock(); } },
            { "native_late_heartbeat_handle_wakes_the_sleeping_loop", [](const std::string&) { NativeLateHeartbeatHandleWakesTheSleepingLoop(); } },
            { "native_self_monitoring_added_after_start_arms_the_heartbeat", [](const std::string&) { NativeSelfMonitoringAddedAfterStartArmsTheHeartbeat(); } },
            { "native_self_monitor_handle_published_after_start_is_synchronized", [](const std::string&) { NativeSelfMonitorHandlePublishedAfterStartIsSynchronized(); } },
            { "native_service_alive_marks_the_first_beat", [](const std::string&) { NativeServiceAliveMarksTheFirstBeat(); } },
            { "native_version_sensor_marks_start_and_stop", [](const std::string&) { NativeVersionSensorMarksStartAndStop(); } },
            { "native_version_marker_is_emitted_once_per_run", [](const std::string&) { NativeVersionMarkerIsEmittedOncePerRun(); } },
            { "native_version_marker_added_while_running_marks_that_run", [](const std::string&) { NativeVersionMarkerAddedWhileRunningMarksThatRun(); } },
            { "native_wire_registration_with_alerts_matches_net_byte_layout", [](const std::string&) { NativeWireRegistrationWithAlertsMatchesNetByteLayout(); } },
            { "native_wire_registration_full_options_matches_net_byte_layout", [](const std::string&) { NativeWireRegistrationFullOptionsMatchesNetByteLayout(); } },
            { "native_rate_options_parity", [](const std::string&) { NativeRateOptionsParity(); } },
            { "native_total_cpu_error_alert_attaches", [](const std::string&) { NativeTotalCpuErrorAlertAttaches(); } },
#if defined(_WIN32)
            { "native_tcp_failure_rate_sensor_registers", [](const std::string&) { NativeTcpFailureRateSensorRegisters(); } },
            { "native_tcp_failure_rate_repeated_enable_keeps_the_first_period", [](const std::string&) { NativeTcpFailureRateRepeatedEnableKeepsTheFirstPeriod(); } },
#endif
            { "tcp_failure_sampler_reports_when_neither_family_is_readable", [](const std::string&) { TcpFailureSamplerReportsWhenNeitherFamilyIsReadable(); } },
            { "tcp_failure_sampler_stays_quiet_when_one_family_is_readable", [](const std::string&) { TcpFailureSamplerStaysQuietWhenOneFamilyIsReadable(); } },
            { "tcp_failure_sampler_report_collapses_in_the_collector_error_channel", [](const std::string&) { TcpFailureSamplerReportCollapsesInTheCollectorErrorChannel(); } },
            { "tcp_failure_accumulator_seeds_baseline_first_tick", [](const std::string&) { TcpFailureAccumulatorSeedsBaselineFirstTick(); } },
            { "tcp_failure_accumulator_returns_delta_after_seed", [](const std::string&) { TcpFailureAccumulatorReturnsDeltaAfterSeed(); } },
            { "tcp_failure_accumulator_sums_both_families", [](const std::string&) { TcpFailureAccumulatorSumsBothFamilies(); } },
            { "tcp_failure_accumulator_quiet_interval_returns_nullopt", [](const std::string&) { TcpFailureAccumulatorQuietIntervalReturnsNullopt(); } },
            { "tcp_failure_accumulator_counter_reset_contributes_zero", [](const std::string&) { TcpFailureAccumulatorCounterResetContributesZero(); } },
            { "tcp_failure_accumulator_reset_in_one_family_keeps_other_delta", [](const std::string&) { TcpFailureAccumulatorResetInOneFamilyKeepsOtherDelta(); } },
            { "tcp_failure_accumulator_unreadable_family_keeps_baseline", [](const std::string&) { TcpFailureAccumulatorUnreadableFamilyKeepsBaseline(); } },
            { "tcp_failure_accumulator_neither_readable_returns_nullopt", [](const std::string&) { TcpFailureAccumulatorNeitherReadableReturnsNullopt(); } },
            { "tcp_failure_accumulator_families_seed_independently", [](const std::string&) { TcpFailureAccumulatorFamiliesSeedIndependently(); } },
            { "proc_stat_parses_aggregate_cpu_line", [](const std::string&) { ProcStatParsesAggregateCpuLine(); } },
            { "proc_stat_excludes_guest_fields_from_total", [](const std::string&) { ProcStatExcludesGuestFieldsFromTotal(); } },
            { "proc_stat_rejects_non_aggregate_and_malformed_input", [](const std::string&) { ProcStatRejectsNonAggregateAndMalformedInput(); } },
            { "proc_stat_cpu_usage_computes_busy_percent_from_delta", [](const std::string&) { ProcStatCpuUsageComputesBusyPercentFromDelta(); } },
            { "proc_stat_cpu_usage_clamps_and_skips_degenerate_samples", [](const std::string&) { ProcStatCpuUsageClampsAndSkipsDegenerateSamples(); } },
            { "proc_meminfo_prefers_mem_available", [](const std::string&) { ProcMeminfoPrefersMemAvailable(); } },
            { "proc_meminfo_falls_back_when_mem_available_missing", [](const std::string&) { ProcMeminfoFallsBackWhenMemAvailableMissing(); } },
            { "proc_self_stat_parses_cpu_ticks_and_rss", [](const std::string&) { ProcSelfStatParsesCpuTicksAndRss(); } },
            { "process_cpu_usage_mirrors_managed_percent_math", [](const std::string&) { ProcessCpuUsageMirrorsManagedPercentMath(); } },
            { "native_version_string_matches_net", [](const std::string&) { NativeVersionStringMatchesNet(); } },
            { "native_alert_scheduled_notification_matches_net", [](const std::string&) { NativeAlertScheduledNotificationMatchesNet(); } },
            { "native_prototype_merge_pins_identity_overrides_metadata", [](const std::string&) { NativePrototypeMergePinsIdentityOverridesMetadata(); } },
            { "native_wire_iso_from_unix_ms_matches_net", [](const std::string&) { NativeWireIsoFromUnixMsMatchesNet(); } },
            { "native_wire_value_json_matches_net_byte_layout", [](const std::string&) { NativeWireValueJsonMatchesNetByteLayout(); } },
            { "native_wire_bar_json_matches_net_byte_layout", [](const std::string&) { NativeWireBarJsonMatchesNetByteLayout(); } },
            { "native_double_format_handles_non_finite", [](const std::string&) { NativeDoubleFormatHandlesNonFinite(); } },
            { "native_double_format_matches_net_core_layout", [](const std::string&) { NativeDoubleFormatMatchesNetCoreLayout(); } },
            { "native_wire_file_json_matches_net_byte_layout", [](const std::string&) { NativeWireFileJsonMatchesNetByteLayout(); } },
            { "native_lifecycle_listener_can_register_another_listener", [](const std::string&) { NativeLifecycleListenerCanRegisterAnotherListener(); } },
            { "native_logger_deduplicates_repeated_errors_within_window", [](const std::string&) { NativeLoggerDeduplicatesRepeatedErrorsWithinWindow(); } },
            { "native_logger_zero_window_logs_every_error", [](const std::string&) { NativeLoggerZeroWindowLogsEveryError(); } },
            { "native_logging_emits_lifecycle_events", [](const std::string&) { NativeLoggingEmitsLifecycleEvents(); } },
            { "native_start_says_no_address_without_a_transport", [](const std::string&) { NativeStartSaysNoAddressWithoutATransport(); } },
            { "native_address_without_userinfo", [](const std::string&) { NativeAddressWithoutUserinfo(); } },
            { "native_file_logger_writes_to_dated_file", [](const std::string&) { NativeFileLoggerWritesToDatedFile(); } },
            { "native_scheduler_clock_seam_drives_periodic_posts", [](const std::string&) { NativeSchedulerClockSeamDrivesPeriodicPosts(); } },
            { "native_scheduler_on_error_isolates_throwing_callback", [](const std::string&) { NativeSchedulerOnErrorIsolatesThrowingCallback(); } },
            { "native_version_matches_macro", [](const std::string&) { NativeVersionMatchesMacro(); } },
            { "native_status_tracks_lifecycle", [](const std::string&) { NativeStatusTracksLifecycle(); } },
            { "native_dispose_is_terminal_and_idempotent", [](const std::string&) { NativeDisposeIsTerminalAndIdempotent(); } },
            { "native_dispose_from_running_stops", [](const std::string&) { NativeDisposeFromRunningStops(); } },
            { "native_lifecycle_listener_receives_transitions", [](const std::string&) { NativeLifecycleListenerReceivesTransitions(); } },
            { "native_lifecycle_listener_exception_is_isolated", [](const std::string&) { NativeLifecycleListenerExceptionIsIsolated(); } },
            { "native_test_connection_reports_reachable", [](const std::string&) { NativeTestConnectionReportsReachable(); } },
            { "native_max_sensors_cap_rejects_beyond_limit", [](const std::string&) { NativeMaxSensorsCapRejectsBeyondLimit(); } },
            { "native_create_rejects_negative_option_fields", [](const std::string&) { NativeCreateRejectsNegativeOptionFields(); } },
            { "native_logger_sink_can_be_set_and_cleared", [](const std::string&) { NativeLoggerSinkCanBeSetAndCleared(); } },
            { "native_invalid_argument_clears_out_params", [](const std::string&) { NativeInvalidArgumentClearsOutParams(); } },
            { "native_enum_sensor_with_sensor_options_validates_arguments", [](const std::string&) { NativeEnumSensorWithSensorOptionsValidatesArguments(); } },
            { "native_add_after_collector_destroy_is_rejected", [](const std::string&) { NativeAddAfterCollectorDestroyIsRejected(); } },
            { "native_set_description_rebuilds_the_registration", [](const std::string&) { NativeSetDescriptionRebuildsTheRegistration(); } },
            { "native_sent_json_failure_reports_fresh_error", [](const std::string&) { NativeSentJsonFailureReportsFreshError(); } },
            { "native_last_error_is_safe_under_concurrent_failures", [](const std::string&) { NativeLastErrorIsSafeUnderConcurrentFailures(); } },
            { "native_wrapper_sent_json_missing_throws_message", [](const std::string&) { NativeWrapperSentJsonMissingThrowsMessage(); } },
            { "native_wrapper_registration_matches_abi", [](const std::string&) { NativeWrapperRegistrationMatchesAbi(); } },
            { "native_wrapper_alert_builder_matches_abi", [](const std::string&) { NativeWrapperAlertBuilderMatchesAbi(); } },
            { "native_wrapper_value_path_posts_through", [](const std::string&) { NativeWrapperValuePathPostsThrough(); } },
            { "native_wrapper_lifetime_move_semantics", [](const std::string&) { NativeWrapperLifetimeMoveSemantics(); } },
            { "native_wrapper_callbacks_bridge_std_function", [](const std::string&) { NativeWrapperCallbacksBridgeStdFunction(); } },
            { "native_create_rejects_null_server_address", [](const std::string&) { NativeCreateRejectsNullServerAddress(); } },
            { "native_create_rejects_blank_server_address", [](const std::string&) { NativeCreateRejectsBlankServerAddress(); } },
            { "native_create_rejects_null_access_key", [](const std::string&) { NativeCreateRejectsNullAccessKey(); } },
            { "native_create_rejects_blank_access_key", [](const std::string&) { NativeCreateRejectsBlankAccessKey(); } },
            { "native_slash_only_module_is_omitted_from_payload_path", [](const std::string&) { NativeSlashOnlyModuleIsOmittedFromPayloadPath(); } },
            { "native_slash_only_computer_name_is_omitted_from_payload_path", [](const std::string&) { NativeSlashOnlyComputerNameIsOmittedFromPayloadPath(); } },
            { "native_slash_only_module_and_computer_name_are_omitted_from_payload_path", [](const std::string&) { NativeSlashOnlyModuleAndComputerNameAreOmittedFromPayloadPath(); } },
            { "native_whitespace_only_path_is_rejected", [](const std::string&) { NativeWhitespaceOnlyPathIsRejected(); } },
            { "native_instant_string_null_value_is_invalid_and_not_sent", [](const std::string&) { NativeInstantStringNullValueIsInvalidAndNotSent(); } },
            { "native_last_value_string_null_default_is_invalid", [](const std::string&) { NativeLastValueStringNullDefaultIsInvalid(); } },
            { "native_last_value_string_null_update_is_invalid_and_preserves_previous", [](const std::string&) { NativeLastValueStringNullUpdateIsInvalidAndPreservesPrevious(); } },
            { "native_json_escapes_control_chars_in_string_value", [](const std::string&) { NativeJsonEscapesControlCharsInStringValue(); } },
            { "native_json_escapes_control_chars_in_comment", [](const std::string&) { NativeJsonEscapesControlCharsInComment(); } },
            { "native_json_escapes_control_chars_in_path", [](const std::string&) { NativeJsonEscapesControlCharsInPath(); } },
            { "native_json_escapes_control_chars_in_options_path_prefix", [](const std::string&) { NativeJsonEscapesControlCharsInOptionsPathPrefix(); } },
            { "native_file_from_path_derives_name_extension_and_content", [](const std::string&) { NativeFileFromPathDerivesNameExtensionAndContent(); } },
            { "native_file_from_path_missing_file_returns_not_found_and_sends_nothing", [](const std::string&) { NativeFileFromPathMissingFileReturnsNotFoundAndSendsNothing(); } },
            { "native_file_from_path_before_start_is_rejected_without_reading", [](const std::string&) { NativeFileFromPathBeforeStartIsRejectedWithoutReading(); } },
            { "native_double_nan_is_rejected_and_not_sent", [](const std::string&) { NativeDoubleNanIsRejectedAndNotSent(); } },
            { "native_double_positive_infinity_is_rejected_and_not_sent", [](const std::string&) { NativeDoublePositiveInfinityIsRejectedAndNotSent(); } },
            { "native_double_negative_infinity_is_rejected_and_not_sent", [](const std::string&) { NativeDoubleNegativeInfinityIsRejectedAndNotSent(); } },
            { "native_invalid_status_on_instant_value_is_rejected_and_not_sent", [](const std::string&) { NativeInvalidStatusOnInstantValueIsRejectedAndNotSent(); } },
            { "native_invalid_status_on_last_value_preserves_previous_snapshot", [](const std::string&) { NativeInvalidStatusOnLastValuePreservesPreviousSnapshot(); } },
            { "native_retry_meeting_full_queue_is_dropped_not_evicting_queued_values", [](const std::string&) { NativeRetryMeetingFullQueueIsDroppedNotEvictingQueuedValues(); } },
            { "native_retry_below_capacity_is_always_redelivered", [](const std::string&) { NativeRetryBelowCapacityIsAlwaysRedelivered(); } },
            { "cpu_select_top_n_selects_busiest_above_threshold", [](const std::string&) { SelectTopNSelectsBusiestAboveThreshold(); } },
            // Generic runner: execute ANY fixture given its path. Used by the scheduled
            // native-collector-soak lane (#1101) to run soak/*.hsmtest fixtures that are not
            // registered as per-PR ctest cases. Same engine as the named conformance_* keys.
            { "conformance", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_instant_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_lifecycle_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_stress_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_stress_mixed_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_value_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_cardinality_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_instant_mixed_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_last_value_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_enum_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_int_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_double_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_partial_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_rollover_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_sampled_partial_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_options_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_bar_stddev_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_queue_overflow_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_sender_retry_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_flush_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_stop_drain_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_rate_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_function_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_file_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_number_format_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_registration_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_timespan_version_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_alert_registration_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_options_surface_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_previous_paths_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_service_commands_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_default_sensors_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_top_cpu_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_network_speed_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_unix_default_sensors_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_module_markers_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_metric_source_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_default_endpoint_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_tcp_failure_rate_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_table_sensor_contract", [](const std::string& path) { RunConformanceContract(path); } },
            { "conformance_log_folder_contract", [](const std::string& path) { RunConformanceContract(path); } },
#if defined(HSM_COLLECTOR_HTTP)
            // (#1751) Needs the HTTP transport, not WebSocket: it runs wherever this build does.
            { "conformance_stop_drain_registration_contract", [](const std::string& path) { RunConformanceContract(path); } },
            // (#1750) The same sender as above.
            { "conformance_registration_order_contract", [](const std::string& path) { RunConformanceContract(path); } },
            // The session scenarios need a libcurl with WebSocket: without one they skip and say
            // so, unless HSM_REQUIRE_WEBSOCKET=1 makes that a failure (the CI HTTP lane).
            { "conformance_session_transport_contract", [](const std::string& path) {
                 if (WsAvailable("conformance_session_transport_contract"))
                     RunConformanceContract(path);
             } },
            { "meta_session_must_fail", [](const std::string& path) {
                 if (WsAvailable("meta_session_must_fail"))
                     RunConformanceContractExpectFailure(path);
             } },
            // The table connection of the session (#1848 part 4): the session scenarios' rule.
            { "conformance_table_connection_contract", [](const std::string& path) {
                 if (WsAvailable("conformance_table_connection_contract"))
                     RunConformanceContract(path);
             } },
#if defined(HSM_COLLECTOR_LARGE_FILES)
            // Large file values (#1887): on the file connection of the session, the session scenarios' rule.
            { "conformance_large_file_contract", [](const std::string& path) {
                 if (WsAvailable("conformance_large_file_contract"))
                     RunConformanceContract(path);
             } },
#endif
#endif
            { "meta_must_fail", [](const std::string& path) { RunConformanceContractExpectFailure(path); } },
            { "conformance_fuzz", [](const std::string& path) { RunConformanceContract(path); } },
        };

        return tests;
    }
} // namespace

#if defined(HSM_COLLECTOR_TABLES)
// Defined in hsm_table_block_tests.cpp (#1848).
const std::map<std::string, std::function<void(const std::string&)>>& TableBlockTests();
#endif
// Defined in hsm_large_file_tests.cpp (#1887).
const std::map<std::string, std::function<void(const std::string&)>>& LargeFileTests();
#if defined(HSM_COLLECTOR_LARGE_FILES)
// Defined in hsm_file_connection_tests.cpp (#1887).
const std::map<std::string, std::function<void(const std::string&)>>& FileConnectionTests();
// Defined in hsm_large_file_upload_tests.cpp (#1887).
const std::map<std::string, std::function<void(const std::string&)>>& LargeFileUploadTests();
#endif

int main(int argc, char** argv)
{
    try
    {
        const auto& tests = Tests();

        if (argc > 1)
        {
            const auto argument = argc > 2 ? std::string{ argv[2] } : std::string{};
            const auto test = tests.find(argv[1]);
            if (test == tests.end())
            {
                // The table sensor tests live in hsm_table_pipeline_tests.cpp (#1848).
                const auto& pipeline_tests = TablePipelineTests();
                const auto pipeline_test = pipeline_tests.find(argv[1]);
                if (pipeline_test != pipeline_tests.end())
                {
                    pipeline_test->second(argument);
                    return 0;
                }
#if defined(HSM_COLLECTOR_TABLES)
                // The table block tests live in hsm_table_block_tests.cpp (#1848).
                const auto& table_tests = TableBlockTests();
                const auto table_test = table_tests.find(argv[1]);
                if (table_test != table_tests.end())
                {
                    table_test->second(argument);
                    return 0;
                }
#endif
                // The large file tests live in hsm_large_file_tests.cpp (#1887).
                const auto& large_file_tests = LargeFileTests();
                const auto large_file_test = large_file_tests.find(argv[1]);
                if (large_file_test != large_file_tests.end())
                {
                    large_file_test->second(argument);
                    return 0;
                }
#if defined(HSM_COLLECTOR_LARGE_FILES)
                // The file connection tests live in hsm_file_connection_tests.cpp (#1887).
                const auto& file_connection_tests = FileConnectionTests();
                const auto file_connection_test = file_connection_tests.find(argv[1]);
                if (file_connection_test != file_connection_tests.end())
                {
                    file_connection_test->second(argument);
                    return 0;
                }
                // The uploads end to end live in hsm_large_file_upload_tests.cpp (#1887).
                const auto& upload_tests = LargeFileUploadTests();
                const auto upload_test = upload_tests.find(argv[1]);
                if (upload_test != upload_tests.end())
                {
                    upload_test->second(argument);
                    return 0;
                }
#endif
                throw std::runtime_error(std::string("Unknown test: ") + argv[1]);
            }

            test->second(argument);
            return 0;
        }

        throw std::runtime_error("Pass a conformance test name and fixture path.");
    }
    catch (const std::exception& ex)
    {
        std::cerr << ex.what() << '\n';
        return 1;
    }
}
