#pragma once

/// @file
/// @brief Product logs on the Windows agent (#2040, part W2 step 5): the runtime that does what the
/// Linux agent's probe and its root helper do between them, in one process.
///
/// While `productLogs.enabled` (off by default) the agent:
///
/// 1. records the server's directive `log-configuration:<version>` (or `:none`) on the collector's
///    thread ([`Inbox`]: no I/O, one short lock); it states `X-Agent-Platform: windows` on every
///    request, so the server composes the Windows configuration;
/// 2. on its own worker thread, once the directive has held for 2 s, fetches
///    `GET /api/agent/log-configuration?platform=windows` through the collector (its server address,
///    TLS settings, key, `X-Agent-Version` and `X-Agent-Platform`), at most 4 MiB, and checks it the
///    way a pass reads it (`hsm_logs_host_configuration_version`); `none` is the empty configuration;
/// 3. writes it atomically to `%ProgramData%\HSM\vector\handover\host-configuration.json`
///    ([`WriteHandover`]); on any failure keeps what is in effect and retries after 30 s, doubling to
///    10 min, or at once for another version. The server sends no ETag and the agent makes no
///    conditional request; a 304 (a proxy's) counts only when the file in place holds the wanted
///    version (the Linux probe's rule);
/// 4. runs `hsm_logs_pass` (the shared Rust crate: apply, survey, delete, Vector's state) on the new
///    handover and every 30 s, with the SCM callbacks of `vector_logs_host.hpp`;
/// 5. every minute turns the latest status into the `Product logs/*` sensor values
///    (`hsm_logs_readings`, with the delivery: wanted, handed over, problem) and posts them, the
///    sensors registered from the shared table (`hsm_logs_sensor_table`, the golden
///    `tests/contracts/product-logs/sensors.json`). A status older than 90 s is not posted (passes
///    fail): `Vector running` turns to Timeout. A counter whose post failed keeps its increments for
///    the next post ([`PostBaselines`]).
///
/// The state directory is prepared (`PrepareVectorState`: zones, the handover folder, `HSM\logs`,
/// the policy file) only while HsmVector is stopped: when the worker starts and finds it stopped, and
/// inside the `start` and `restart` callbacks, right before Vector is started. A walk while Vector runs
/// could meet the files it writes in `data` and `metrics`; with HsmVector running at the worker's
/// start the install's preparation is trusted. A preparation that fails stops everything (nothing is
/// fetched, written or applied into a directory declared unsafe) and is tried again every 30 s.
///
/// Nothing here throws to its caller (rule 6): an error of the library or of the agent's own code is
/// logged once per distinct reason (Error, so it reaches the Event Log), and the next step goes on.

#include "hsm_agent_logs.h"

#include <hsm_collector/hsm_collector.hpp>

#include <condition_variable>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <vector>

namespace hsm::agent::logs
{
    using LogFn = std::function<void(hsm::collector::LogLevel, const std::string&)>;

    /// The directive's name.
    inline constexpr const char* kDirective = "log-configuration";
    /// The payload that means nothing to ship.
    inline constexpr const char* kNothing = "none";
    /// What the agent states in `X-Agent-Platform`, and asks for.
    inline constexpr const char* kPlatform = "windows";
    inline constexpr const char* kPath = "/api/agent/log-configuration?platform=windows";
    /// The largest configuration fetched (the Linux probe's limit; a pass reads up to 16 MiB).
    inline constexpr std::size_t kMaxBytes = std::size_t{ 4 } << 20;
    inline constexpr std::uint64_t kDebounceMs = 2000;
    inline constexpr std::uint64_t kFirstRetryMs = 30000;
    inline constexpr std::uint64_t kMaxRetryMs = 10 * 60 * 1000;
    /// How often a pass runs besides after a new handover (the Linux helper's period).
    inline constexpr std::uint64_t kPassPeriodMs = 30000;
    /// How often the worker looks at the inbox.
    inline constexpr std::uint64_t kTickMs = 1000;

    /// `GetTickCount64()`: the monotonic clock of the passes' status (`monoNs` / 1e6).
    std::uint64_t MonotonicMs();

    /// The directive `log-configuration:<payload>`: nullopt for another directive; else `ok` with the
    /// version (`none` included), or not `ok` with why the payload names no version (1-64 letters,
    /// digits, `.`, `_`, `-`).
    struct DirectiveOutcome
    {
        bool ok = false;
        std::string value;
    };
    std::optional<DirectiveOutcome> ParseDirective(const std::string& verb, const std::string& payload);

    /// The latest directive: written on the collector's thread, read by the worker.
    class Inbox
    {
    public:
        struct Snapshot
        {
            std::optional<std::string> wanted;
            std::uint64_t changed_at_ms = 0;
            std::optional<std::string> refused;
        };

        /// The same version again changes nothing, so the server's repeats do not restart the debounce.
        void Receive(const std::string& verb, const std::string& payload, std::uint64_t now_ms);
        Snapshot Read() const;

    private:
        mutable std::mutex mutex_;
        Snapshot state_;
    };

    struct HandedOver
    {
        std::string version;
        /// `GetTickCount64() * 1e6` when the file was in place; 0: not known (it was there before).
        std::uint64_t at_mono_ns = 0;
    };

    /// What the `Configuration` sensor needs to know of the delivery.
    struct Delivery
    {
        std::optional<std::string> wanted;
        std::optional<HandedOver> handed_over;
        /// Why the wanted configuration is not handed over (the last fetch failed, or the directive named
        /// no version); empty once it is.
        std::optional<std::string> problem;
    };

    /// The `delivery_json` of `hsm_logs_readings`.
    std::string DeliveryJson(const Delivery& delivery);

    /// One GET of the configuration: `ok` with the HTTP status and body, or why there is none.
    struct Answer
    {
        bool ok = false;
        int status = 0;
        std::string body;
        std::string error;
    };
    using FetchFn = std::function<Answer()>;

    /// The real fetch: `GET kPath` through `collector` (`hsm_collector_server_get`: its server address,
    /// TLS settings, request timeout, key and extra headers), at most `kMaxBytes`; `cancel` (may be
    /// empty) ends a transfer within about a second.
    Answer FetchThroughCollector(hsm_collector_t* collector, const std::function<bool()>& cancel);
    /// One GET of `path` through `collector`, at most `max_bytes` (the fetch above, and the key check of
    /// product_keys.hpp).
    Answer GetThroughCollector(hsm_collector_t* collector, const char* path, std::size_t max_bytes,
                               const std::function<bool()>& cancel);

    // --- The library (hsm_agent_logs.h), without exceptions -----------------------------------------

    /// The version of `text` as a host configuration, the way a pass reads it; nullopt with `error`.
    std::optional<std::string> HostConfigurationVersion(const std::string& text, std::string& error);
    std::optional<std::string> ReadingsJson(const std::string& status, const std::string* previous,
                                            const std::string* delivery, std::string& error);
    std::optional<std::string> SensorTableJson(std::string& error);

    /// Write `text` as `file`, atomically: a fresh temp file in the same folder (a stale one is deleted
    /// first, never reused, so it gets the folder's inherited security and nobody's planted descriptor),
    /// written through and flushed, then renamed over `file` through its own handle with POSIX semantics
    /// (`FileRenameInfoEx`, `REPLACE_IF_EXISTS | POSIX_SEMANTICS`), so a reader holding the old file open
    /// with delete sharing (Vector, the Rust pass) does not block the replace; where the volume does not
    /// support that, `MoveFileExW(REPLACE_EXISTING | WRITE_THROUGH)`. A holder without delete sharing still
    /// makes the replace fail. The folder must exist (the install, or the worker's preparation, made it with
    /// its DACL) and not be a reparse point. On a failure the file in place is untouched and the temp file
    /// removed.
    bool WriteHandover(const std::filesystem::path& file, const std::string& text, std::string& error);

    /// The version of the handover in place, when there is a good one.
    std::optional<std::string> ReadHandedOverVersion(const std::filesystem::path& file);

    /// The Linux probe's `log_configuration::Fetcher`: one look at the inbox, at most one fetch, one
    /// report. Runs on the worker thread only.
    class Fetcher
    {
    public:
        Fetcher(Inbox& inbox, FetchFn fetch, std::filesystem::path handover_file, LogFn log);

        /// True when a configuration was handed over in this step.
        bool Step(std::uint64_t now_ms);
        const Delivery& delivery() const { return delivery_; }

    private:
        void Attempt(const std::string& wanted, std::uint64_t changed_at_ms, std::uint64_t now_ms, bool& handed);
        /// Empty on success, else why.
        std::string Deliver(const std::string& wanted);
        void Report(const std::optional<std::string>& problem);

        Inbox& inbox_;
        FetchFn fetch_;
        std::filesystem::path file_;
        LogFn log_;
        Delivery delivery_;
        std::optional<std::string> settled_;
        std::optional<std::string> attempted_;
        std::optional<std::uint64_t> next_attempt_ms_;
        std::uint64_t retry_ms_ = kFirstRetryMs;
        std::optional<std::string> failure_;
        std::optional<std::string> logged_;
    };

    // --- Sensors ----------------------------------------------------------------------------------------

    /// One value of `hsm_logs_readings`.
    struct Reading
    {
        enum class Type { Bool, Int, String };
        std::string path;
        Type type = Type::String;
        bool bool_value = false;
        std::int32_t int_value = 0;
        std::string string_value;
        bool error = false;
        std::optional<std::string> comment;
    };
    bool ParseReadings(const std::string& json, std::vector<Reading>& out, std::string& error);

    /// What a pass's status says for the log: its problems joined (empty: none), and one line for each
    /// undelivered file the pass deleted after its retention (the delivery-bound retention, case 3; the
    /// worker logs each as an error, rule 8). nullopt when the status does not parse.
    struct PassLog
    {
        std::string problems;
        std::vector<std::string> undelivered_deleted;
        // What else the pass did that the log keeps (#2102: the read positions of a source that is gone, removed).
        std::vector<std::string> notes;
    };
    std::optional<PassLog> PassLogOf(const std::string& status);

    struct AlertSpec
    {
        std::string kind, property, operation, repeat, destination, icon, notification;
        std::string target;
    };

    struct SensorSpec
    {
        std::string name, path, type, description;
        std::optional<int> unit;
        std::optional<std::int64_t> ttl_secs;
        bool aggregate_data = false;
        std::optional<AlertSpec> alert;
    };

    /// The shared sensor table (`hsm_logs_sensor_table`).
    struct SensorTable
    {
        std::string root;
        std::int64_t period_secs = 0;
        std::int64_t stale_secs = 0;
        std::size_t max_sources = 0;
        std::vector<SensorSpec> sensors;
        /// The per-source sensors: `source_folder/<id>`.
        std::string source_folder;
        SensorSpec source;
        std::vector<std::string> source_states;

        /// The spec of `path`: a sensor of the table, or a source's (`is_source`); null for any other.
        const SensorSpec* SpecFor(const std::string& path, bool& is_source) const;
    };
    bool ParseSensorTable(const std::string& json, SensorTable& out, std::string& error);

    /// What a post did not deliver.
    struct PostResult
    {
        /// Path -> why, for every reading that was not posted. A source past the cap is not a failure.
        std::map<std::string, std::string> failed;
        /// "path: why; ..." ("" when everything was posted).
        std::string Text() const;
    };

    /// Where the readings go: the collector in the agent, a recorder in the tests.
    class ReadingsSink
    {
    public:
        virtual ~ReadingsSink() = default;
        virtual PostResult Post(const std::vector<Reading>& readings) = 0;
    };

    /// The statuses the readings are measured from (rule 8: no counter increment is lost to a failed
    /// post). `Errors` and `Discarded events` are the change of a total since a previous status. Every
    /// reading is measured from the last status posted, except one whose post failed: it keeps the status
    /// it was measured from, so its next post covers the failed interval too. Per reading, because the
    /// collector posts sensor by sensor.
    class PostBaselines
    {
    public:
        /// The readings of `status` to post now (`delivery`: as `ReadingsJson`).
        bool Readings(const std::string& status, const std::string* delivery, std::vector<Reading>& out,
                      std::string& error);
        /// After a post of `readings`, measured from `status`: what was delivered moves on to `status`.
        void Posted(const std::string& status, const std::vector<Reading>& readings, const PostResult& result);
        /// No status to measure from (after an outage the totals start again from the next good one).
        void Reset();

    private:
        std::optional<std::string> last_;
        /// Path -> the older status a reading whose post failed is still measured from.
        std::map<std::string, std::string> held_;
    };

    /// The collector's sensors, registered at their first value from `table` (at most
    /// `table.max_sources` source sensors).
    std::unique_ptr<ReadingsSink> MakeCollectorSink(hsm_collector_t* collector, SensorTable table, LogFn log);

    // --- The worker -------------------------------------------------------------------------------------

    /// The other products of this host (#2118 parts 6a and 6c-2: other_products.hpp), as the worker drives
    /// them once the library is open.
    class OtherProductsSource
    {
    public:
        virtual ~OtherProductsSource() = default;
        /// The worker's thread started, or is stopping (joined before the worker's handle is closed).
        virtual void Start() {}
        virtual void Stop() {}
        /// One worker step: the `Other products` reading to post (nullopt: nothing new). `status`: the last
        /// pass's ("" before one).
        virtual std::optional<Reading> Step(std::uint64_t now_ms, const std::string& status) = 0;
        /// True once after the other products' handover changed: the worker runs a pass at once.
        virtual bool TakeHanded() { return false; }
    };

    struct WorkerDeps
    {
        FetchFn fetch;
        /// The sink for the table, made once the table is read.
        std::function<std::unique_ptr<ReadingsSink>(const SensorTable&)> make_sink;
        /// `PrepareVectorState` (vector_state_acl.hpp): false with why when the directory must not be used.
        std::function<bool(std::string& error)> prepare;
        /// The agent's SCM callbacks (`MakeLogsHost`); their context outlives the worker.
        hsm_logs_host_t host{};
        /// `hsm_logs_open`'s layout_json.
        std::string layout_json;
        std::filesystem::path handover_file;
        LogFn log;
        /// The clocks (tests); empty: `MonotonicMs` and the system clock.
        std::function<std::uint64_t()> now_ms;
        std::function<std::int64_t()> wall_ms;
        /// Whatever the callbacks' context needs alive (the SCM, its context).
        std::shared_ptr<void> keep_alive;
        /// The other products (#2118 parts 6a, 6c-2): one step per worker step once the library is open; the
        /// reading it returns is posted (null: none).
        std::shared_ptr<OtherProductsSource> other_products;
    };

    class ProductLogsWorker
    {
    public:
        explicit ProductLogsWorker(WorkerDeps deps);
        ~ProductLogsWorker();
        ProductLogsWorker(const ProductLogsWorker&) = delete;
        ProductLogsWorker& operator=(const ProductLogsWorker&) = delete;

        /// The directive handler's part (the collector's thread): records `log-configuration` only.
        void OnDirective(const std::string& verb, const std::string& payload);
        /// Starts the worker thread.
        void Start();
        /// Stops and joins it (a pass under way finishes first), then releases the sensors and closes the
        /// library's handle. Call it before the collector is stopped.
        void Stop();
        /// True once the worker was asked to stop (the fetch's cancel check).
        bool StopRequested() const;

        /// One step of the thread (the tests drive it directly).
        void Step();

        const Delivery& delivery() const { return fetcher_.delivery(); }
        /// The status of the last pass ("" before one).
        const std::string& last_status() const { return status_; }
        bool ready() const { return handle_ != nullptr; }

    private:
        bool Prepare(const char* when);
        bool PrepareIfStopped();
        bool Open();
        void Pass(std::uint64_t now);
        void Post(std::uint64_t now);
        /// The thread: Step every tick until Stop.
        void Run();
        void Report(const std::string& what, const std::string& error);
        void Recovered(const std::string& what);
        std::uint64_t Now() const;
        std::int64_t Wall() const;

        static int32_t CbQuery(void* context, hsm_logs_service_state_t* state, char* error, size_t size);
        static int32_t CbStart(void* context, char* error, size_t size);
        static int32_t CbStop(void* context, char* error, size_t size);
        static int32_t CbSetStart(void* context, int32_t start_type, char* error, size_t size);
        static int32_t CbRestart(void* context, char* error, size_t size);

        WorkerDeps deps_;
        hsm_logs_host_t wrapped_{};
        Inbox inbox_;
        Fetcher fetcher_;
        hsm_logs_t* handle_ = nullptr;
        std::optional<SensorTable> table_;
        std::unique_ptr<ReadingsSink> sink_;
        std::optional<std::uint64_t> last_open_try_;
        std::optional<std::uint64_t> last_pass_;
        std::optional<std::uint64_t> last_post_;
        std::string status_;
        /// The time of the step whose pass gave `status_`. Like the three above it is the step's one clock reading,
        /// taken as it begins, so a post in the same step never subtracts a later time from an earlier one.
        std::uint64_t status_at_ = 0;
        PostBaselines baselines_;
        std::string last_problems_;
        /// The `Other products` reading not posted yet (no sink yet, or its post failed: tried again).
        std::optional<Reading> other_products_;
        /// The last reason logged per kind of failure.
        std::map<std::string, std::string> failures_;

        mutable std::mutex mutex_;
        std::condition_variable cv_;
        bool stop_ = false;
        std::thread thread_;
    };

    /// The agent's worker over `collector` (fetch and sensors) and the real HsmVector, or nullptr when
    /// product logs are off: then nothing of this runs. `agent_exe` locates `<agent dir>\vector`.
    /// `key_check`: the agent's collector options, for the check of the keys of other products in
    /// `ProductKeysFile()` (#2118 part 6a, product_keys.hpp); nullptr: no check.
    std::unique_ptr<ProductLogsWorker> MakeAgentProductLogs(bool enabled, hsm_collector_t* collector,
                                                            const std::filesystem::path& agent_exe, LogFn log,
                                                            const hsm::collector::CollectorOptions* key_check = nullptr);
} // namespace hsm::agent::logs
