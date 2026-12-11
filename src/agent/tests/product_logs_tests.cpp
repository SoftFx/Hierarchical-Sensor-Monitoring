// Product logs runtime tests (#2040, part W2 step 5): the agent's worker over the shared Rust library
// (linked for real), name-dispatched like the other agent suites.
//
//   - the directive, the debounce, the fetch, its failures and back-off, a 304, `none`
//     (the Linux probe's log_configuration rules, against a scripted server);
//   - the real fetch through the collector against a loopback HTTP server (path, headers, limit);
//   - the handover write: atomic, a stale temp never reused, a failed replace keeps the file in place;
//   - the delivery JSON as the library reads it;
//   - the sensor table is the golden one, and the collector registers the sensors from it;
//   - a whole run in-process: preparation, open, fetch, handover, passes, readings, posts;
//   - disabled: nothing is made; an error of the library is reported, never thrown;
//   - the keys of other products, and the products they serve shipped with their own keys against a
//     loopback server (#2118 parts 6a, 6c-2).

#include "agent/allow_logs_folder.hpp"
#include "agent/other_products.hpp"
#include "agent/product_keys.hpp"
#include "agent/product_logs.hpp"

#include "http_capture_server.hpp"

#include <nlohmann/json.hpp>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <functional>
#include <iostream>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <sstream>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <aclapi.h>
#include <sddl.h>

namespace
{
    namespace fs = std::filesystem;
    namespace logs = hsm::agent::logs;
    namespace hc = hsm::collector;
    using json = nlohmann::json;

    int g_failures = 0;

    void Check(bool condition, const std::string& what)
    {
        if (!condition)
        {
            ++g_failures;
            std::cerr << "FAILED: " << what << '\n';
        }
    }

    // The detail is taken by reference and read only after the call: an argument such as
    // `"..." + error` would be built before the checked call fills `error` (the order of
    // argument evaluation is unspecified, and MSVC goes right to left).
    void Check(bool condition, const std::string& what, const std::string& detail)
    {
        if (!condition)
        {
            ++g_failures;
            std::cerr << "FAILED: " << what << detail << '\n';
        }
    }

    template <typename A, typename B>
    void CheckEq(const A& actual, const B& expected, const std::string& what)
    {
        if (!(actual == expected))
        {
            ++g_failures;
            std::cerr << "FAILED: " << what << "\n  expected: " << expected << "\n  actual:   " << actual << '\n';
        }
    }

    std::string ReadFile(const fs::path& path)
    {
        std::ifstream in(path, std::ios::binary);
        std::stringstream ss;
        ss << in.rdbuf();
        return ss.str();
    }

    void WriteFile(const fs::path& path, const std::string& text)
    {
        std::ofstream out(path, std::ios::binary | std::ios::trunc);
        out << text;
    }

    // A fresh folder under the long name of %TEMP% (the library refuses 8.3 names).
    fs::path Scratch(const std::string& name)
    {
        wchar_t buffer[MAX_PATH * 2];
        const fs::path temp = fs::temp_directory_path();
        const DWORD n = GetLongPathNameW(temp.c_str(), buffer, static_cast<DWORD>(std::size(buffer)));
        const fs::path base = n > 0 && n < std::size(buffer) ? fs::path(buffer) : temp;
        const fs::path dir = base / ("hsm-agent-logs-" + name + "-" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        fs::remove_all(dir, ec);
        fs::create_directories(dir);
        return dir;
    }

    std::string Golden(const char* name)
    {
        return ReadFile(fs::path(HSM_REPO_ROOT) / "tests" / "contracts" / "product-logs" / name);
    }

    std::string GoldenVersion()
    {
        return json::parse(Golden("host-configuration.windows.json")).at("version").get<std::string>();
    }

    struct Logged
    {
        std::vector<std::pair<hc::LogLevel, std::string>> lines;
        logs::LogFn Fn()
        {
            return [this](hc::LogLevel level, const std::string& line) { lines.emplace_back(level, line); };
        }
        int Count(const std::string& part) const
        {
            int n = 0;
            for (const auto& [level, line] : lines)
                if (line.find(part) != std::string::npos)
                    ++n;
            return n;
        }
    };

    // Answers from a script; counts the fetches.
    struct Script
    {
        std::vector<logs::Answer> answers;
        int calls = 0;
        logs::FetchFn Fn()
        {
            return [this] {
                ++calls;
                if (answers.empty())
                {
                    logs::Answer none;
                    none.error = "no more answers";
                    return none;
                }
                logs::Answer next = answers.front();
                answers.erase(answers.begin());
                return next;
            };
        }
    };

    logs::Answer Http(int status, std::string body)
    {
        logs::Answer answer;
        answer.ok = true;
        answer.status = status;
        answer.body = std::move(body);
        return answer;
    }

    struct FetchWorld
    {
        fs::path dir;
        fs::path file;
        logs::Inbox inbox;
        Script script;
        Logged logged;
        std::unique_ptr<logs::Fetcher> fetcher;

        explicit FetchWorld(const std::string& name, std::vector<logs::Answer> answers = {})
        {
            dir = Scratch(name);
            fs::create_directories(dir / "handover");
            file = dir / "handover" / "host-configuration.json";
            script.answers = std::move(answers);
            Make();
        }
        void Make() { fetcher = std::make_unique<logs::Fetcher>(inbox, script.Fn(), file, logged.Fn()); }
        void Directive(const std::string& payload, std::uint64_t at_ms) { inbox.Receive(logs::kDirective, payload, at_ms); }
        bool Step(std::uint64_t at_ms) { return fetcher->Step(at_ms); }
        std::string Problem() const { return fetcher->delivery().problem.value_or(""); }
        ~FetchWorld()
        {
            std::error_code ec;
            fs::remove_all(dir, ec);
        }
    };

    // --- The directive and the fetch -----------------------------------------------------------------

    void DirectiveIsParsedAndDebounced()
    {
        Check(!logs::ParseDirective("update-available", "1.2.3"), "another directive is not ours");
        auto ok = logs::ParseDirective(logs::kDirective, " rules-7.a_b ");
        Check(ok && ok->ok && ok->value == "rules-7.a_b", "a version, trimmed");
        auto nothing = logs::ParseDirective(logs::kDirective, "none");
        Check(nothing && nothing->ok && nothing->value == "none", "none");
        for (const char* bad : { "", "a b", "v/1", "x\r\ny", "\xC3\xA9" })
        {
            auto refused = logs::ParseDirective(logs::kDirective, bad);
            Check(refused && !refused->ok && refused->value.find("names no version") != std::string::npos,
                  std::string("refused: ") + bad);
        }
        Check(!logs::ParseDirective(logs::kDirective, std::string(65, 'a'))->ok, "65 characters are too many");

        // The server's repeats do not restart the debounce; another version does.
        FetchWorld world("debounce", { Http(200, Golden("host-configuration.windows.json")) });
        world.Directive(GoldenVersion(), 1000);
        world.Step(1500);
        world.Directive(GoldenVersion(), 2500);
        world.Step(2999);
        CheckEq(world.script.calls, 0, "nothing fetched within 2 s of the directive");
        Check(world.Step(3000), "fetched and handed over 2 s after the first directive, the repeat ignored");
        CheckEq(world.script.calls, 1, "one fetch");
        CheckEq(ReadFile(world.file), Golden("host-configuration.windows.json"), "the handover is the answer, byte for byte");
        const auto& handed = world.fetcher->delivery().handed_over;
        Check(handed && handed->version == GoldenVersion() && handed->at_mono_ns != 0, "handed over now");
        Check(!world.Step(60000), "the same directive again changes nothing");
        CheckEq(world.script.calls, 1, "and fetches nothing");
        CheckEq(world.Problem(), std::string(), "no problem");

        // A directive received after the step took its time (the collector's thread runs on) waits as any other.
        FetchWorld late("debounce-late", { Http(200, Golden("host-configuration.windows.json")) });
        late.Directive(GoldenVersion(), 1001);
        late.Step(1000);
        CheckEq(late.script.calls, 0, "nothing fetched by the step it arrived in");
        Check(late.Step(3001), "handed over 2 s after it arrived");

        // A new agent over the same folder: the handover in place counts.
        world.Make();
        Check(world.fetcher->delivery().handed_over && world.fetcher->delivery().handed_over->at_mono_ns == 0,
              "a handover found at start is handed over, its time unknown");
        world.Directive(GoldenVersion(), 70000);
        Check(!world.Step(90000), "and is not fetched again");
        CheckEq(world.script.calls, 1, "no fetch after a restart");
    }

    void FailedFetchKeepsWhatIsInEffectAndBacksOff()
    {
        const std::string good = Golden("host-configuration.windows.json");
        FetchWorld world("backoff", { Http(503, "busy\r\nnow"), Http(200, "{\"version\":\"9\",\"other\":1}"),
                                      logs::Answer{ false, 0, {}, "GET /api/agent/log-configuration failed: timeout." } });
        std::string seeded;
        Check(logs::WriteHandover(world.file, "{\"version\":\"old\"}", seeded), "seed: ", seeded);
        world.Make();
        world.Directive("9", 0);
        world.Step(2000);
        CheckEq(world.Problem(), std::string("not fetched: the server answered 503: busy??now; tried again in 30 s"),
                "a 503 is reported with its reason, control characters replaced");
        CheckEq(ReadFile(world.file), std::string("{\"version\":\"old\"}"), "what is in effect stays");
        world.Step(31999);
        CheckEq(world.script.calls, 1, "no retry before 30 s");
        world.Step(32000);
        CheckEq(world.script.calls, 2, "retried after 30 s");
        Check(world.Problem().find("the server's answer is refused: not a host configuration") == 0 ||
                  world.Problem().find("not fetched: the server's answer is refused") == 0,
              "an answer that is not a host configuration is refused: " + world.Problem());
        Check(world.Problem().find("tried again in 60 s") != std::string::npos, "the back-off doubles: " + world.Problem());
        CheckEq(ReadFile(world.file), std::string("{\"version\":\"old\"}"), "a refused answer replaces nothing");
        CheckEq(world.logged.Count("is not handed over"), 2, "each distinct reason is logged once");
        world.Step(92000);
        CheckEq(world.script.calls, 3, "retried after 60 s more");
        Check(world.Problem().find("timeout") != std::string::npos, "no answer is a failure too");
        world.Step(100000);
        CheckEq(world.script.calls, 3, "and backs off 120 s");

        // Another version: at once (after its debounce), the back-off forgotten.
        world.script.answers = { Http(200, good) };
        world.Directive(GoldenVersion(), 101000);
        world.Step(103000);
        CheckEq(world.script.calls, 4, "another version is fetched at once");
        CheckEq(world.Problem(), std::string(), "and the problem goes");
        CheckEq(world.logged.Count("is handed over"), 1, "the recovery is logged once");

        // A refused directive leaves what is wanted, and says why.
        world.Directive("bad version!", 200000);
        world.Step(200000);
        Check(world.Problem().find("names no version") != std::string::npos, "a refused directive is the problem");
        Check(world.fetcher->delivery().wanted == GoldenVersion(), "what is wanted stays");
    }

    void NotModifiedCountsOnlyWhenTheHandoverHoldsTheVersion()
    {
        FetchWorld world("not-modified", { Http(304, ""), Http(304, "") });
        world.Directive("v2", 0);
        Check(!world.Step(2000), "a 304 with nothing in place hands nothing over");
        Check(world.Problem().find("unexpected 304 from the server: no handover of v2 is in place") != std::string::npos,
              "and is a failure: " + world.Problem());
        Check(!fs::exists(world.file), "nothing written");

        // The file in place holds the wanted version (written behind the fetcher's back).
        std::string error;
        Check(logs::WriteHandover(world.file, "{\"version\":\"v3\"}", error), "seed: ", error);
        world.Directive("v3", 40000);
        Check(!world.Step(42000), "a 304 over the wanted version is no new handover (no extra pass)");
        CheckEq(world.Problem(), std::string(), "and no problem");
        Check(world.fetcher->delivery().handed_over && world.fetcher->delivery().handed_over->version == "v3" &&
                  world.fetcher->delivery().handed_over->at_mono_ns == 0,
              "handed over, its time unknown");
        CheckEq(world.script.calls, 2, "two fetches");
    }

    void NothingHandsOverTheEmptyConfiguration()
    {
        FetchWorld world("none");
        world.Directive("none", 0);
        Check(world.Step(2000), "none is handed over without a fetch");
        CheckEq(world.script.calls, 0, "no fetch");
        std::string error;
        CheckEq(logs::HostConfigurationVersion(ReadFile(world.file), error).value_or("?"), std::string("none"),
                "the empty configuration, which a pass reads");
    }

    // The real fetch: through the collector, to a loopback server.
    void FetchThroughTheCollectorAgainstAFakeServer()
    {
        const auto make = [](int port) {
            hc::CollectorOptions options;
            options.access_key = "logs-key";
            options.server_address = "http://127.0.0.1";
            options.port = port;
            options.allow_plaintext_transport = true;
            options.extra_request_headers.push_back({ "X-Agent-Version", "0.8.0" });
            options.extra_request_headers.push_back({ "X-Agent-Platform", logs::kPlatform });
            return std::make_unique<hc::Collector>(options);
        };
        {
            const std::string body = Golden("host-configuration.windows.json");
            hsm::test::HttpCaptureServer server(200, {}, {}, body);
            auto collector = make(server.Port());
            const logs::Answer answer = logs::FetchThroughCollector(collector->handle(), {});
            Check(answer.ok && answer.status == 200 && answer.body == body, "a 200 brings the body: ", answer.error);
            const auto& request = server.Request();
            CheckEq(request.method + " " + request.path, std::string("GET /api/agent/log-configuration?platform=windows"),
                    "the GET asks for the Windows configuration");
            const std::string headers = "\r\n" + request.headers + "\r\n";
            Check(headers.find("\r\nKey: logs-key\r\n") != std::string::npos, "the key travels");
            Check(headers.find("\r\nX-Agent-Platform: windows\r\n") != std::string::npos, "X-Agent-Platform: windows");
            Check(headers.find("\r\nX-Agent-Version: 0.8.0\r\n") != std::string::npos, "X-Agent-Version");
        }
        {
            hsm::test::HttpCaptureServer server(304, {}, {}, "");
            auto collector = make(server.Port());
            const logs::Answer answer = logs::FetchThroughCollector(collector->handle(), {});
            Check(answer.ok && answer.status == 304, "a 304 is an answer the fetcher judges");
        }
        {
            hsm::test::HttpCaptureServer server(200, {}, {}, std::string(logs::kMaxBytes + 1, 'x'));
            auto collector = make(server.Port());
            const logs::Answer answer = logs::FetchThroughCollector(collector->handle(), {});
            Check(!answer.ok && answer.error.find("4194304") != std::string::npos, "a body past 4 MiB is refused: ", answer.error);
        }
    }

    // --- The handover write ---------------------------------------------------------------------------

    void HandoverWriteIsAtomic()
    {
        const fs::path dir = Scratch("handover");
        const fs::path file = dir / "host-configuration.json";
        const fs::path temp = dir / ".host-configuration.json.tmp";
        std::string error;

        // A stale temp file is deleted, never reused.
        WriteFile(temp, "planted");
        HANDLE planted = CreateFileW(temp.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                                     OPEN_EXISTING, 0, nullptr);
        FILE_ID_INFO before{};
        GetFileInformationByHandleEx(planted, FileIdInfo, &before, sizeof(before));
        CloseHandle(planted);
        Check(logs::WriteHandover(file, "{\"version\":\"1\"}", error), "written: ", error);
        CheckEq(ReadFile(file), std::string("{\"version\":\"1\"}"), "the content");
        Check(!fs::exists(temp), "no temp file left");
        HANDLE written = CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        FILE_ID_INFO after{};
        GetFileInformationByHandleEx(written, FileIdInfo, &after, sizeof(after));
        CloseHandle(written);
        Check(std::memcmp(&before.FileId, &after.FileId, sizeof(before.FileId)) != 0, "the planted temp file is not the new file");

        // A reader that shares delete (as a pass reads it) does not stop the replace.
        HANDLE reader = CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                    nullptr, OPEN_EXISTING, 0, nullptr);
        Check(logs::WriteHandover(file, "{\"version\":\"2\"}", error), "replaced under a reader: ", error);
        CloseHandle(reader);
        CheckEq(ReadFile(file), std::string("{\"version\":\"2\"}"), "the new content");

        // A replace that fails (a holder that does not share delete) keeps the file in place, whole.
        HANDLE holder = CreateFileW(file.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        Check(!logs::WriteHandover(file, "{\"version\":\"3\"}", error), "the replace fails while held");
        CloseHandle(holder);
        Check(error.find("cannot replace") != std::string::npos, "and says so: ", error);
        CheckEq(ReadFile(file), std::string("{\"version\":\"2\"}"), "the file in place is untouched");
        Check(!fs::exists(temp), "the temp file is removed");

        // A missing folder is not created; a junction is not followed.
        Check(!logs::WriteHandover(dir / "missing" / "host-configuration.json", "{}", error) &&
                  error.find("is missing") != std::string::npos,
              "a missing folder: ", error);
        fs::create_directories(dir / "target");
        const std::wstring command = L"cmd /c mklink /J \"" + (dir / L"link").wstring() + L"\" \"" + (dir / L"target").wstring() + L"\" >nul";
        _wsystem(command.c_str());
        Check(!logs::WriteHandover(dir / "link" / "host-configuration.json", "{}", error) &&
                  error.find("reparse point") != std::string::npos,
              "a junction is refused: ", error);
        Check(fs::is_empty(dir / "target"), "nothing written behind it");
        std::error_code ec;
        fs::remove(dir / "link", ec);
        fs::remove_all(dir, ec);
    }

    // --- The library ------------------------------------------------------------------------------------

    // A fake HsmVector for hsm_logs_open: exists, its state as `running` says; counts the calls.
    struct FakeVector
    {
        bool running = false;
        std::map<std::string, int> calls;
        /// Runs at each state query (every pass makes one); empty: nothing.
        std::function<void()> on_query;
        hsm_logs_host_t Host()
        {
            hsm_logs_host_t host{};
            host.context = this;
            host.query_state = [](void* c, hsm_logs_service_state_t* state, char*, size_t) -> int32_t {
                auto& self = *static_cast<FakeVector*>(c);
                ++self.calls["query"];
                if (self.on_query)
                    self.on_query();
                state->exists = 1;
                state->running = self.running ? 1 : 0;
                state->start_type = HSM_LOGS_START_MANUAL;
                return 0;
            };
            host.start = [](void* c, char*, size_t) -> int32_t {
                auto& self = *static_cast<FakeVector*>(c);
                ++self.calls["start"];
                self.running = true;
                return 0;
            };
            host.stop = [](void* c, char*, size_t) -> int32_t {
                auto& self = *static_cast<FakeVector*>(c);
                ++self.calls["stop"];
                self.running = false;
                return 0;
            };
            host.set_start_type = [](void* c, int32_t, char*, size_t) -> int32_t {
                ++static_cast<FakeVector*>(c)->calls["set_start_type"];
                return 0;
            };
            host.restart = [](void* c, char*, size_t) -> int32_t {
                ++static_cast<FakeVector*>(c)->calls["restart"];
                return 0;
            };
            return host;
        }
    };

    // Records what would be posted.
    struct RecordingSink : logs::ReadingsSink
    {
        std::vector<std::vector<logs::Reading>>* posts;
        explicit RecordingSink(std::vector<std::vector<logs::Reading>>* p) : posts(p) {}
        logs::PostResult Post(const std::vector<logs::Reading>& readings) override
        {
            posts->push_back(readings);
            return {};
        }
    };

    // Hands the worker what a test put in `next`, and counts the worker's calls.
    struct FakeOthers : logs::OtherProductsSource
    {
        std::optional<logs::Reading>* next = nullptr;
        bool handed = false;
        int starts = 0;
        int stops = 0;
        void Start() override { ++starts; }
        void Stop() override { ++stops; }
        std::optional<logs::Reading> Step(std::uint64_t, const std::string&) override
        {
            auto reading = std::move(*next);
            next->reset();
            return reading;
        }
        bool TakeHanded() override { return std::exchange(handed, false); }
    };

    struct WorkerWorld
    {
        fs::path dir;
        FakeVector vector;
        Script script;
        Logged logged;
        int prepared = 0;
        bool prepare_ok = true;
        std::uint64_t now = 0;
        std::vector<std::vector<logs::Reading>> posts;
        /// What the keys of other products hand the worker on its next step (#2118 part 6a).
        std::optional<logs::Reading> other_products;
        std::shared_ptr<FakeOthers> fake_others = std::make_shared<FakeOthers>();
        std::unique_ptr<logs::ProductLogsWorker> worker;

        /// `others`: the other products the worker drives (null: `fake_others`), made for the world's folder.
        explicit WorkerWorld(const std::string& name, std::string layout = {},
                             std::function<std::shared_ptr<logs::OtherProductsSource>(const fs::path&, const logs::LogFn&)> others = {})
        {
            dir = Scratch(name);
            fs::create_directories(dir / "pd");
            fs::create_directories(dir / "state" / "handover");
            logs::WorkerDeps deps;
            deps.fetch = script.Fn();
            deps.make_sink = [this](const logs::SensorTable&) { return std::make_unique<RecordingSink>(&posts); };
            deps.prepare = [this](std::string& error) {
                ++prepared;
                if (!prepare_ok)
                    error = "a junction at HSM\\vector\\data";
                return prepare_ok;
            };
            deps.host = vector.Host();
            deps.layout_json = layout.empty() ? json{ { "programData", (dir / "pd").u8string() },
                                                      { "stateDir", (dir / "state").u8string() },
                                                      { "vectorBin", (dir / "vector.exe").u8string() } }
                                                    .dump()
                                              : layout;
            deps.handover_file = dir / "state" / "handover" / "host-configuration.json";
            deps.log = logged.Fn();
            deps.now_ms = [this] { return now; };
            deps.wall_ms = [this] { return static_cast<std::int64_t>(1700000000000 + now); };
            fake_others->next = &other_products;
            deps.other_products = others ? others(dir, deps.log) : fake_others;
            worker =std::make_unique<logs::ProductLogsWorker>(std::move(deps));
        }
        void At(std::uint64_t ms)
        {
            now = ms;
            worker->Step();
        }
        const logs::Reading* Find(const std::vector<logs::Reading>& readings, const std::string& name) const
        {
            for (const auto& reading : readings)
                if (reading.path == "Product logs/" + name)
                    return &reading;
            return nullptr;
        }
        ~WorkerWorld()
        {
            worker.reset();
            std::error_code ec;
            fs::remove_all(dir, ec);
        }
    };

    std::string StatusOfOnePass()
    {
        WorkerWorld world("status");
        world.At(0);
        return world.worker->last_status();
    }

    void DeliveryJsonIsWhatTheLibraryReads()
    {
        const std::string status = StatusOfOnePass();
        Check(!status.empty(), "a pass gave a status");
        logs::Delivery delivery;
        delivery.wanted = "rules-8";
        delivery.handed_over = logs::HandedOver{ "rules-7", 5 };
        delivery.problem = "the server answered 403";
        const std::string text = logs::DeliveryJson(delivery);
        CheckEq(text, std::string(R"({"handedOver":{"atMonoNs":5,"version":"rules-7"},"problem":"the server answered 403","wanted":"rules-8"})"),
                "camelCase, as the header says");
        std::string error;
        auto readings_json = logs::ReadingsJson(status, nullptr, &text, error);
        Check(readings_json.has_value(), "the library takes it: ", error);
        std::vector<logs::Reading> readings;
        Check(logs::ParseReadings(readings_json.value_or("[]"), readings, error), "readings: ", error);
        const logs::Reading* configuration = nullptr;
        for (const auto& reading : readings)
            if (reading.path == "Product logs/Configuration")
                configuration = &reading;
        Check(configuration && configuration->error &&
                  configuration->string_value == "rules-8 not fully applied: the server answered 403; nothing is in effect",
              "the Configuration sensor names the wanted version and why");
        const std::string empty = logs::DeliveryJson(logs::Delivery{});
        CheckEq(empty, std::string("{}"), "nothing fetched yet");
        Check(logs::ReadingsJson(status, nullptr, &empty, error).has_value(), "is read too");
        const std::string wrong = R"({"handed_over":{"version":"x"}})";
        Check(!logs::ReadingsJson(status, nullptr, &wrong, error) && error.find("unknown field") != std::string::npos,
              "a key the library does not know is refused (so the names above are checked): ", error);
    }

    void SensorTableIsTheGolden()
    {
        std::string error;
        const auto table_json = logs::SensorTableJson(error);
        Check(table_json.has_value(), "the library renders the table: ", error);
        CheckEq(json::parse(table_json.value_or("{}")), json::parse(Golden("sensors.json")),
                "the table the agent registers from is tests/contracts/product-logs/sensors.json");
        logs::SensorTable table;
        Check(logs::ParseSensorTable(table_json.value_or("{}"), table, error), "parsed: ", error);
        CheckEq(table.root, std::string("Product logs"), "root");
        CheckEq(table.period_secs, 60, "posted every minute");
        CheckEq(table.stale_secs, 90, "stale after 90 s");
        std::vector<std::string> paths;
        for (const auto& sensor : table.sensors)
        {
            paths.push_back(sensor.path);
            CheckEq(sensor.path, table.root + "/" + sensor.name, "a path is root/name");
        }
        const std::vector<std::string> expected = { "Product logs/Vector running", "Product logs/Undelivered bytes",
                                                    "Product logs/Oldest undelivered", "Product logs/Errors",
                                                    "Product logs/Discarded events", "Product logs/Undelivered files deleted",
                                                    "Product logs/Not read", "Product logs/Configuration",
                                                    "Product logs/Other products" };
        Check(paths == expected, "the nine sensors, in order");
        bool is_source = false;
        Check(table.SpecFor("Product logs/Sources/app", is_source) == &table.source && is_source, "a source's path");
        Check(table.SpecFor("Product logs/Sources/a/b", is_source) == nullptr, "not a nested one");
        Check(table.SpecFor("Product logs/Other", is_source) == nullptr, "nor anything else");
        const auto* oldest = table.SpecFor("Product logs/Oldest undelivered", is_source);
        Check(oldest && oldest->alert && oldest->alert->target == "3600" && oldest->unit == 1011, "the alert above 3600 s");
        const auto* running = table.SpecFor("Product logs/Vector running", is_source);
        Check(running && running->ttl_secs == 300 && running->aggregate_data, "Vector running: TTL 5 min, aggregated");
        const auto* expired = table.SpecFor("Product logs/Undelivered files deleted", is_source);
        Check(expired && expired->alert && expired->alert->target == "0" && expired->alert->icon == "error" &&
                  expired->unit == 1100,
              "Undelivered files deleted: a count, the alert above 0");
        // #2101: what Vector does not read, a count with a warning above 0.
        const auto* not_read = table.SpecFor("Product logs/Not read", is_source);
        Check(not_read && not_read->alert && not_read->alert->target == "0" && not_read->alert->icon == "warning" &&
                  not_read->unit == 1100,
              "Not read: a count, the warning above 0");
        Check(!logs::ParseSensorTable("{\"root\":1}", table, error), "a broken table is refused");
    }

    void SensorsRegisterFromTheTable()
    {
        std::string error;
        logs::SensorTable table;
        logs::ParseSensorTable(logs::SensorTableJson(error).value_or("{}"), table, error);
        table.max_sources = 1;
        hc::CollectorOptions options;
        options.access_key = "k";
        options.server_address = "https://127.0.0.1";
        options.module = "HSM Agent";
        hc::Collector collector(options);
        collector.Start();
        Logged logged;
        auto sink = logs::MakeCollectorSink(collector.handle(), table, logged.Fn());
        std::vector<logs::Reading> readings(6);
        readings[0].path = "Product logs/Vector running";
        readings[0].type = logs::Reading::Type::Bool;
        readings[0].bool_value = true;
        readings[1].path = "Product logs/Oldest undelivered";
        readings[1].type = logs::Reading::Type::Int;
        readings[1].int_value = 12;
        readings[2].path = "Product logs/Sources/app";
        readings[2].type = logs::Reading::Type::String;
        readings[2].string_value = "line too long";
        readings[2].error = true;
        readings[2].comment = "C:\\ProgramData\\HSM\\logs\\app\\a.log";
        readings[3].path = "Product logs/Sources/second";
        readings[3].type = logs::Reading::Type::String;
        readings[3].string_value = "ok";
        readings[4].path = "Product logs/Unknown";
        readings[4].type = logs::Reading::Type::Int;
        readings[5].path = "Product logs/Undelivered files deleted";
        readings[5].type = logs::Reading::Type::Int;
        readings[5].int_value = 1;
        readings[5].error = true;
        readings[5].comment = "deleted undelivered C:\\ProgramData\\HSM\\logs\\app\\old.log";
        const std::string failed = sink->Post(readings).Text();
        Check(failed.find("Product logs/Unknown: not in the sensor table") != std::string::npos, "an unknown path is refused: " + failed);
        Check(failed.find("Vector running") == std::string::npos && failed.find("Oldest") == std::string::npos &&
                  failed.find("Sources") == std::string::npos,
              "the others post: " + failed);
        CheckEq(logged.Count("the cap; new ones get none"), 1, "a source past the cap gets no sensor, logged once");
        sink->Post(readings);
        CheckEq(logged.Count("the cap; new ones get none"), 1, "and not logged again");

        // Registrations leave through the collector's worker: wait for the four expected.
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (hsm_collector_registration_count(collector.handle()) < 4 && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        std::string registrations;
        for (size_t i = 0; i < hsm_collector_registration_count(collector.handle()); ++i)
        {
            const char* text = nullptr;
            if (hsm_collector_get_registration_json(collector.handle(), i, &text) == HSM_RESULT_OK && text != nullptr)
                registrations += std::string(text) + "\n";
        }
        Check(registrations.find("Product logs/Oldest undelivered") != std::string::npos &&
                  registrations.find("log lines waiting $value s for the log store") != std::string::npos,
              "Oldest undelivered is registered with its alert: " + registrations.substr(0, 2000));
        Check(registrations.find("Product logs/Vector running") != std::string::npos, "Vector running is registered");
        Check(registrations.find("Product logs/Undelivered files deleted") != std::string::npos &&
                  registrations.find("log files deleted without delivery after their retention") != std::string::npos,
              "Undelivered files deleted is registered with its alert");
        Check(registrations.find("Product logs/Sources/app") != std::string::npos, "the first source is registered");
        Check(registrations.find("Product logs/Sources/second") == std::string::npos, "the one past the cap is not");
        sink.reset();
        collector.Stop();
    }

    // A post that fails keeps the counter increments of its interval: the next good post carries them
    // (rule 8). Per reading: the collector posts sensor by sensor, so a counter delivered is not repeated.
    void FailedPostKeepsItsCounterIncrements()
    {
        const json base = json::parse(StatusOfOnePass());
        const auto at = [&base](std::uint64_t errors, std::uint64_t discarded) {
            json status = base;
            status["vector"]["errorsTotal"] = errors;
            status["vector"]["discardedEventsTotal"] = discarded;
            return status.dump();
        };
        const auto value = [](const std::vector<logs::Reading>& readings, const std::string& name) -> long long {
            for (const auto& reading : readings)
                if (reading.path == "Product logs/" + name)
                    return reading.int_value;
            return -1;
        };
        logs::PostBaselines baselines;
        std::vector<logs::Reading> readings;
        std::string error;

        const std::string first = at(10, 4);
        Check(baselines.Readings(first, nullptr, readings, error), "read: ", error);
        CheckEq(value(readings, "Errors"), -1LL, "no counter before a previous status");
        baselines.Posted(first, readings, {});

        const std::string second = at(15, 5);
        Check(baselines.Readings(second, nullptr, readings, error), "read: ", error);
        CheckEq(value(readings, "Errors"), 5LL, "errors of the first interval");
        CheckEq(value(readings, "Discarded events"), 1LL, "discarded of the first interval");
        logs::PostResult failed;
        failed.failed["Product logs/Errors"] = "the queue is full";
        baselines.Posted(second, readings, failed);

        const std::string third = at(17, 8);
        Check(baselines.Readings(third, nullptr, readings, error), "read: ", error);
        CheckEq(value(readings, "Errors"), 7LL, "the failed interval's 5 errors come with the next post's 2");
        CheckEq(value(readings, "Discarded events"), 3LL, "a counter that was posted is not repeated");
        baselines.Posted(third, readings, {});

        const std::string fourth = at(18, 8);
        Check(baselines.Readings(fourth, nullptr, readings, error), "read: ", error);
        CheckEq(value(readings, "Errors"), 1LL, "back to one interval once delivered");
        CheckEq(value(readings, "Discarded events"), 0LL, "and the other one");

        baselines.Reset();
        Check(baselines.Readings(fourth, nullptr, readings, error), "read: ", error);
        CheckEq(value(readings, "Errors"), -1LL, "after a reset the totals start again");
    }

    // A pass's status says what to log: its problems, and each undelivered file it deleted after its
    // retention (the delivery-bound retention, case 3), which the worker logs as an error (rule 8).
    void PassLogNamesEveryUndeliveredFileDeleted()
    {
        json status = json::parse(StatusOfOnePass());
        status["problems"] = json::array({ "deletion skipped: a doubt", "another" });
        status["undeliveredDeleted"] = json::array(
            { "deleted undelivered C:\\ProgramData\\HSM\\logs\\app\\a.log of source 'app' (12 bytes, unchanged for "
              "5270400 s, retention 5184000 s): Vector has no read position for it",
              "deleted undelivered C:\\ProgramData\\HSM\\logs\\app\\b.log of source 'app' (7 bytes, unchanged for "
              "5270400 s, retention 5184000 s): a line at least max_line_bytes long, which Vector discards" });
        const auto said = logs::PassLogOf(status.dump());
        Check(said.has_value(), "a status parses");
        CheckEq(said->problems, std::string("deletion skipped: a doubt; another"), "the problems, joined");
        CheckEq(said->undelivered_deleted.size(), static_cast<size_t>(2), "one line per file");
        Check(said->undelivered_deleted[1].find("b.log") != std::string::npos, "each names its file");
        status.erase("undeliveredDeleted");
        status.erase("problems");
        const auto quiet = logs::PassLogOf(status.dump());
        Check(quiet && quiet->problems.empty() && quiet->undelivered_deleted.empty(), "a pass that deleted none says none");
        Check(!logs::PassLogOf("{").has_value(), "a broken status says nothing");
    }

    // A pass's notes (#2102: the read positions of a source that is gone, removed) are logged one line each.
    void PassLogNamesEveryReadPositionFolderRemoved()
    {
        json status = json::parse(StatusOfOnePass());
        status["notes"] = json::array({ "removed the read positions src-15c4: its source is no longer configured",
                                        "removed the read positions src-a0e4: its source is no longer configured" });
        const auto said = logs::PassLogOf(status.dump());
        Check(said.has_value(), "a status parses");
        CheckEq(said->notes.size(), static_cast<size_t>(2), "one line per folder");
        Check(said->notes[1].find("src-a0e4") != std::string::npos, "each names its folder");
        status.erase("notes");
        const auto quiet = logs::PassLogOf(status.dump());
        Check(quiet && quiet->notes.empty(), "a pass that removed none says none");
    }

    // --- The worker ---------------------------------------------------------------------------------

    void WorkerRunsPassesAndPostsTheSensors()
    {
        WorkerWorld world("run");
        world.script.answers = { Http(200, Golden("host-configuration.windows.json")) };
        world.At(0);
        Check(world.worker->ready(), "opened");
        CheckEq(world.prepared, 1, "HsmVector stopped: the state directory is prepared at the start");
        Check(!world.worker->last_status().empty(), "the first pass ran");
        Check(world.posts.size() == 1, "the first post at once");

        world.worker->OnDirective(logs::kDirective, GoldenVersion());
        world.worker->OnDirective("update-available", "9.9.9");
        world.At(1000);
        CheckEq(world.script.calls, 0, "within the debounce");
        world.At(2000);
        CheckEq(world.script.calls, 1, "fetched after 2 s");
        const std::string status = world.worker->last_status();
        const json parsed = json::parse(status);
        CheckEq(parsed.value("wallMs", 0LL), 1700000002000LL, "a pass ran on the new handover at once, with the agent's wall clock");
        Check(parsed.contains("configuration") && parsed["configuration"].value("version", "") == GoldenVersion(),
              "it took the handed-over version: " + status.substr(0, 400));

        world.At(32000);
        CheckEq(json::parse(world.worker->last_status()).value("wallMs", 0LL), 1700000032000LL, "and again 30 s after that pass");
        world.At(60000);
        Check(world.posts.size() == 2, "posted again after a minute");
        const auto& last = world.posts.back();
        const auto* running = world.Find(last, "Vector running");
        Check(running && running->type == logs::Reading::Type::Bool, "Vector running is posted");
        const auto* configuration = world.Find(last, "Configuration");
        Check(configuration && configuration->string_value.rfind(GoldenVersion(), 0) == 0,
              "Configuration names the version first: " + (configuration ? configuration->string_value : std::string("none")));
        Check(world.Find(last, "Errors") != nullptr, "the second post has the counters");

        // Passes stop giving a status (the handle closed under it): after 90 s nothing is posted.
        world.worker->Stop();
        CheckEq(world.worker->ready(), false, "stopped: the handle is closed");
    }

    // The clock runs on during a pass, and the post comes in the same step: it goes out, says nothing of an
    // old pass, and no count made since the last post is lost.
    void WorkerPostsAfterAPassThatTookTime()
    {
        WorkerWorld world("slow-pass");
        const fs::path metrics = world.dir / "state" / "metrics";
        fs::create_directories(metrics);
        // Vector's own count of its errors, as it writes it each second.
        const auto vector_counts = [&metrics](int errors) {
            SYSTEMTIME at{};
            GetSystemTime(&at);
            char stamp[32];
            std::snprintf(stamp, sizeof(stamp), "%04d-%02d-%02dT%02d:%02d:%02dZ", at.wYear, at.wMonth, at.wDay, at.wHour,
                          at.wMinute, at.wSecond);
            std::ofstream(metrics / "metrics-2026121100.json", std::ios::app | std::ios::binary)
                << R"({"name":"component_errors_total","namespace":"vector","tags":{},"timestamp":")" << stamp
                << R"(","kind":"absolute","counter":{"value":)" << errors << "}}\n";
        };
        const auto errors_posted = [&world](std::size_t post) -> long long {
            const auto* errors = post < world.posts.size() ? world.Find(world.posts[post], "Errors") : nullptr;
            return errors ? errors->int_value : -1;
        };
        vector_counts(1);
        world.At(0);
        CheckEq(world.posts.size(), std::size_t{ 1 }, "the first post");

        // One tick of GetTickCount64.
        world.vector.on_query = [&world] { world.now += 16; };
        vector_counts(6);
        world.At(60000);
        Check(world.now > 60000, "setup: the pass took time");
        CheckEq(world.posts.size(), std::size_t{ 2 }, "posted in the step of a pass that took 16 ms");
        CheckEq(errors_posted(1), 5LL, "the errors since the first post");

        world.vector.on_query = {};
        vector_counts(8);
        world.At(120000);
        CheckEq(world.posts.size(), std::size_t{ 3 }, "and a minute after that step began");
        CheckEq(errors_posted(2), 2LL, "the errors since the second post");
        for (const auto& [level, line] : world.logged.lines)
            Check(level != hc::LogLevel::Error, "no error is logged: ", line);
    }

    void WorkerPreparesOnlyWhileVectorIsStopped()
    {
        {
            WorkerWorld world("prepare-running");
            world.vector.running = true;
            world.At(0);
            CheckEq(world.prepared, 0, "HsmVector runs: no walk of its state directory");
            Check(world.worker->ready(), "the passes run on what the install prepared");
            Check(world.logged.Count("HsmVector runs") == 1, "and the log says why");
        }
        {
            WorkerWorld world("prepare-refused");
            world.prepare_ok = false;
            world.script.answers = { Http(200, Golden("host-configuration.windows.json")) };
            world.worker->OnDirective(logs::kDirective, GoldenVersion());
            world.At(0);
            world.At(5000);
            Check(!world.worker->ready(), "a state directory that must not be used stops everything");
            CheckEq(world.script.calls, 0, "nothing fetched into it");
            Check(!fs::exists(world.dir / "state" / "handover" / "host-configuration.json"), "nothing handed over");
            CheckEq(world.logged.Count("the state directory must not be used"), 1, "logged once");
            world.prepare_ok = true;
            world.At(30000);
            Check(world.worker->ready(), "tried again after 30 s");
            CheckEq(world.logged.Count("prepare works again"), 1, "and the recovery logged");
        }
    }

    void DisabledRunsNothing()
    {
        // productLogs.enabled false: no worker, so nothing fetches, prepares, starts Vector or posts.
        // MakeAgentProductLogs returns before it touches the collector, the SCM or the disk.
        Logged logged;
        Check(logs::MakeAgentProductLogs(false, nullptr, fs::path(L"C:\\nowhere\\hsm-agent.exe"), logged.Fn()) == nullptr,
              "disabled: no worker");
        Check(logged.lines.empty(), "and nothing logged");
        // The directive is only recorded, never acted on, by a worker that is not started.
        WorkerWorld world("not-started");
        world.script.answers = { Http(200, Golden("host-configuration.windows.json")) };
        world.worker->OnDirective(logs::kDirective, GoldenVersion());
        world.worker->Stop();
        CheckEq(world.script.calls, 0, "no fetch");
        CheckEq(world.prepared, 0, "no preparation");
        Check(world.vector.calls.empty(), "no SCM call");
        Check(world.posts.empty(), "no post");
    }

    void LibraryErrorIsReportedNotThrown()
    {
        // An 8.3 name the library refuses at open: reported once per reason, retried, never thrown.
        WorkerWorld world("ffi-error", R"({"programData": "C:\\PROGRA~3", "stateDir": "C:\\x", "vectorBin": "C:\\v.exe"})");
        world.worker->OnDirective(logs::kDirective, "v1");
        try
        {
            world.At(0);
            world.At(30000);
        }
        catch (...)
        {
            Check(false, "an error of the library crossed into the agent");
        }
        Check(!world.worker->ready(), "not opened");
        CheckEq(world.logged.Count("product logs: cannot open: "), 1, "reported once");
        Check(world.logged.Count("PROGRA~3") == 1, "with the library's reason");
        for (const auto& [level, line] : world.logged.lines)
            if (line.find("cannot open") != std::string::npos)
                Check(level == hc::LogLevel::Error, "at Error level (the Event Log)");
        CheckEq(world.script.calls, 0, "nothing fetched without a handle");

        std::string error;
        Check(!logs::ReadingsJson("{", nullptr, nullptr, error) && !error.empty(), "a broken status is an error: ", error);
        Check(!logs::HostConfigurationVersion(std::string("{\"version\":\"1\"}\0x", 18), error) &&
                  error.find("NUL") != std::string::npos,
              "a NUL in an answer is refused before the library sees it");
        std::vector<logs::Reading> readings;
        Check(!logs::ParseReadings("[{\"path\":\"p\",\"type\":\"double\",\"value\":1,\"status\":\"ok\"}]", readings, error),
              "an unknown reading type is refused");
    }

    // A SID of this process's token (its user, or the owner it gives new objects), as bytes.
    std::vector<BYTE> TokenSid(TOKEN_INFORMATION_CLASS what)
    {
        HANDLE token = nullptr;
        std::vector<BYTE> sid;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return sid;
        DWORD size = 0;
        GetTokenInformation(token, what, nullptr, 0, &size);
        std::vector<BYTE> buffer(size);
        if (GetTokenInformation(token, what, buffer.data(), size, &size))
        {
            const PSID found = reinterpret_cast<TOKEN_OWNER*>(buffer.data())->Owner;
            sid.resize(GetLengthSid(found));
            CopySid(static_cast<DWORD>(sid.size()), sid.data(), found);
        }
        CloseHandle(token);
        return sid;
    }

    // `hsm-agent --allow-logs-folder` (#2118 part 7) as a whole, unelevated: this account stands in for
    // Administrators (it owns the scratch folders and the policy file), a made-up service SID for HsmVector.
    // The policy is edited by the real library; Vector's ACE lands on the folder; again, nothing changes;
    // a relative or missing folder changes nothing.
    void AllowLogsFolderEditsThePolicyAndGrantsVector()
    {
        const fs::path base = Scratch("allow");
        const fs::path program_data = base / "ProgramData";
        const fs::path policy = program_data / "HSM" / "logs-policy.json";
        fs::create_directories(policy.parent_path());
        WriteFile(policy, "{\n  \"sinkHosts\": [\"logs.example.com\"],\n  \"eventLogChannels\": [\"Application\"]\n}\n");
        const fs::path folder = base / "Apps" / "Billing" / "logs";
        fs::create_directories(folder);
        WriteFile(folder / "app.log", "a line\n");

        std::vector<BYTE> owner = TokenSid(TokenOwner);
        BYTE system[SECURITY_MAX_SID_SIZE]{};
        DWORD size = sizeof(system);
        CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &size);
        const std::string vector_text = "S-1-5-80-718432771-3830210171-1472546434-2503050517-3538208896"; // HsmVectorSmoke
        PSID vector = nullptr;
        Check(!owner.empty() && ConvertStringSidToSidA(vector_text.c_str(), &vector), "setup: the SIDs");
        hsm::agent::vector::AllowLogsFolderOptions options;
        options.program_data = program_data;
        options.stop_at = base;
        options.how.owner_sid = owner.data();
        options.how.granted_sids = { system, owner.data() };
        options.how.vector_sid = vector;

        std::vector<std::string> out;
        std::string error;
        const bool ok = hsm::agent::vector::AllowLogsFolder(folder.wstring(), options, out, error);
        Check(ok, "allowed: ", error);
        const json written = json::parse(ReadFile(policy), nullptr, false);
        Check(written.is_object() && written["readRoots"] == json::array({ (program_data / "HSM" / "logs").u8string(), folder.u8string() }),
              "readRoots: ", ReadFile(policy));
        Check(written["sinkHosts"] == json::array({ "logs.example.com" }) && written["eventLogChannels"] == json::array({ "Application" }),
              "the other keys kept: ", ReadFile(policy));
        Check(!out.empty() && out.back().find("added '" + folder.u8string() + "'") != std::string::npos, "says so: ",
              out.empty() ? std::string() : out.back());
        PSECURITY_DESCRIPTOR sd = nullptr;
        LPSTR text = nullptr;
        std::string folder_sddl;
        if (GetNamedSecurityInfoW(folder.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, nullptr, nullptr,
                                  &sd) == ERROR_SUCCESS &&
            ConvertSecurityDescriptorToStringSecurityDescriptorA(sd, SDDL_REVISION_1, DACL_SECURITY_INFORMATION, &text, nullptr))
        {
            folder_sddl = text;
            LocalFree(text);
        }
        if (sd != nullptr)
            LocalFree(sd);
        Check(folder_sddl.find("(A;OICI;0x1200a9;;;" + vector_text + ")") != std::string::npos, "Vector reads the folder: ",
              folder_sddl);

        const std::string before = ReadFile(policy);
        out.clear();
        Check(hsm::agent::vector::AllowLogsFolder((folder / "api").wstring(), options, out, error), "a folder below it: ", error);
        Check(!out.empty() && out[0].find("already allowed") != std::string::npos && ReadFile(policy) == before,
              "already allowed, nothing written");
        for (const auto& [typed, why] : { std::pair<std::wstring, std::string>{ L"logs", "not an absolute folder" },
                                          { (base / "Apps" / "Missing").wstring(), "does not exist" },
                                          { (program_data / "HSM Agent").wstring(), "agent's own folder" } })
        {
            error.clear();
            Check(!hsm::agent::vector::AllowLogsFolder(typed, options, out, error) && error.find(why) != std::string::npos,
                  why + ": ", error);
            Check(ReadFile(policy) == before, why + ": the policy is unchanged");
        }
        LocalFree(vector);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // --- The keys of other products (#2118 part 6a) ---------------------------------------------------------

    constexpr const char* kKeyA = "0f8fad5b-d9cb-469f-a165-70867728950e";
    constexpr const char* kKeyB = "7c9e6679-7425-40de-944b-e07fc1f90ae7";
    constexpr const char* kOwnKey = "1b4e28ba-2fa1-11d2-883f-0016d3cca427";

    // No message names a key, nor its first 8 characters.
    void CheckNoKey(const std::string& text, const std::string& what)
    {
        for (const char* key : { kKeyA, kKeyB, kOwnKey })
            Check(text.find(std::string(key).substr(0, 8)) == std::string::npos, what + " names no key: ", text);
    }

    void ProductKeysAreParsedReportedAndAddedWithoutAKey()
    {
        const std::string file = std::string("# keys\n") + kKeyA + "\nnot a key\n" + kOwnKey + "\n" + kKeyB + "\n";
        std::vector<logs::KeyLine> keys;
        std::string error;
        Check(logs::ParseProductKeys(file, kOwnKey, keys, error), "parsed: ", error);
        CheckEq(keys.size(), std::size_t{ 2 }, "two keys to check");
        if (keys.size() == 2)
        {
            CheckEq(keys[0].line, 2, "the first on line 2");
            CheckEq(keys[1].line, 5, "the second on line 5");
        }

        const auto report = logs::ReportProductKeys(
            "C:\\ProgramData\\HSM Agent\\product-keys.txt", file, kOwnKey, "",
            { { 2, Http(200, "{\"product\":\"Billing\",\"canSendLogs\":true}") },
              { 5, Http(403, std::string("\"AccessKey ") + kKeyB + " is blocked.\"") } },
            error);
        Check(report.has_value(), "reported: ", error);
        if (report)
        {
            Check(report->value.rfind("serves also: Billing; ", 0) == 0, "the product it serves: ", report->value);
            Check(report->value.find("line 3: not an access key") != std::string::npos, "the line that is no key: ", report->value);
            Check(report->value.find("line 4: this agent's own access key") != std::string::npos, "its own key: ", report->value);
            Check(report->value.find("line 5: the server refuses this key: AccessKey <key> is blocked.") != std::string::npos,
                  "the refused key, redacted: ", report->value);
            Check(report->error, "an Error status");
            CheckNoKey(report->value, "the report");
        }
        {
            logs::Answer none;
            none.error = std::string("cannot connect, key ") + kKeyA;
            const auto r = logs::ReportProductKeys("f", std::string(kKeyA) + "\n", "", "", { { 1, none } }, error);
            Check(r && r->retry_soon && r->value.find("not checked") != std::string::npos, "no answer is tried again soon");
            if (r)
                CheckNoKey(r->value, "no answer");
        }

        logs::AddedKey added;
        Check(logs::AddProductKey(file, "7C9E6679-7425-40DE-944B-E07FC1F90AE7", kOwnKey, added, error) && !added.added &&
                  added.line == 5,
              "a key in the file, in another case, is there already: ", error);
        Check(!logs::AddProductKey(file, kOwnKey, kOwnKey, added, error) && error.find("own access key") != std::string::npos,
              "the agent's own key is refused");
        CheckNoKey(error, "the refusal");
        Check(!logs::AddProductKey(file, std::string(kKeyA) + "x", kOwnKey, added, error), "not a key is refused");
        CheckNoKey(error, "the refusal of a malformed key");
    }

    // The real check: a collector of its own with the other product's key, never started, one GET.
    void ProductKeyCheckThroughACollectorAgainstAFakeServer()
    {
        hsm::test::HttpCaptureServer server(200, {}, {}, "{\"product\":\"Billing\",\"canSendLogs\":false}");
        hc::CollectorOptions options;
        options.access_key = kOwnKey;
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.allow_plaintext_transport = true;
        options.extra_request_headers.push_back({ "X-Agent-Version", "0.9.12" });
        const logs::KeyGetFn get = logs::MakeCollectorKeyCheck(options, {});
        const logs::Answer answer = get(kKeyA);
        Check(answer.ok && answer.status == 200 && answer.body.find("Billing") != std::string::npos, "the answer: ", answer.error);
        const auto& request = server.Request();
        CheckEq(request.method + " " + request.path, std::string("GET /api/agent/key"), "the key check");
        const std::string headers = "\r\n" + request.headers + "\r\n";
        Check(headers.find(std::string("\r\nKey: ") + kKeyA + "\r\n") != std::string::npos, "the other product's key travels");
        Check(headers.find(kOwnKey) == std::string::npos, "the agent's own key does not");
        Check(headers.find("X-Agent-Version") == std::string::npos, "nor the agent's headers");
    }

    // The worker's part: when it looks, when it checks, what it posts.
    void ProductKeysAreCheckedAtStartHourlyAndOnChange()
    {
        const fs::path dir = Scratch("product-keys");
        const fs::path file = dir / "product-keys.txt";
        std::vector<std::string> asked;
        Logged logged;
        logs::ProductKeys keys(file, kOwnKey, [&asked](const std::string& key) {
            asked.push_back(key);
            return key == kKeyA ? Http(200, "{\"product\":\"Billing\",\"canSendLogs\":true}") : Http(401, "");
        }, logged.Fn());

        Check(!keys.Step(0), "no file: no value");
        WriteFile(file, std::string(kKeyA) + "\n");
        Check(!keys.Step(30000), "the file is looked at once a minute");
        Check(!keys.Step(60000), "a key is checked in a step of its own");
        const auto first = keys.Step(61000);
        Check(first && first->path == logs::kOtherProductsPath && first->string_value == "serves also: Billing" && !first->error,
              "serves also: Billing");
        CheckEq(asked.size(), std::size_t{ 1 }, "one check");
        Check(!keys.Step(121000), "nothing changed: no check");
        CheckEq(asked.size(), std::size_t{ 1 }, "still one");

        WriteFile(file, std::string(kKeyA) + "\n" + kKeyB + "\n");
        keys.Step(181000);
        keys.Step(182000);
        const auto changed = keys.Step(183000);
        Check(changed && changed->string_value == std::string("serves also: Billing; a key in ") + file.u8string() +
                             " line 2: the server does not know this key" && changed->error,
              "the change is checked: ", changed ? changed->string_value : std::string("no value"));
        CheckEq(asked.size(), std::size_t{ 3 }, "both keys checked");

        // An hour later the keys are checked again.
        keys.Step(183000 + logs::kProductKeysCheckMs);
        keys.Step(184000 + logs::kProductKeysCheckMs);
        Check(keys.Step(185000 + logs::kProductKeysCheckMs).has_value(), "checked again after an hour");
        CheckEq(asked.size(), std::size_t{ 5 }, "both again");

        fs::remove(file);
        const auto gone = keys.Step(185000 + 2 * logs::kProductKeysCheckMs);
        Check(gone && gone->string_value == "serves no other product" && !gone->error, "the file gone says so");
        for (const auto& line : logged.lines)
            CheckNoKey(line.second, "the log");
        std::error_code ec;
        fs::remove_all(dir, ec);
    }

    void AddProductKeyWritesTheFileThroughATemporaryOne()
    {
        const fs::path dir = Scratch("add-product-key");
        const fs::path file = dir / "product-keys.txt";
        std::vector<std::string> out;
        std::string error;
        Check(logs::AddProductKeyToFile(file, kKeyA, kOwnKey, out, error), "added to no file: ", error);
        CheckEq(ReadFile(file), std::string(kKeyA) + "\n", "the file holds the key");
        Check(logs::AddProductKeyToFile(file, kKeyB, kOwnKey, out, error), "a second: ", error);
        CheckEq(ReadFile(file), std::string(kKeyA) + "\n" + kKeyB + "\n", "on a line of its own");
        Check(logs::AddProductKeyToFile(file, kKeyA, kOwnKey, out, error) && out.back().find("already on line 1") != std::string::npos,
              "a key there already changes nothing");
        Check(!fs::exists(fs::path(file).concat(L".add-product-key.tmp")), "no temp file left");
        Check(!logs::AddProductKeyToFile(file, kOwnKey, kOwnKey, out, error), "the agent's own key is refused");
        CheckEq(ReadFile(file), std::string(kKeyA) + "\n" + kKeyB + "\n", "and nothing changed");
        Check(!logs::AddProductKeyToFile(dir, kKeyA, kOwnKey, out, error) && error.find("not a plain file") != std::string::npos,
              "a folder is refused: ", error);
        for (const auto& line : out)
            CheckNoKey(line, "the output");
        CheckNoKey(error, "the error");
        std::error_code ec;
        fs::remove_all(dir, ec);
    }

    void WorkerPostsOtherProducts()
    {
        WorkerWorld world("other-products");
        logs::Reading reading;
        reading.path = logs::kOtherProductsPath;
        reading.type = logs::Reading::Type::String;
        reading.string_value = "serves also: Billing";
        world.other_products = reading;
        world.At(0);
        bool posted = false;
        for (const auto& post : world.posts)
            if (const auto* r = world.Find(post, "Other products"))
                posted = r->string_value == "serves also: Billing";
        Check(posted, "the worker posts Other products");
    }

    // A loopback server for many requests: answers each by its path and its Key header, and records them.
    class StubServer
    {
    public:
        struct Seen
        {
            std::string path;
            std::string key;
            std::string head;
        };
        using Handler = std::function<std::pair<int, std::string>(const std::string& path, const std::string& key)>;

        explicit StubServer(Handler handler) : handler_(std::move(handler))
        {
            WSADATA wsa;
            WSAStartup(MAKEWORD(2, 2), &wsa);
            listen_ = socket(AF_INET, SOCK_STREAM, 0);
            sockaddr_in addr{};
            addr.sin_family = AF_INET;
            addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            bind(listen_, reinterpret_cast<sockaddr*>(&addr), sizeof(addr));
            listen(listen_, 8);
            sockaddr_in bound{};
            int len = sizeof(bound);
            getsockname(listen_, reinterpret_cast<sockaddr*>(&bound), &len);
            port_ = ntohs(bound.sin_port);
            thread_ = std::thread([this] { Serve(); });
        }
        ~StubServer()
        {
            stop_.store(true);
            closesocket(listen_);
            thread_.join();
            WSACleanup();
        }
        int Port() const { return port_; }
        void Set(Handler handler)
        {
            std::lock_guard<std::mutex> lock(mutex_);
            handler_ = std::move(handler);
        }
        std::vector<Seen> Requests()
        {
            std::lock_guard<std::mutex> lock(mutex_);
            return seen_;
        }

    private:
        void Serve()
        {
            while (!stop_.load())
            {
                fd_set readable;
                FD_ZERO(&readable);
                FD_SET(listen_, &readable);
                timeval tv{ 0, 100000 };
                if (select(0, &readable, nullptr, nullptr, &tv) <= 0)
                    continue;
                SOCKET connection = accept(listen_, nullptr, nullptr);
                if (connection == INVALID_SOCKET)
                    continue;
                std::string raw;
                char buffer[4096];
                while (raw.find("\r\n\r\n") == std::string::npos)
                {
                    const int n = recv(connection, buffer, sizeof(buffer), 0);
                    if (n <= 0)
                        break;
                    raw.append(buffer, static_cast<std::size_t>(n));
                }
                Seen seen;
                seen.head = raw.substr(0, raw.find("\r\n\r\n"));
                const auto first_space = seen.head.find(' ');
                const auto second_space = seen.head.find(' ', first_space + 1);
                if (first_space != std::string::npos && second_space != std::string::npos)
                    seen.path = seen.head.substr(first_space + 1, second_space - first_space - 1);
                const auto key_at = seen.head.find("\r\nKey: ");
                if (key_at != std::string::npos)
                {
                    const auto from = key_at + 7;
                    seen.key = seen.head.substr(from, seen.head.find("\r\n", from) - from);
                }
                std::pair<int, std::string> answer;
                {
                    std::lock_guard<std::mutex> lock(mutex_);
                    answer = handler_(seen.path, seen.key);
                    seen_.push_back(seen);
                }
                const std::string reply = "HTTP/1.1 " + std::to_string(answer.first) + " X\r\nContent-Type: application/json\r\n" +
                                          "Content-Length: " + std::to_string(answer.second.size()) +
                                          "\r\nConnection: close\r\n\r\n" + answer.second;
                send(connection, reply.data(), static_cast<int>(reply.size()), 0);
                shutdown(connection, SD_BOTH);
                closesocket(connection);
            }
        }

        Handler handler_;
        SOCKET listen_ = INVALID_SOCKET;
        int port_ = 0;
        std::atomic<bool> stop_{ false };
        std::mutex mutex_;
        std::vector<Seen> seen_;
        std::thread thread_;
    };

    // Another product's configuration, tagged, reading a folder of its own under `logs`.
    std::string TaggedConfiguration(const std::string& tag, const std::string& version, const fs::path& logs)
    {
        return json{ { "version", version },
                     { "files",
                       json::array({ { { "name", tag + "-source-app.json" },
                                       { "version", "r1" },
                                       { "spec",
                                         { { "sources",
                                             { { tag + "-src-app",
                                                 { { "type", "file" },
                                                   { "root", (logs / tag).u8string() },
                                                   { "include", json::array({ "*.log" }) },
                                                   { "maxLineBytes", 4096 },
                                                   { "retentionSecs", 86400 },
                                                   { "logFilesOnly", true } } } } } } } } }) },
                     { "secrets", { { tag + ".short_user", "not-a-real-login" } } },
                     { "knownSources", json::array({ tag + "-src-app" }) } }
            .dump();
    }

    // #2118 part 6c-2: two keys, two products, each configuration fetched with its own key (never the agent's),
    // both handed over beside the own handover and taken by the pass; a product whose key the server then refuses
    // goes alone, the other stays; with no keys left the handover goes. The rounds run here on the test's thread
    // (`Round`), the agent's on a thread of their own. Without vector.exe and an elevated state directory the
    // pass cannot apply them here: applying them with the real Vector (refused alone, removed) is
    // tests/windows_vector.rs (`vector_for_windows_runs_other_products_beside_the_own_one`).
    void OtherProductsAreFetchedWithTheirOwnKeysAndHandedToThePass()
    {
        bool refuse_gateway = false;
        const auto handler = [&refuse_gateway](const std::string& path, const std::string& key) -> std::pair<int, std::string> {
            if (key != kKeyA && key != kKeyB)
                return { 401, "\"AccessKey is unknown.\"" };
            const bool billing = key == kKeyA;
            if (path == logs::kProductKeysPath)
                return { 200, json{ { "product", billing ? "Billing" : "Gateway" }, { "canSendLogs", true } }.dump() };
            if (path == logs::kAdditionalPath)
            {
                if (!billing && refuse_gateway)
                    return { 403, std::string("\"AccessKey ") + kKeyB + " is blocked.\"" };
                return { 200, TaggedConfiguration(billing ? "p0000000a" : "p0000000b", billing ? "va1" : "vb1",
                                                  fs::path("C:\\ProgramData\\HSM\\logs")) };
            }
            return { 404, "" };
        };
        StubServer server(handler);
        hc::CollectorOptions options;
        options.access_key = kOwnKey;
        options.server_address = "http://127.0.0.1";
        options.port = server.Port();
        options.allow_plaintext_transport = true;
        options.extra_request_headers.push_back({ "X-Agent-Version", "0.9.14" });

        std::shared_ptr<logs::OtherProducts> others;
        fs::path keys_file;
        WorkerWorld world("other-products-shipped", {}, [&](const fs::path& dir, const logs::LogFn& log) {
            keys_file = dir / "product-keys.txt";
            others = std::make_shared<logs::OtherProducts>(keys_file, dir / "state" / "handover", kOwnKey,
                                                           logs::MakeCollectorKeyCheck(options, {}),
                                                           logs::MakeCollectorConfigurationFetch(options), log);
            return others;
        });
        const fs::path handover = world.dir / "state" / "handover" / "additional-configurations.json";
        WriteFile(keys_file, std::string(kKeyA) + "\n" + kKeyB + "\n");
        const auto other_products = [&world]() -> std::string {
            for (auto it = world.posts.rbegin(); it != world.posts.rend(); ++it)
                if (const auto* r = world.Find(*it, "Other products"))
                    return r->string_value;
            return "";
        };
        const auto additional = [&world]() {
            const json status = json::parse(world.worker->last_status());
            return status.contains("additional") ? status.at("additional") : json::object();
        };

        world.At(0);
        Check(!others->Round(), "no round before the keys are checked");
        world.At(1000);
        world.At(2000);
        CheckEq(other_products(), std::string("serves also: Billing, Gateway"), "the keys' report first");
        Check(others->Round(), "a round right after the check");
        Check(fs::exists(handover), "handed over beside the own handover");
        const std::string text = ReadFile(handover);
        Check(text.find("p0000000a") != std::string::npos && text.find("p0000000b") != std::string::npos, "both products: ", text);
        CheckNoKey(text, "the handover");
        world.At(3000);
        CheckEq(json::parse(world.worker->last_status()).value("wallMs", 0LL), 1700000003000LL,
                "a pass ran at once on the new handover");
        json taken = additional();
        Check(taken.contains("p0000000a") && taken["p0000000a"].value("version", "") == "va1", "the pass read Billing: ", taken.dump());
        Check(taken.contains("p0000000b") && taken["p0000000b"].value("version", "") == "vb1", "and Gateway: ", taken.dump());
        world.At(4000);
        const std::string value = other_products();
        Check(value.rfind("serves also: Billing, Gateway; Billing: ", 0) == 0 && value.find("; Gateway: ") != std::string::npos,
              "each product's state follows: ", value);

        int key_checks = 0;
        int fetches = 0;
        for (const auto& request : server.Requests())
        {
            Check(request.head.find(kOwnKey) == std::string::npos, "the agent's own key is never sent: ", request.path);
            Check(request.key == kKeyA || request.key == kKeyB, "each request carries the product's key: ", request.path);
            Check(request.head.find("X-Agent-Version") == std::string::npos, "and none of the agent's headers");
            key_checks += request.path == logs::kProductKeysPath ? 1 : 0;
            fetches += request.path == logs::kAdditionalPath ? 1 : 0;
        }
        CheckEq(key_checks, 2, "two key checks");
        CheckEq(fetches, 2, "two configurations fetched, each with its own key");

        // Gateway's key is refused for its configuration: Gateway goes, Billing stays.
        refuse_gateway = true;
        WriteFile(keys_file, std::string("# billing and gateway\n") + kKeyA + "\n" + kKeyB + "\n");
        world.At(63000);
        world.At(64000);
        world.At(65000);
        Check(others->Round(), "a round after the check");
        const std::string after = ReadFile(handover);
        Check(after.find("p0000000a") != std::string::npos && after.find("p0000000b") == std::string::npos,
              "Gateway is no longer handed over, Billing is: ", after);
        world.At(66000);
        taken = additional();
        Check(taken.contains("p0000000a") && !taken.contains("p0000000b"), "the pass keeps Billing alone: ", taken.dump());
        world.At(67000);
        const std::string refused = other_products();
        Check(refused.find("Gateway: the server refuses the key (403): AccessKey <key> is blocked.; not shipped") != std::string::npos,
              "the refusal is reported without the key: ", refused);
        CheckNoKey(refused, "the report");

        // No keys left: every other product goes.
        fs::remove(keys_file);
        world.At(127000);
        Check(others->Round(), "a round after the file went");
        Check(!fs::exists(handover), "the handover goes");
        world.At(128000);
        CheckEq(additional().size(), std::size_t{ 0 }, "the pass ships no other product");
        CheckEq(other_products(), std::string("serves no other product"), "and the sensor says so");
        for (const auto& line : world.logged.lines)
            CheckNoKey(line.second, "the log");
        world.worker->Stop();
    }

    // The worker drives the other products: started and stopped with it, and a pass at once after a handover.
    void OtherProductsWorkerRunsAPassWhenTheyAreHandedOver()
    {
        {
            WorkerWorld world("other-products-pass");
            world.At(0);
            CheckEq(json::parse(world.worker->last_status()).value("wallMs", 0LL), 1700000000000LL, "the first pass");
            world.At(5000);
            CheckEq(json::parse(world.worker->last_status()).value("wallMs", 0LL), 1700000000000LL, "none within 30 s");
            world.fake_others->handed = true;
            world.At(6000);
            CheckEq(json::parse(world.worker->last_status()).value("wallMs", 0LL), 1700000006000LL,
                    "a pass at once after the other products were handed over");
            world.worker->Start();
            world.worker->Stop();
            CheckEq(world.fake_others->starts, 1, "started with the worker");
            Check(world.fake_others->stops >= 1, "stopped with it");
        }
        {
            // The real thread: started, and stopped at once even with no key check yet.
            const fs::path dir = Scratch("other-products-thread");
            Logged logged;
            logs::OtherProducts others(dir / "product-keys.txt", dir, kOwnKey, {}, {}, logged.Fn());
            others.Start();
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
            const auto started = std::chrono::steady_clock::now();
            others.Stop();
            Check(std::chrono::steady_clock::now() - started < std::chrono::seconds(5), "the thread stops at once");
            Check(!others.Round(), "no round once stopped");
            std::error_code ec;
            fs::remove_all(dir, ec);
        }
    }

    using TestFn = void (*)();
    const std::map<std::string, TestFn>& Tests()
    {
        static const std::map<std::string, TestFn> tests = {
            { "product_logs_directive_is_parsed_and_debounced", DirectiveIsParsedAndDebounced },
            { "product_logs_failed_fetch_keeps_what_is_in_effect_and_backs_off", FailedFetchKeepsWhatIsInEffectAndBacksOff },
            { "product_logs_not_modified_counts_only_when_the_handover_holds_the_version",
              NotModifiedCountsOnlyWhenTheHandoverHoldsTheVersion },
            { "product_logs_nothing_hands_over_the_empty_configuration", NothingHandsOverTheEmptyConfiguration },
            { "product_logs_fetch_through_the_collector_against_a_fake_server", FetchThroughTheCollectorAgainstAFakeServer },
            { "product_logs_handover_write_is_atomic", HandoverWriteIsAtomic },
            { "product_logs_delivery_json_is_what_the_library_reads", DeliveryJsonIsWhatTheLibraryReads },
            { "product_logs_sensor_table_is_the_golden", SensorTableIsTheGolden },
            { "product_logs_sensors_register_from_the_table", SensorsRegisterFromTheTable },
            { "product_logs_failed_post_keeps_its_counter_increments", FailedPostKeepsItsCounterIncrements },
            { "product_logs_pass_log_names_every_undelivered_file_deleted", PassLogNamesEveryUndeliveredFileDeleted },
            { "product_logs_pass_log_names_every_read_position_folder_removed", PassLogNamesEveryReadPositionFolderRemoved },
            { "product_logs_worker_runs_passes_and_posts_the_sensors", WorkerRunsPassesAndPostsTheSensors },
            { "product_logs_worker_posts_after_a_pass_that_took_time", WorkerPostsAfterAPassThatTookTime },
            { "product_logs_worker_prepares_only_while_vector_is_stopped", WorkerPreparesOnlyWhileVectorIsStopped },
            { "product_logs_disabled_runs_nothing", DisabledRunsNothing },
            { "product_logs_library_error_is_reported_not_thrown", LibraryErrorIsReportedNotThrown },
            { "product_logs_allow_folder_edits_the_policy_and_grants_vector", AllowLogsFolderEditsThePolicyAndGrantsVector },
            { "product_keys_are_parsed_reported_and_added_without_a_key", ProductKeysAreParsedReportedAndAddedWithoutAKey },
            { "product_keys_check_through_a_collector_against_a_fake_server", ProductKeyCheckThroughACollectorAgainstAFakeServer },
            { "product_keys_are_checked_at_start_hourly_and_on_change", ProductKeysAreCheckedAtStartHourlyAndOnChange },
            { "product_keys_add_writes_the_file_through_a_temporary_one", AddProductKeyWritesTheFileThroughATemporaryOne },
            { "product_keys_worker_posts_other_products", WorkerPostsOtherProducts },
            { "other_products_are_fetched_with_their_own_keys_and_handed_to_the_pass",
              OtherProductsAreFetchedWithTheirOwnKeysAndHandedToThePass },
            { "other_products_worker_runs_a_pass_when_they_are_handed_over", OtherProductsWorkerRunsAPassWhenTheyAreHandedOver },
        };
        return tests;
    }
} // namespace

int main(int argc, char** argv)
{
    if (argc < 2)
    {
        for (const auto& [name, fn] : Tests())
            std::cout << name << '\n';
        return 0;
    }
    const auto it = Tests().find(argv[1]);
    if (it == Tests().end())
    {
        std::cerr << "unknown test: " << argv[1] << '\n';
        return 2;
    }
    try
    {
        it->second();
    }
    catch (const std::exception& e)
    {
        std::cerr << "FAILED: unexpected exception: " << e.what() << '\n';
        return 1;
    }
    if (g_failures != 0)
    {
        std::cerr << g_failures << " check(s) failed\n";
        return 1;
    }
    std::cout << "ok\n";
    return 0;
}
