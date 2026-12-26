// Product logs on the Windows agent (#2040, part W2 step 5): see product_logs.hpp.

#include "agent/product_logs.hpp"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <chrono>
#include <cstring>
#include <exception>
#include <fstream>
#include <sstream>
#include <utility>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace hsm::agent::logs
{
    namespace hc = hsm::collector;
    namespace fs = std::filesystem;
    using json = nlohmann::json;

    namespace
    {
        constexpr const char* kRetryNote = "; tried again in ";
        constexpr std::size_t kMaxReason = 300;

        // Text from the network or a library, for a sensor and the log: control characters replaced by
        // '?', cut to `max` characters (bytes of UTF-8; a cut never splits a sequence).
        std::string Printable(const std::string& text, std::size_t max)
        {
            const auto first = text.find_first_not_of(" \t\r\n");
            if (first == std::string::npos)
                return {};
            const auto last = text.find_last_not_of(" \t\r\n");
            std::string trimmed = text.substr(first, last - first + 1);
            std::string out;
            for (char c : trimmed)
                out.push_back(static_cast<unsigned char>(c) < 0x20 || c == 0x7f ? '?' : c);
            if (out.size() > max)
            {
                std::size_t cut = max;
                while (cut > 0 && (static_cast<unsigned char>(out[cut]) & 0xC0) == 0x80)
                    --cut;
                out.resize(cut);
                out += "\xE2\x80\xA6"; // ellipsis
            }
            return out;
        }

        // A string the library returned, freed when it goes.
        struct Owned
        {
            char* text = nullptr;
            Owned() = default;
            explicit Owned(char* t) : text(t) {}
            Owned(const Owned&) = delete;
            Owned& operator=(const Owned&) = delete;
            ~Owned() { hsm_logs_free(text); }
            std::string str() const { return text != nullptr ? std::string(text) : std::string(); }
        };

        std::optional<std::string> Take(char* value, char* error_text, std::string& error)
        {
            Owned v(value), e(error_text);
            if (value == nullptr)
            {
                error = e.text != nullptr ? e.str() : "product logs: the library returned nothing";
                return std::nullopt;
            }
            return v.str();
        }

        std::string LastError(const char* what, DWORD code)
        {
            char* text = nullptr;
            const DWORD n = FormatMessageA(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
                                               FORMAT_MESSAGE_IGNORE_INSERTS,
                                           nullptr, code, 0, reinterpret_cast<LPSTR>(&text), 0, nullptr);
            std::string message = n > 0 && text != nullptr ? Printable(text, 200) : std::string();
            if (text != nullptr)
                LocalFree(text);
            return std::string(what) + " (error " + std::to_string(code) + (message.empty() ? "" : ": " + message) + ")";
        }

        bool IsVersionChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' ||
                   c == '-';
        }

        // The empty configuration: what `log-configuration:none` hands over.
        const char* const kNothingConfiguration = "{\"version\":\"none\"}";
    } // namespace

    std::uint64_t MonotonicMs()
    {
        return GetTickCount64();
    }

    std::optional<DirectiveOutcome> ParseDirective(const std::string& verb, const std::string& payload)
    {
        if (verb != kDirective)
            return std::nullopt;
        const auto first = payload.find_first_not_of(" \t\r\n");
        const std::string value =
            first == std::string::npos ? std::string() : payload.substr(first, payload.find_last_not_of(" \t\r\n") - first + 1);
        if (value == kNothing)
            return DirectiveOutcome{ true, value };
        const bool valid = !value.empty() && value.size() <= 64 && std::all_of(value.begin(), value.end(), IsVersionChar);
        if (valid)
            return DirectiveOutcome{ true, value };
        return DirectiveOutcome{ false, std::string("the server's directive ") + kDirective + ":" + Printable(value, 70) +
                                            " names no version" };
    }

    void Inbox::Receive(const std::string& verb, const std::string& payload, std::uint64_t now_ms)
    {
        const auto parsed = ParseDirective(verb, payload);
        if (!parsed)
            return;
        std::lock_guard<std::mutex> lock(mutex_);
        if (parsed->ok)
        {
            state_.refused.reset();
            if (state_.wanted != parsed->value)
            {
                state_.wanted = parsed->value;
                state_.changed_at_ms = now_ms;
            }
        }
        else
            state_.refused = parsed->value;
    }

    Inbox::Snapshot Inbox::Read() const
    {
        std::lock_guard<std::mutex> lock(mutex_);
        return state_;
    }

    std::string DeliveryJson(const Delivery& delivery)
    {
        json out = json::object();
        if (delivery.wanted)
            out["wanted"] = *delivery.wanted;
        if (delivery.handed_over)
            out["handedOver"] = { { "version", delivery.handed_over->version }, { "atMonoNs", delivery.handed_over->at_mono_ns } };
        if (delivery.problem)
            out["problem"] = *delivery.problem;
        // Text from the server may not be valid UTF-8: replaced, never thrown.
        return out.dump(-1, ' ', false, json::error_handler_t::replace);
    }

    std::optional<std::string> HostConfigurationVersion(const std::string& text, std::string& error)
    {
        if (text.find('\0') != std::string::npos)
        {
            error = "not a host configuration: it contains a NUL byte";
            return std::nullopt;
        }
        char* e = nullptr;
        char* v = hsm_logs_host_configuration_version(text.c_str(), &e);
        return Take(v, e, error);
    }

    std::optional<std::string> ReadingsJson(const std::string& status, const std::string* previous,
                                            const std::string* delivery, std::string& error)
    {
        char* e = nullptr;
        char* v = hsm_logs_readings(status.c_str(), previous != nullptr ? previous->c_str() : nullptr,
                                    delivery != nullptr ? delivery->c_str() : nullptr, &e);
        return Take(v, e, error);
    }

    std::optional<std::string> SensorTableJson(std::string& error)
    {
        char* e = nullptr;
        char* v = hsm_logs_sensor_table(&e);
        return Take(v, e, error);
    }

    bool WriteHandover(const fs::path& file, const std::string& text, std::string& error)
    {
        const fs::path dir = file.parent_path();
        const DWORD attributes = GetFileAttributesW(dir.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
        {
            error = dir.u8string() + " is missing (the install, or the agent while HsmVector is stopped, creates it)";
            return false;
        }
        if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            error = dir.u8string() + " is a reparse point: not written";
            return false;
        }
        const fs::path temp = dir / (L"." + file.filename().wstring() + L".tmp");
        // A temp file left by a write that did not finish: never reused (its owner and descriptor would
        // travel with the rename).
        if (!DeleteFileW(temp.c_str()) && GetLastError() != ERROR_FILE_NOT_FOUND)
        {
            error = LastError(("cannot delete the stale " + temp.u8string()).c_str(), GetLastError());
            return false;
        }
        HANDLE h = CreateFileW(temp.c_str(), GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW,
                               FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH, nullptr);
        if (h == INVALID_HANDLE_VALUE)
        {
            error = LastError(("cannot create " + temp.u8string()).c_str(), GetLastError());
            return false;
        }
        bool ok = true;
        std::size_t done = 0;
        while (ok && done < text.size())
        {
            const DWORD chunk = static_cast<DWORD>(std::min<std::size_t>(text.size() - done, 1u << 20));
            DWORD written = 0;
            if (!WriteFile(h, text.data() + done, chunk, &written, nullptr) || written == 0)
            {
                error = LastError(("cannot write " + temp.u8string()).c_str(), GetLastError());
                ok = false;
            }
            done += written;
        }
        if (ok && !FlushFileBuffers(h))
        {
            error = LastError(("cannot flush " + temp.u8string()).c_str(), GetLastError());
            ok = false;
        }
        // A POSIX rename through the temp file's handle (Windows 10 1607 and later, NTFS): a reader that
        // holds the old file sharing delete (as a pass reads it) does not stop the replace. Without it,
        // the classic replace, which such a reader does stop (the next fetch tries again). The crate's
        // own writes do the same (win/writes.rs).
        bool renamed = false;
        if (ok)
        {
            const std::wstring target = file.wstring();
            std::vector<unsigned char> buffer(sizeof(FILE_RENAME_INFO) + target.size() * sizeof(wchar_t));
            auto* info = reinterpret_cast<FILE_RENAME_INFO*>(buffer.data());
            info->Flags = FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS;
            info->RootDirectory = nullptr;
            info->FileNameLength = static_cast<DWORD>(target.size() * sizeof(wchar_t));
            std::memcpy(info->FileName, target.data(), info->FileNameLength);
            renamed = SetFileInformationByHandle(h, FileRenameInfoEx, info, static_cast<DWORD>(buffer.size())) != FALSE;
        }
        if (renamed)
            FlushFileBuffers(h);
        CloseHandle(h);
        if (ok && !renamed && !MoveFileExW(temp.c_str(), file.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            error = LastError(("cannot replace " + file.u8string()).c_str(), GetLastError());
            ok = false;
        }
        if (!ok)
            DeleteFileW(temp.c_str());
        return ok;
    }

    std::optional<std::string> ReadHandedOverVersion(const fs::path& file)
    {
        std::ifstream in(file, std::ios::binary);
        if (!in)
            return std::nullopt;
        std::string text;
        char buffer[65536];
        while (in.read(buffer, sizeof(buffer)) || in.gcount() > 0)
        {
            text.append(buffer, static_cast<std::size_t>(in.gcount()));
            if (text.size() > (std::size_t{ 16 } << 20))
                return std::nullopt;
        }
        std::string error;
        return HostConfigurationVersion(text, error);
    }

    // --- Fetcher --------------------------------------------------------------------------------------

    Fetcher::Fetcher(Inbox& inbox, FetchFn fetch, fs::path handover_file, LogFn log)
        : inbox_(inbox), fetch_(std::move(fetch)), file_(std::move(handover_file)), log_(std::move(log))
    {
        // A handover already there (from before a restart) counts as handed over, so the same
        // directive again fetches nothing.
        if (auto version = ReadHandedOverVersion(file_))
            delivery_.handed_over = HandedOver{ *version, 0 };
    }

    bool Fetcher::Step(std::uint64_t now_ms)
    {
        const Inbox::Snapshot inbox = inbox_.Read();
        delivery_.wanted = inbox.wanted;
        bool handed = false;
        if (inbox.wanted)
            Attempt(*inbox.wanted, inbox.changed_at_ms, now_ms, handed);
        // A refused directive leaves what is wanted and in effect; it says why the server's latest
        // word is ignored.
        std::optional<std::string> problem;
        if (inbox.refused && failure_)
            problem = *inbox.refused + "; " + *failure_;
        else if (inbox.refused)
            problem = inbox.refused;
        else
            problem = failure_;
        Report(problem);
        return handed;
    }

    void Fetcher::Attempt(const std::string& wanted, std::uint64_t changed_at_ms, std::uint64_t now_ms, bool& handed)
    {
        if ((delivery_.handed_over && delivery_.handed_over->version == wanted) || settled_ == wanted)
        {
            failure_.reset();
            return;
        }
        if (attempted_ != wanted)
        {
            // Another version: the old one's failure and backoff no longer apply.
            attempted_ = wanted;
            next_attempt_ms_.reset();
            retry_ms_ = kFirstRetryMs;
            failure_.reset();
        }
        // The directive may be newer than the step's time (another thread received it), so nothing is subtracted.
        if (now_ms < changed_at_ms + kDebounceMs)
            return;
        if (next_attempt_ms_ && now_ms < *next_attempt_ms_)
            return;
        const std::string reason = Deliver(wanted);
        if (reason.empty())
        {
            settled_ = wanted;
            next_attempt_ms_.reset();
            retry_ms_ = kFirstRetryMs;
            failure_.reset();
            handed = delivery_.handed_over && delivery_.handed_over->at_mono_ns != 0;
        }
        else
        {
            next_attempt_ms_ = now_ms + retry_ms_;
            failure_ = "not fetched: " + reason + kRetryNote + std::to_string(retry_ms_ / 1000) + " s";
            retry_ms_ = std::min(retry_ms_ * 2, kMaxRetryMs);
        }
    }

    std::string Fetcher::Deliver(const std::string& wanted)
    {
        std::string text;
        std::string version;
        if (wanted == kNothing)
        {
            text = kNothingConfiguration;
            version = kNothing;
        }
        else
        {
            Answer answer;
            try
            {
                answer = fetch_();
            }
            catch (const std::exception& e)
            {
                return std::string("the fetch failed: ") + e.what();
            }
            if (!answer.ok)
                return answer.error;
            if (answer.status == 200)
            {
                std::string error;
                auto sent = HostConfigurationVersion(answer.body, error);
                if (!sent)
                    return "the server's answer is refused: " + Printable(error, kMaxReason);
                if (*sent != wanted && log_)
                    log_(hc::LogLevel::Info, "product logs: the server sent host configuration " + *sent +
                                                 " for the directive's " + wanted);
                text = std::move(answer.body);
                version = *sent;
            }
            else if (answer.status == 304)
            {
                // The agent makes no conditional request and the server sends none; a proxy might.
                // "Not modified" is true only when the file in place holds the wanted version.
                if (ReadHandedOverVersion(file_) != wanted)
                    return "unexpected 304 from the server: no handover of " + wanted + " is in place";
                delivery_.handed_over = HandedOver{ wanted, 0 };
                return {};
            }
            else
            {
                const std::string reason = Printable(answer.body, kMaxReason);
                return "the server answered " + std::to_string(answer.status) + (reason.empty() ? "" : ": " + reason);
            }
        }
        std::string error;
        if (!WriteHandover(file_, text, error))
            return "cannot write " + file_.u8string() + ": " + error;
        if (log_)
            log_(hc::LogLevel::Info, "product logs: host configuration " + version + " handed over (" + file_.u8string() + ")");
        delivery_.handed_over = HandedOver{ version, MonotonicMs() * 1000000ull };
        return {};
    }

    void Fetcher::Report(const std::optional<std::string>& problem)
    {
        std::optional<std::string> reason;
        if (problem)
            reason = problem->substr(0, problem->find(kRetryNote));
        if (reason != logged_)
        {
            if (log_)
            {
                if (problem)
                    log_(hc::LogLevel::Error, "product logs: the host configuration the server wants is not handed over: " +
                                                  *problem + " (what is in effect stays)");
                else if (logged_)
                    log_(hc::LogLevel::Info, "product logs: the host configuration the server wants is handed over");
            }
            logged_ = reason;
        }
        delivery_.problem = problem;
    }

    // --- Readings and the table -------------------------------------------------------------------------

    bool ParseReadings(const std::string& text, std::vector<Reading>& out, std::string& error)
    {
        out.clear();
        try
        {
            const json values = json::parse(text);
            if (!values.is_array())
            {
                error = "the readings are not an array";
                return false;
            }
            for (const auto& value : values)
            {
                Reading reading;
                reading.path = value.at("path").get<std::string>();
                const std::string type = value.at("type").get<std::string>();
                const json& v = value.at("value");
                if (type == "bool")
                {
                    reading.type = Reading::Type::Bool;
                    reading.bool_value = v.get<bool>();
                }
                else if (type == "int")
                {
                    reading.type = Reading::Type::Int;
                    reading.int_value = v.get<std::int32_t>();
                }
                else if (type == "string")
                {
                    reading.type = Reading::Type::String;
                    reading.string_value = v.get<std::string>();
                }
                else
                {
                    error = "a reading of type '" + type + "'";
                    return false;
                }
                const std::string status = value.at("status").get<std::string>();
                if (status != "ok" && status != "error")
                {
                    error = "a reading with status '" + status + "'";
                    return false;
                }
                reading.error = status == "error";
                if (value.contains("comment"))
                    reading.comment = value.at("comment").get<std::string>();
                out.push_back(std::move(reading));
            }
            return true;
        }
        catch (const std::exception& e)
        {
            error = std::string("the readings cannot be read: ") + e.what();
            return false;
        }
    }

    namespace
    {
        SensorSpec ParseSpec(const json& value)
        {
            SensorSpec spec;
            if (value.contains("name"))
                spec.name = value.at("name").get<std::string>();
            if (value.contains("path"))
                spec.path = value.at("path").get<std::string>();
            spec.type = value.at("type").get<std::string>();
            spec.description = value.at("description").get<std::string>();
            if (value.contains("unit"))
                spec.unit = value.at("unit").get<int>();
            if (value.contains("ttlSecs"))
                spec.ttl_secs = value.at("ttlSecs").get<std::int64_t>();
            if (value.contains("aggregateData"))
                spec.aggregate_data = value.at("aggregateData").get<bool>();
            if (value.contains("alert"))
            {
                const json& a = value.at("alert");
                AlertSpec alert;
                alert.kind = a.at("kind").get<std::string>();
                alert.property = a.at("property").get<std::string>();
                alert.operation = a.at("operation").get<std::string>();
                alert.repeat = a.at("repeat").get<std::string>();
                alert.destination = a.at("destination").get<std::string>();
                alert.icon = a.at("icon").get<std::string>();
                alert.notification = a.at("template").get<std::string>();
                const json& target = a.at("target");
                alert.target = target.is_string() ? target.get<std::string>() : target.dump();
                spec.alert = alert;
            }
            return spec;
        }
    } // namespace

    bool ParseSensorTable(const std::string& text, SensorTable& out, std::string& error)
    {
        try
        {
            const json table = json::parse(text);
            SensorTable parsed;
            parsed.root = table.at("root").get<std::string>();
            parsed.period_secs = table.at("periodSecs").get<std::int64_t>();
            parsed.stale_secs = table.at("staleSecs").get<std::int64_t>();
            parsed.max_sources = table.at("maxSources").get<std::size_t>();
            for (const auto& sensor : table.at("sensors"))
                parsed.sensors.push_back(ParseSpec(sensor));
            const json& source = table.at("source");
            parsed.source = ParseSpec(source);
            parsed.source_folder = source.at("folder").get<std::string>();
            for (const auto& state : source.at("states"))
                parsed.source_states.push_back(state.get<std::string>());
            if (parsed.period_secs <= 0 || parsed.stale_secs <= 0)
            {
                error = "the sensor table has no period";
                return false;
            }
            out = std::move(parsed);
            return true;
        }
        catch (const std::exception& e)
        {
            error = std::string("the sensor table cannot be read: ") + e.what();
            return false;
        }
    }

    const SensorSpec* SensorTable::SpecFor(const std::string& path, bool& is_source) const
    {
        is_source = false;
        for (const auto& sensor : sensors)
            if (sensor.path == path)
                return &sensor;
        const std::string prefix = source_folder + "/";
        if (path.size() > prefix.size() && path.compare(0, prefix.size(), prefix) == 0 &&
            path.find('/', prefix.size()) == std::string::npos)
        {
            is_source = true;
            return &source;
        }
        return nullptr;
    }

    // --- The worker -------------------------------------------------------------------------------------

    ProductLogsWorker::ProductLogsWorker(WorkerDeps deps)
        : deps_(std::move(deps)), fetcher_(inbox_, deps_.fetch, deps_.handover_file, deps_.log)
    {
        wrapped_.context = this;
        wrapped_.query_state = &CbQuery;
        wrapped_.start = &CbStart;
        wrapped_.stop = &CbStop;
        wrapped_.set_start_type = &CbSetStart;
        wrapped_.restart = &CbRestart;
    }

    ProductLogsWorker::~ProductLogsWorker()
    {
        Stop();
    }

    void ProductLogsWorker::OnDirective(const std::string& verb, const std::string& payload)
    {
        try
        {
            inbox_.Receive(verb, payload, Now());
        }
        catch (...)
        {
            // Only an allocation can fail here; the directive comes again.
        }
    }

    void ProductLogsWorker::Start()
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (thread_.joinable() || stop_)
            return;
        // Rule 6: a thread that cannot be made leaves product logs off; the agent runs on.
        try
        {
            thread_ = std::thread([this] { Run(); });
            if (deps_.other_products)
                deps_.other_products->Start();
        }
        catch (const std::exception& e)
        {
            Report("start", std::string("product logs are off: the worker thread cannot start: ") + e.what());
        }
    }

    void ProductLogsWorker::Run()
    {
        for (;;)
        {
            try
            {
                Step();
            }
            catch (const std::exception& e)
            {
                Report("step", std::string("unexpected error: ") + e.what());
            }
            catch (...)
            {
                Report("step", "unexpected error");
            }
            std::unique_lock<std::mutex> wait(mutex_);
            if (cv_.wait_for(wait, std::chrono::milliseconds(kTickMs), [this] { return stop_; }))
                return;
        }
    }

    void ProductLogsWorker::Stop()
    {
        {
            std::lock_guard<std::mutex> lock(mutex_);
            stop_ = true;
        }
        cv_.notify_all();
        if (thread_.joinable() && thread_.get_id() != std::this_thread::get_id())
            thread_.join();
        if (deps_.other_products)
            deps_.other_products->Stop();
        sink_.reset();
        if (handle_ != nullptr)
        {
            hsm_logs_close(handle_);
            handle_ = nullptr;
        }
    }

    bool ProductLogsWorker::StopRequested() const
    {
        std::lock_guard<std::mutex> lock(mutex_);
        return stop_;
    }

    std::uint64_t ProductLogsWorker::Now() const
    {
        return deps_.now_ms ? deps_.now_ms() : MonotonicMs();
    }

    std::int64_t ProductLogsWorker::Wall() const
    {
        if (deps_.wall_ms)
            return deps_.wall_ms();
        return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    }

    void ProductLogsWorker::Report(const std::string& what, const std::string& error)
    {
        auto& last = failures_[what];
        if (last != error && deps_.log)
            deps_.log(hc::LogLevel::Error, "product logs: " + error);
        last = error;
    }

    void ProductLogsWorker::Recovered(const std::string& what)
    {
        auto it = failures_.find(what);
        if (it != failures_.end() && !it->second.empty())
        {
            if (deps_.log)
                deps_.log(hc::LogLevel::Info, "product logs: " + what + " works again");
            it->second.clear();
        }
    }

    bool ProductLogsWorker::Prepare(const char* when)
    {
        if (!deps_.prepare)
            return true;
        std::string error;
        bool ok = false;
        try
        {
            ok = deps_.prepare(error);
        }
        catch (const std::exception& e)
        {
            error = std::string("unexpected error: ") + e.what();
        }
        if (!ok)
        {
            Report("prepare", std::string("the state directory must not be used (") + when + "): " + error +
                                  "; nothing is fetched, applied or deleted until it is fixed");
            return false;
        }
        Recovered("prepare");
        return true;
    }

    bool ProductLogsWorker::PrepareIfStopped()
    {
        hsm_logs_service_state_t state{};
        char error[HSM_LOGS_ERROR_SIZE] = {};
        if (deps_.host.query_state == nullptr ||
            deps_.host.query_state(deps_.host.context, &state, error, sizeof(error)) != 0)
        {
            Report("prepare", std::string("cannot query HsmVector: ") + error);
            return false;
        }
        if (state.exists != 0 && state.running != 0)
        {
            // A walk while Vector runs could meet the files it writes: the install prepared it.
            if (deps_.log)
                deps_.log(hc::LogLevel::Info, "product logs: HsmVector runs; its state directory stays as the install "
                                              "prepared it (prepared again before the agent starts it)");
            return true;
        }
        return Prepare("at the worker's start");
    }

    bool ProductLogsWorker::Open()
    {
        if (!PrepareIfStopped())
            return false;
        char* e = nullptr;
        hsm_logs_t* handle = hsm_logs_open(deps_.layout_json.c_str(), &wrapped_, &e);
        Owned error(e);
        if (handle == nullptr)
        {
            Report("open", "cannot open: " + (e != nullptr ? error.str() : std::string("no reason given")));
            return false;
        }
        Recovered("open");
        handle_ = handle;

        std::string table_error;
        auto table_json = SensorTableJson(table_error);
        SensorTable table;
        if (!table_json || !ParseSensorTable(*table_json, table, table_error))
            Report("table", "no sensors are posted: " + table_error);
        else
        {
            table_ = table;
            if (deps_.make_sink)
                sink_ = deps_.make_sink(table);
        }
        if (deps_.log)
            deps_.log(hc::LogLevel::Info, "product logs: on; the host configuration is fetched on the server's " +
                                              std::string(kDirective) + " directive and handed over in " +
                                              deps_.handover_file.u8string());
        return true;
    }

    void ProductLogsWorker::Step()
    {
        const std::uint64_t now = Now();
        if (handle_ == nullptr)
        {
            if (last_open_try_ && now - *last_open_try_ < kPassPeriodMs)
                return;
            last_open_try_ = now;
            if (!Open())
                return;
        }
        const bool handed = fetcher_.Step(now);
        // The other products' handover changed (#2118 part 6c-2): applied at once, as the own one.
        const bool others_handed = deps_.other_products && deps_.other_products->TakeHanded();
        if (handed || others_handed || !last_pass_ || now - *last_pass_ >= kPassPeriodMs)
            Pass(now);
        if (table_ && !status_.empty() && (!last_post_ || now - *last_post_ >= static_cast<std::uint64_t>(table_->period_secs) * 1000))
            Post(now);
        if (deps_.other_products)
        {
            // The other products (#2118 parts 6a, 6c-2): its own failures are its own to log.
            try
            {
                if (auto reading = deps_.other_products->Step(now, status_))
                    other_products_ = std::move(reading);
            }
            catch (const std::exception& e)
            {
                Report("keys", std::string("the keys of other products are not checked: ") + e.what());
            }
            if (other_products_ && sink_)
            {
                const PostResult result = sink_->Post({ *other_products_ });
                if (!result.failed.empty())
                    Report("keys", "Other products is not posted: " + result.Text());
                else
                {
                    Recovered("keys");
                    other_products_.reset();
                }
            }
        }
    }

    void ProductLogsWorker::Pass(std::uint64_t now)
    {
        last_pass_ = now;
        char* e = nullptr;
        const std::string handover = deps_.handover_file.u8string();
        char* status = hsm_logs_pass(handle_, handover.c_str(), Wall(), &e);
        std::string error;
        auto text = Take(status, e, error);
        if (!text)
        {
            Report("pass", "a pass failed: " + error);
            return;
        }
        Recovered("pass");
        status_ = *text;
        status_at_ = now;
        // The pass's own problems (the Linux helper's log): logged when they change. A broken status
        // says nothing here: the readings refuse it loudly.
        const auto said = PassLogOf(status_);
        if (!said)
            return;
        if (said->problems != last_problems_ && deps_.log)
            deps_.log(hc::LogLevel::Info, said->problems.empty() ? "product logs: the pass reports no problem"
                                                                 : "product logs: the pass reports: " + said->problems);
        last_problems_ = said->problems;
        // Each undelivered file this pass deleted after its retention: never silent (rule 8).
        if (deps_.log)
            for (const auto& line : said->undelivered_deleted)
                deps_.log(hc::LogLevel::Error, "product logs: " + line);
        // Each read-position folder of a source that is gone the pass removed (#2102).
        if (deps_.log)
            for (const auto& line : said->notes)
                deps_.log(hc::LogLevel::Info, "product logs: " + line);
    }

    std::optional<PassLog> PassLogOf(const std::string& status)
    {
        try
        {
            const json parsed = json::parse(status);
            PassLog said;
            if (parsed.contains("problems"))
                for (const auto& problem : parsed.at("problems"))
                    said.problems += (said.problems.empty() ? "" : "; ") + problem.get<std::string>();
            if (parsed.contains("undeliveredDeleted"))
                for (const auto& line : parsed.at("undeliveredDeleted"))
                    said.undelivered_deleted.push_back(line.get<std::string>());
            if (parsed.contains("notes"))
                for (const auto& line : parsed.at("notes"))
                    said.notes.push_back(line.get<std::string>());
            return said;
        }
        catch (const std::exception&)
        {
            return std::nullopt;
        }
    }

    void ProductLogsWorker::Post(std::uint64_t now)
    {
        last_post_ = now;
        if (now - status_at_ > static_cast<std::uint64_t>(table_->stale_secs) * 1000)
        {
            // Passes fail: nothing is posted, so `Vector running` turns to Timeout; totals after the
            // outage are measured from the next good status.
            baselines_.Reset();
            Report("post", "the last good pass is " + std::to_string((now - status_at_) / 1000) + " s old: nothing is posted");
            return;
        }
        const std::string delivery = DeliveryJson(fetcher_.delivery());
        std::string error;
        std::vector<Reading> readings;
        if (!baselines_.Readings(status_, &delivery, readings, error))
        {
            Report("post", "the sensors are not posted: " + error);
            return;
        }
        if (!sink_)
            return;
        const PostResult result = sink_->Post(readings);
        // Only what was delivered moves on (rule 8): a failed counter's next post covers this interval.
        baselines_.Posted(status_, readings, result);
        if (!result.failed.empty())
            Report("post", "the sensors are not posted: " + result.Text());
        else
            Recovered("post");
    }

    // --- What the readings are measured from ---------------------------------------------------------------

    std::string PostResult::Text() const
    {
        std::string text;
        for (const auto& [path, why] : failed)
            text += (text.empty() ? "" : "; ") + path + ": " + why;
        return text;
    }

    bool PostBaselines::Readings(const std::string& status, const std::string* delivery, std::vector<Reading>& out,
                                 std::string& error)
    {
        out.clear();
        auto text = ReadingsJson(status, last_ ? &*last_ : nullptr, delivery, error);
        if (!text || !ParseReadings(*text, out, error))
            return false;
        // A reading whose last post failed is measured again from the status it was measured from then.
        std::map<std::string, std::vector<Reading>> from_older;
        for (auto& reading : out)
        {
            const auto held = held_.find(reading.path);
            if (held == held_.end())
                continue;
            auto older = from_older.find(held->second);
            if (older == from_older.end())
            {
                std::vector<Reading> readings;
                std::string ignored;
                auto older_text = ReadingsJson(status, &held->second, delivery, ignored);
                if (!older_text || !ParseReadings(*older_text, readings, ignored))
                    readings.clear();
                older = from_older.emplace(held->second, std::move(readings)).first;
            }
            for (const auto& candidate : older->second)
                if (candidate.path == reading.path)
                {
                    reading = candidate;
                    break;
                }
        }
        return true;
    }

    void PostBaselines::Posted(const std::string& status, const std::vector<Reading>& readings, const PostResult& result)
    {
        // A reading not delivered stays measured from where it was; everything else, and a held reading
        // the status no longer has, moves on.
        std::map<std::string, std::string> held;
        for (const auto& reading : readings)
        {
            if (result.failed.find(reading.path) == result.failed.end())
                continue;
            const auto older = held_.find(reading.path);
            if (older != held_.end())
                held.emplace(reading.path, older->second);
            else if (last_)
                held.emplace(reading.path, *last_);
        }
        held_ = std::move(held);
        last_ = status;
    }

    void PostBaselines::Reset()
    {
        last_.reset();
        held_.clear();
    }

    // --- The callbacks the pass calls (its own thread: this worker's) -----------------------------------

    int32_t ProductLogsWorker::CbQuery(void* context, hsm_logs_service_state_t* state, char* error, size_t size)
    {
        auto* self = static_cast<ProductLogsWorker*>(context);
        return self->deps_.host.query_state(self->deps_.host.context, state, error, size);
    }

    namespace
    {
        int32_t Refuse(const std::string& reason, char* error, size_t size)
        {
            if (error != nullptr && size > 0)
            {
                const size_t n = std::min(reason.size(), size - 1);
                std::memcpy(error, reason.data(), n);
                error[n] = '\0';
            }
            return 1;
        }
    } // namespace

    int32_t ProductLogsWorker::CbStart(void* context, char* error, size_t size)
    {
        auto* self = static_cast<ProductLogsWorker*>(context);
        try
        {
            // HsmVector is stopped (the pass starts only a stopped one): the moment to prepare.
            if (!self->Prepare("before HsmVector is started"))
                return Refuse("the state directory must not be used: not started", error, size);
        }
        catch (...)
        {
            return Refuse("unexpected error while preparing the state directory", error, size);
        }
        return self->deps_.host.start(self->deps_.host.context, error, size);
    }

    int32_t ProductLogsWorker::CbStop(void* context, char* error, size_t size)
    {
        auto* self = static_cast<ProductLogsWorker*>(context);
        return self->deps_.host.stop(self->deps_.host.context, error, size);
    }

    int32_t ProductLogsWorker::CbSetStart(void* context, int32_t start_type, char* error, size_t size)
    {
        auto* self = static_cast<ProductLogsWorker*>(context);
        return self->deps_.host.set_start_type(self->deps_.host.context, start_type, error, size);
    }

    int32_t ProductLogsWorker::CbRestart(void* context, char* error, size_t size)
    {
        auto* self = static_cast<ProductLogsWorker*>(context);
        // Stop, prepare while it is stopped, start: the restart of the agent's SCM code, split.
        const int32_t stopped = self->deps_.host.stop(self->deps_.host.context, error, size);
        if (stopped != 0)
            return stopped;
        return CbStart(context, error, size);
    }
} // namespace hsm::agent::logs
