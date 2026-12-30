// HSM Agent unit tests. Name-dispatched like the collector driver: `hsm_agent_tests <test_name>`
// exits 0 on pass, 77 on skip, any other non-zero on failure. The config-parser tests are portable so
// every CI lane can run them; the data-dir DACL tests (#1279) are compiled on Windows only.

#include "agent/config.hpp"
#include "agent/exit_codes.hpp"
#include "agent/launch_hint.hpp"
#include "agent/retired_port.hpp"
#include "agent/version.hpp"

#ifdef _WIN32
#include "agent/apply_update.hpp"
#include "agent/dir_acl.hpp"
#include "agent/file_logger.hpp"
#include "agent/paths.hpp"
#include "agent/server_http.hpp"
#include "agent/update_checks.hpp"
#include "agent/vector_acl.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <aclapi.h>
#include <sddl.h>
#include <winsock2.h>
#include <ws2tcpip.h>
#include <vector>
#endif

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iostream>
#include <map>
#include <memory>
#include <sstream>
#include <string>
#include <thread>

namespace
{
    int g_failures = 0;
    bool g_skipped = false; // a test whose precondition is absent sets this; main() exits 77 (CTest SKIP_RETURN_CODE)

    void Check(bool condition, const std::string& message)
    {
        if (!condition)
        {
            std::cerr << "  FAIL: " << message << '\n';
            ++g_failures;
        }
    }

    template <typename A, typename B>
    void CheckEq(const A& actual, const B& expected, const std::string& message)
    {
        if (!(actual == expected))
        {
            std::cerr << "  FAIL: " << message << " (got '" << actual << "', expected '" << expected << "')\n";
            ++g_failures;
        }
    }

    using hsm::agent::AgentConfig;
    using hsm::agent::ParseAgentConfig;

    AgentConfig ParseOk(const std::string& json)
    {
        AgentConfig config;
        std::string error;
        if (!ParseAgentConfig(json, config, error))
        {
            std::cerr << "  FAIL: expected parse to succeed, got error: " << error << '\n';
            ++g_failures;
        }
        return config;
    }

    void ExpectReject(const std::string& json, const std::string& why)
    {
        AgentConfig config;
        std::string error;
        const bool ok = ParseAgentConfig(json, config, error);
        if (ok)
        {
            std::cerr << "  FAIL: expected rejection (" << why << ") but parse succeeded\n";
            ++g_failures;
        }
        else
        {
            Check(!error.empty(), "rejection should carry a non-empty error message");
        }
    }

    // --- Tests --------------------------------------------------------------------------------

    void MinimalConfigAppliesDefaults()
    {
        const auto config = ParseOk(R"({ "server": { "address": "https://hsm.example.com", "accessKey": "abc123" } })");
        CheckEq(config.server_address, std::string{ "https://hsm.example.com" }, "address");
        CheckEq(config.access_key, std::string{ "abc123" }, "accessKey");
        CheckEq(config.port, 443, "default port");
        CheckEq(config.module, std::string{ "HSM Agent" }, "default module");
        CheckEq(config.product_version, std::string{ "1.0.0.0" }, "default version");
        Check(config.ComputerNameIsAuto(), "computer name defaults to auto");
        Check(config.sensors_computer && config.sensors_system && config.sensors_disk && config.sensors_network && config.sensors_module,
              "all host groups default on");
        Check(!config.sensors_process, "process sensors default off");
        CheckEq(config.collect_period_ms, 0, "default collect period (collector default)");
        Check(!config.allow_untrusted_certificate, "untrusted cert defaults off");
        CheckEq(config.transport, std::string{ "session" }, "transport defaults to session");
        Check(config.UsesSession(), "the session is the default");
    }

    void FullConfigMapsEveryField()
    {
        const auto config = ParseOk(R"({
            "server": { "address": "https://h:1", "port": 9999, "accessKey": "k", "allowUntrustedCertificate": true, "transport": "session" },
            "identity": { "computerName": "BUILD01", "module": "Custom Module" },
            "sensors": { "computer": false, "system": true, "disk": false, "network": true, "module": false, "process": true },
            "periods": { "collectMs": 5000 },
            "productVersion": "2.3.4.5"
        })");
        CheckEq(config.server_address, std::string{ "https://h:1" }, "address");
        CheckEq(config.port, 9999, "port");
        Check(config.allow_untrusted_certificate, "untrusted cert on");
        Check(config.UsesSession(), "session transport");
        CheckEq(config.computer_name, std::string{ "BUILD01" }, "computer name");
        Check(!config.ComputerNameIsAuto(), "explicit computer name is not auto");
        CheckEq(config.module, std::string{ "Custom Module" }, "module");
        Check(!config.sensors_computer, "computer off");
        Check(config.sensors_system, "system on");
        Check(!config.sensors_disk, "disk off");
        Check(config.sensors_network, "network on");
        Check(!config.sensors_module, "module off");
        Check(config.sensors_process, "process on");
        CheckEq(config.collect_period_ms, 5000, "collect period");
        CheckEq(config.product_version, std::string{ "2.3.4.5" }, "version");
    }

    // Guards writer<->parser key parity: WriteAgentConfig must emit every field the parser reads
    // (a dropped key silently resets on the next directive-driven rewrite), and string values with
    // JSON-significant characters must survive the escape round-trip.
    void WriteReadRoundTrip()
    {
        const AgentConfig original = ParseOk(R"({
            "server": { "address": "https://h:1", "port": 9999, "accessKey": "k\"\\with\ttabs", "allowUntrustedCertificate": true, "transport": "session" },
            "identity": { "computerName": "BUILD01", "module": "Custom\\Module" },
            "sensors": { "computer": false, "system": true, "disk": false, "network": true, "module": false, "process": true },
            "periods": { "collectMs": 5000 },
            "productVersion": "2.3.4.5",
            "productLogs": { "enabled": true }
        })");

        const std::string path = (std::filesystem::temp_directory_path() / "hsm_agent_roundtrip.json").string();
        std::string err;
        Check(hsm::agent::WriteAgentConfig(path, original, err), "WriteAgentConfig should succeed: " + err);

        std::ifstream in(path, std::ios::binary);
        std::stringstream ss;
        ss << in.rdbuf();
        in.close();

        const AgentConfig reparsed = ParseOk(ss.str());
        CheckEq(reparsed.product_version, original.product_version, "productVersion round-trips");
        CheckEq(reparsed.access_key, original.access_key, "accessKey with specials round-trips");
        CheckEq(reparsed.module, original.module, "module with backslash round-trips");
        CheckEq(reparsed.server_address, original.server_address, "address round-trips");
        CheckEq(reparsed.computer_name, original.computer_name, "computerName round-trips");
        CheckEq(reparsed.port, original.port, "port round-trips");
        CheckEq(reparsed.transport, original.transport, "transport round-trips");
        Check(reparsed.sensors_system && reparsed.sensors_network && reparsed.sensors_process, "enabled groups round-trip");
        Check(!reparsed.sensors_computer && !reparsed.sensors_disk && !reparsed.sensors_module, "disabled groups round-trip");
        CheckEq(reparsed.collect_period_ms, original.collect_period_ms, "collect period round-trips");
        Check(reparsed.product_logs_enabled, "productLogs.enabled round-trips");

        std::error_code rm;
        std::filesystem::remove(path, rm);
    }

    void BlankAccessKeyIsRejected()
    {
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "" } })", "blank key");
        ExpectReject(R"({ "server": { "address": "https://h" } })", "missing key");
    }

    void MissingAddressIsRejected()
    {
        ExpectReject(R"({ "server": { "accessKey": "k" } })", "missing address");
        ExpectReject(R"({ "server": { "address": "", "accessKey": "k" } })", "blank address");
    }

    void BadPortIsRejected()
    {
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "port": 0 } })", "port 0");
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "port": 70000 } })", "port too high");
        // Out of 32-bit range — must be rejected, not cast (casting out-of-range double to int is UB).
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "port": 1e10 } })", "port overflow");
        // Fractional value must be rejected, not silently truncated to 1.
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "port": 1.5 } })", "fractional port");
    }

    // A typo in the transport must refuse to start, not select the other one silently.
    void UnknownTransportIsRejected()
    {
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "transport": "websocket" } })", "unknown transport");
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "transport": "" } })", "blank transport");
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "transport": "Session" } })", "transport is case-sensitive");
        ExpectReject(R"({ "server": { "address": "https://h", "accessKey": "k", "transport": 1 } })", "transport must be a string");
    }

    void MalformedJsonIsRejected()
    {
        ExpectReject(R"({ "server": { "address": )", "truncated");
        ExpectReject(R"(not json at all)", "garbage");
        ExpectReject(R"([])", "array root");
    }

    void WrongTypedFieldIsRejected()
    {
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k", "port": "nope" } })", "string port");
        ExpectReject(R"({ "server": { "address": 5, "accessKey": "k" } })", "numeric address");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "sensors": { "disk": 1 } })", "numeric bool");
    }

    void UnknownFieldsAreIgnored()
    {
        const auto config = ParseOk(R"({
            "server": { "address": "h", "accessKey": "k", "futureFlag": 42 },
            "somethingNew": { "nested": [1, 2, 3] }
        })");
        CheckEq(config.server_address, std::string{ "h" }, "address survives unknown siblings");
    }

    void StringEscapesDecode()
    {
        const auto config = ParseOk(R"({ "server": { "address": "a\tbé", "accessKey": "k" } })");
        CheckEq(config.server_address, std::string{ "a\tb\xc3\xa9" }, "tab + unicode escape decode to UTF-8");
    }

    void TopCpuConfigParsesAndDefaults()
    {
        // Absent topCpu → feature off, sane defaults.
        const auto def = ParseOk(R"({ "server": { "address": "h", "accessKey": "k" } })");
        Check(!def.top_cpu_enabled, "topCpu off by default");
        CheckEq(def.top_cpu_period_ms, 60000, "default period");
        CheckEq(def.top_cpu_count, 10, "default count");

        const auto cfg = ParseOk(R"({
            "server": { "address": "h", "accessKey": "k" },
            "topCpu": { "enabled": true, "periodMs": 30000, "minPercent": 2.5, "count": 5 }
        })");
        Check(cfg.top_cpu_enabled, "enabled");
        CheckEq(cfg.top_cpu_period_ms, 30000, "periodMs");
        CheckEq(cfg.top_cpu_count, 5, "count");
        Check(cfg.top_cpu_min_percent > 2.49 && cfg.top_cpu_min_percent < 2.51, "minPercent");
    }

    void TopCpuRejectsBadConfig()
    {
        // Bad values only matter when the feature is on.
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "topCpu": { "enabled": true, "periodMs": 0 } })", "zero period");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "topCpu": { "enabled": true, "count": 0 } })", "zero count");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "topCpu": { "enabled": true, "minPercent": -1 } })", "negative minPercent");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "topCpu": { "enabled": "yes" } })", "non-bool enabled");
    }

    // #2026: the self-update channel is gone, and with it the `update` section. A config.json
    // written before still carries it: the parser ignores keys it does not know, so the config
    // loads as it is, and the next rewrite (a sensor-group directive, the retired-port move) is
    // when the section disappears.
    void RetiredUpdateSectionLoads()
    {
        const auto config = ParseOk(R"({
            "server": { "address": "h", "accessKey": "k" },
            "update": { "enabled": false, "checkPeriodHours": 48 }
        })");
        CheckEq(config.server_address, std::string{ "h" }, "a config with the retired section loads");
        CheckEq(config.access_key, std::string{ "k" }, "the fields around it are read");

        // What the section used to refuse (a zero period, a section that is not an object) is not
        // looked at any more.
        CheckEq(ParseOk(R"({ "server": { "address": "h", "accessKey": "k" }, "update": { "checkPeriodHours": 0 } })").server_address,
                std::string{ "h" }, "a retired section with a value it used to refuse loads");
        CheckEq(ParseOk(R"({ "server": { "address": "h", "accessKey": "k" }, "update": "on" })").server_address,
                std::string{ "h" }, "a retired section of any shape loads");

        const std::string path = (std::filesystem::temp_directory_path() / "hsm_agent_retired_update.json").string();
        std::string error;
        Check(hsm::agent::WriteAgentConfig(path, config, error), "the rewrite succeeds: " + error);

        std::ifstream in(path, std::ios::binary);
        std::stringstream ss;
        ss << in.rdbuf();
        in.close();
        Check(ss.str().find("\"update\"") == std::string::npos, "the rewrite leaves the retired section out");

        std::error_code rm;
        std::filesystem::remove(path, rm);
    }

    // #2026: --update and --check-update compare the version the server offers with the running
    // one. A newer version is installed, an equal one is "already up to date", and an older one
    // only with --allow-downgrade (to take back a bad release).
    void UpdateVersionJudgedWithAndWithoutDowngrade()
    {
        using hsm::agent::JudgeUpdate;
        using hsm::agent::UpdateVerdict;

        const auto judge = [](const char* offered, bool allow_downgrade) {
            return JudgeUpdate(offered, "0.6.7", allow_downgrade);
        };

        // Without the flag: strictly newer only.
        Check(judge("0.6.8", false) == UpdateVerdict::Install, "a newer patch is installed");
        Check(judge("0.7.0", false) == UpdateVerdict::Install, "a newer minor is installed");
        Check(judge("1.0.0", false) == UpdateVerdict::Install, "a newer major is installed");
        Check(judge("0.6.70", false) == UpdateVerdict::Install, "the parts compare as numbers, not as text (70 is more than 7)");
        Check(judge("0.6.7", false) == UpdateVerdict::UpToDate, "the same version is up to date");
        Check(judge("0.6.6", false) == UpdateVerdict::Older, "an older patch is refused");
        Check(judge("0.5.99", false) == UpdateVerdict::Older, "an older minor is refused");

        // With the flag an older version is installed too; an equal one still changes nothing.
        Check(judge("0.6.6", true) == UpdateVerdict::Install, "an older patch is installed with --allow-downgrade");
        Check(judge("0.5.99", true) == UpdateVerdict::Install, "an older minor is installed with --allow-downgrade");
        Check(judge("0.6.8", true) == UpdateVerdict::Install, "a newer version is installed with --allow-downgrade as well");
        Check(judge("0.6.7", true) == UpdateVerdict::UpToDate, "the same version is up to date with --allow-downgrade too");

        // A text that is not x.y.z, and nothing else but whitespace around it, is neither newer nor
        // older: the commands refuse it. A pre-release is not a release: taken for its number, it
        // would be installed as one, and the release itself then be "already up to date". And an
        // agent is never versioned otherwise.
        Check(judge("", false) == UpdateVerdict::Unreadable, "an empty version");
        Check(judge("0.6", false) == UpdateVerdict::Unreadable, "a version without its patch part");
        Check(judge("latest", false) == UpdateVerdict::Unreadable, "a word");
        Check(judge("0.6.8-rc1", false) == UpdateVerdict::Unreadable, "a pre-release");
        Check(JudgeUpdate("0.6.7-rc1", "0.6.7", false) == UpdateVerdict::Unreadable, "not even next to its own number");
        Check(judge("v0.6.8", false) == UpdateVerdict::Unreadable, "a leading v");
        Check(judge("0.6.8 beta", false) == UpdateVerdict::Unreadable, "text after a space");
        Check(judge("0.6.8.1", false) == UpdateVerdict::Unreadable, "a fourth number");
        Check(judge("1.-1.0", false) == UpdateVerdict::Unreadable, "a negative part");
        Check(judge("+0.6.8", false) == UpdateVerdict::Unreadable, "a plus before a part: digits only");
        Check(judge("2147483648.0.0", false) == UpdateVerdict::Unreadable, "a part too large to be one");
        Check(JudgeUpdate("0.6.8", "0.6", false) == UpdateVerdict::Unreadable, "an installed version that is not x.y.z");
        Check(judge(" 0.6.8\n", false) == UpdateVerdict::Install, "whitespace around the number is not text");
    }

    // productLogs (#2040, part W2 step 5): off unless the config says so (owner decision 2026-12-05).
    void ProductLogsConfigIsOffByDefault()
    {
        const auto def = ParseOk(R"({ "server": { "address": "h", "accessKey": "k" } })");
        Check(!def.product_logs_enabled, "product logs off by default");
        Check(!ParseOk(R"({ "server": { "address": "h", "accessKey": "k" }, "productLogs": {} })").product_logs_enabled,
              "an empty productLogs is off");
        Check(ParseOk(R"({ "server": { "address": "h", "accessKey": "k" }, "productLogs": { "enabled": true } })")
                  .product_logs_enabled,
              "productLogs.enabled true");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "productLogs": true })", "non-object productLogs");
        ExpectReject(R"({ "server": { "address": "h", "accessKey": "k" }, "productLogs": { "enabled": "yes" } })",
                     "non-bool productLogs.enabled");
    }

    // Guards the sensor-group directive name<->field mapping (#1198): a typo (e.g. "disk" pointing at
    // sensors_network) would silently toggle the wrong group. SensorGroupFlag is the single source of
    // truth shared with the runtime directive handler, so testing it here covers both.
    void SensorGroupFlagMapsNames()
    {
        using hsm::agent::SensorGroupFlag;
        Check(SensorGroupFlag("computer") == &AgentConfig::sensors_computer, "computer -> sensors_computer");
        Check(SensorGroupFlag("system") == &AgentConfig::sensors_system, "system -> sensors_system");
        Check(SensorGroupFlag("disk") == &AgentConfig::sensors_disk, "disk -> sensors_disk");
        Check(SensorGroupFlag("network") == &AgentConfig::sensors_network, "network -> sensors_network");
        Check(SensorGroupFlag("module") == &AgentConfig::sensors_module, "module -> sensors_module");
        Check(SensorGroupFlag("process") == &AgentConfig::sensors_process, "process -> sensors_process");
        Check(SensorGroupFlag("bogus") == nullptr, "unknown group -> nullptr");
        Check(SensorGroupFlag("") == nullptr, "empty group -> nullptr");

        // The returned pointer-to-member reads and writes the intended field.
        AgentConfig c; // defaults: process off, the rest on
        auto process = SensorGroupFlag("process");
        Check(process != nullptr && !(c.*process), "process flag reads its default (off)");
        c.*process = true;
        Check(c.sensors_process, "writing via the pointer flips the right field");
    }

    // #1559: a double-click on hsm-agent.exe shows this text in a message box instead of a console that
    // flashes and closes. The box itself is UI and not tested; its wording must carry the four facts an
    // operator needs: what the exe is, how to install it, how to run it in the foreground, where logs go.
    void LaunchHintMessageGuidesTheOperator()
    {
        const std::wstring message = hsm::agent::BuildInteractiveLaunchMessage("1.2.3");
        const auto contains = [&message](const std::wstring& text) { return message.find(text) != std::wstring::npos; };

        Check(contains(L"HSM Agent 1.2.3 is a Windows service"), "names the product, its version and what it is");
        Check(contains(L"To install, run install-hsmagent-service.cmd from the downloaded bundle as Administrator."), "install instruction");
        Check(contains(L"For a foreground run: hsm-agent.exe --console --config <path>"), "foreground-run instruction");
        Check(contains(L"Logs: %ProgramData%\\HSM Agent\\logs"), "log location");
        Check(contains(L"README.txt"), "points at the bundle README");
        Check(std::wstring(hsm::agent::kLaunchHintTitle) == L"HSM Agent", "message box title");
    }

    // #2040: a failed Vector step has its own exit code, so the install scripts still start HSMAgent
    // (metrics do not stop for the log shipper) and only a failure of the agent's own step aborts them.
    void InstallExitCodeKeepsVectorFailuresApart()
    {
        using hsm::agent::AgentAndVectorExitCode;
        using hsm::agent::kExitVectorStepFailed;
        Check(kExitVectorStepFailed == 3, "the documented code the scripts test for");
        Check(AgentAndVectorExitCode(0, true) == 0, "both steps succeeded");
        Check(AgentAndVectorExitCode(0, false) == kExitVectorStepFailed, "agent installed, Vector failed");
        Check(AgentAndVectorExitCode(1, true) == 1, "the agent's own failure");
        Check(AgentAndVectorExitCode(1, false) == 1, "the agent's own failure wins");
    }

    // --- Retired server ports (#1655) ---------------------------------------------------------------
    //
    // The server stack no longer publishes 44330/44333, and a connection that never arrives leaves
    // no trace on the server: the agent has to notice by itself that its config names a dead port.

    void RetiredPortNamesOnlyTheOldTwo()
    {
        using hsm::agent::IsRetiredServerPort;
        Check(IsRetiredServerPort(44330), "44330 (old Sensor API port) is retired");
        Check(IsRetiredServerPort(44333), "44333 (old Web UI port) is retired");
        Check(!IsRetiredServerPort(443), "443 is the standard port");
        Check(!IsRetiredServerPort(8443), "a custom port is not retired");
        Check(!IsRetiredServerPort(44331), "a neighbour of the old ports is not retired");
        CheckEq(hsm::agent::kStandardServerPort, 443, "the standard port is 443");
        // The server sets this header on testConnection (SensorsController.ServerMarkerHeader,
        // pinned to the same literal by SensorsTestConnectionTests): renaming one side alone would
        // stop every agent from recognising its server on 443.
        CheckEq(std::string(hsm::agent::kServerMarkerHeader), std::string("X-Hsm-Server"), "the server marker header name");
        CheckEq(std::string(hsm::agent::kServerMarkerValue), std::string("1"), "the server marker value");
    }

    void RetiredPortVerdictFollowsTheProbes()
    {
        using hsm::agent::JudgeRetiredPort;
        using hsm::agent::PortAnswer;
        using hsm::agent::RetiredPortVerdict;

        std::vector<int> probed;
        const auto probe_answers = [&probed](PortAnswer retired, PortAnswer standard) {
            probed.clear();
            return [&probed, retired, standard](int port) {
                probed.push_back(port);
                return port == 443 ? standard : retired;
            };
        };
        // An answer from an HSM server, or none.
        const auto probe = [&probe_answers](bool retired_answers, bool standard_answers) {
            return probe_answers(retired_answers ? PortAnswer::HsmServer : PortAnswer::Nothing,
                                 standard_answers ? PortAnswer::HsmServer : PortAnswer::Nothing);
        };

        // A config on 443 (or on any custom port) with an unreachable server behaves as before:
        // nothing is probed, so nothing can switch it.
        Check(JudgeRetiredPort(443, probe(false, false)) == RetiredPortVerdict::NotRetired, "443 is not judged");
        Check(probed.empty(), "443: no probe is made");
        Check(JudgeRetiredPort(8443, probe(false, true)) == RetiredPortVerdict::NotRetired, "a custom port is not judged");
        Check(probed.empty(), "custom port: no probe is made");

        // The retired port still answers (a server pinned to it, or an operator's own mapping):
        // keep it, and do not even ask 443.
        Check(JudgeRetiredPort(44330, probe(true, true)) == RetiredPortVerdict::StillAnswers, "answering retired port is kept");
        Check(probed == std::vector<int>{ 44330 }, "443 is not probed while the retired port answers");

        // The stack dropped the old ports: the retired one is dead, 443 answers.
        Check(JudgeRetiredPort(44330, probe(false, true)) == RetiredPortVerdict::SwitchToStandard, "dead 44330 + live 443 -> switch");
        Check(probed == std::vector<int>({ 44330, 443 }), "the retired port is probed first, then 443");
        Check(JudgeRetiredPort(44333, probe(false, true)) == RetiredPortVerdict::SwitchToStandard, "dead 44333 + live 443 -> switch");

        // The server is down altogether: no switch to a port that does not answer either.
        Check(JudgeRetiredPort(44330, probe(false, false)) == RetiredPortVerdict::ServerUnreachable, "nothing answers -> no switch");

        // 443 answers without the HSM marker (another service, or an HSM server older than the
        // marker): never a move target, and reported as such rather than as "nothing answers".
        Check(JudgeRetiredPort(44330, probe_answers(PortAnswer::Nothing, PortAnswer::Unidentified)) ==
                  RetiredPortVerdict::UnrecognisedOnStandard,
              "dead 44330 + unmarked 443 -> no switch, unrecognised");
        // Any answer keeps the retired port: an HSM server pinned there may predate the marker.
        Check(JudgeRetiredPort(44330, probe_answers(PortAnswer::Unidentified, PortAnswer::HsmServer)) ==
                  RetiredPortVerdict::StillAnswers,
              "an unmarked answer on the retired port keeps it");
        Check(probed == std::vector<int>{ 44330 }, "443 is not probed while the retired port answers unmarked");
    }

    void RetiredPortNoticesNameTheFix()
    {
        const auto contains = [](const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; };

        const std::string startup = hsm::agent::RetiredPortStartupNotice(44330, true);
        Check(contains(startup, "server.port 44330"), "startup notice names the configured port");
        Check(contains(startup, "443"), "startup notice names the port to use");
        Check(contains(startup, "config.json"), "startup notice names the file to edit");
        Check(contains(startup, "HSMAgent"), "startup notice names the service to restart");
        Check(contains(startup, "by itself"), "service startup notice promises the self-move");

        // A --console run never moves itself, so its notices must not promise that it will.
        const std::string console_startup = hsm::agent::RetiredPortStartupNotice(44330, false);
        Check(contains(console_startup, "\"port\": 443"), "console startup notice names the value to set");
        Check(!contains(console_startup, "by itself"), "console startup notice promises no self-move");

        const std::string moved = hsm::agent::RetiredPortSwitchNotice(44333);
        Check(contains(moved, "server.port 44333"), "switch notice names the old port");
        Check(contains(moved, "\"port\": 443"), "switch notice says what config.json holds now");

        const std::string manual = hsm::agent::RetiredPortManualMoveNotice(44330);
        Check(contains(manual, "server.port 44330"), "manual-move notice names the configured port");
        Check(contains(manual, "nothing is being delivered"), "manual-move notice says what is broken");
        Check(contains(manual, "\"port\": 443"), "manual-move notice names the value to set");
        Check(contains(manual, "config.json"), "manual-move notice names the file to edit");

        const std::string unreachable = hsm::agent::RetiredPortUnreachableNotice(44330, true);
        Check(contains(unreachable, "server.port 44330"), "unreachable notice names the configured port");
        Check(contains(unreachable, "443"), "unreachable notice names the port that was also tried");
        Check(contains(unreachable, "server.address"), "unreachable notice says what to check");
        Check(contains(unreachable, "by itself"), "service unreachable notice promises the self-move");

        const std::string unrecognised = hsm::agent::RetiredPortUnrecognisedNotice(44330);
        Check(contains(unrecognised, "server.port 44330"), "unrecognised notice names the configured port");
        Check(contains(unrecognised, "not as an HSM server"), "unrecognised notice says what 443 is not");
        Check(contains(unrecognised, "\"port\": 443"), "unrecognised notice names the manual fix");

        const std::string changed = hsm::agent::RetiredPortChangedSinceStartNotice(44330);
        Check(contains(changed, "changed"), "changed-since-start notice says the file changed");
        Check(contains(changed, "Restart the HSMAgent service"), "changed-since-start notice says how to apply it");

        const std::string console_unreachable = hsm::agent::RetiredPortUnreachableNotice(44330, false);
        Check(contains(console_unreachable, "server.address"), "console unreachable notice says what to check");
        Check(contains(console_unreachable, "\"port\": 443"), "console unreachable notice names the value to set");
        Check(!contains(console_unreachable, "by itself"), "console unreachable notice promises no self-move");
    }

    // The move rewrites the file as it is on disk, not the snapshot the agent started with: an edit
    // made since start (a new key, a sensor flag from a directive whose restart failed) survives.
    void RetiredPortMoveKeepsTheFileAsItIsNow()
    {
        const std::filesystem::path path = std::filesystem::temp_directory_path() / "hsm_agent_retired_move.json";
        const auto write_text = [&path](const std::string& text) {
            std::ofstream out(path, std::ios::binary | std::ios::trunc);
            out << text;
        };

        // What the file says now (the agent may have started with another key and network on).
        write_text(R"({
            "server": { "address": "https://hsm.example", "port": 44330, "accessKey": "edited-after-start", "allowUntrustedCertificate": true },
            "identity": { "computerName": "BUILD01", "module": "Custom" },
            "sensors": { "computer": true, "system": true, "disk": true, "network": false, "module": true, "process": true }
        })");

        using hsm::agent::MoveOutcome;
        std::string error;
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) == MoveOutcome::Moved,
              "the move succeeds: " + error);

        AgentConfig moved;
        Check(hsm::agent::LoadAgentConfig(path.string(), moved, error), "the moved file loads: " + error);
        CheckEq(moved.port, 443, "the port is 443");
        CheckEq(moved.access_key, std::string("edited-after-start"), "a key edited since start is kept");
        CheckEq(moved.server_address, std::string("https://hsm.example"), "the address is kept");
        Check(moved.allow_untrusted_certificate, "the certificate policy is kept");
        Check(!moved.sensors_network, "a sensor flag changed since start is kept");
        CheckEq(moved.computer_name, std::string("BUILD01"), "the identity is kept");

        // The next check after a restart helper that failed to start: the file already says 443 for
        // the probed host. That is still a move (the restart is retried), not "changed since start",
        // and the file is not rewritten.
        std::string already_moved;
        {
            std::ifstream in(path, std::ios::binary);
            std::stringstream ss;
            ss << in.rdbuf();
            already_moved = ss.str();
        }
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) == MoveOutcome::Moved,
              "a file already moved to 443 is still a move, so the restart is retried");
        {
            std::ifstream in(path, std::ios::binary);
            std::stringstream ss;
            ss << in.rdbuf();
            CheckEq(ss.str(), already_moved, "a file already on 443 is not rewritten");
        }

        // The file now names another port or another host than the probes ran against: the
        // operator's choice stands, the file is not touched.
        const std::string repointed_port = R"({ "server": { "address": "https://hsm.example", "port": 8443, "accessKey": "k" } })";
        write_text(repointed_port);
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) ==
                  MoveOutcome::ChangedSinceStart,
              "a file repointed to another port is not moved");
        {
            std::ifstream in(path, std::ios::binary);
            std::stringstream ss;
            ss << in.rdbuf();
            CheckEq(ss.str(), repointed_port, "a file repointed to another port is left as it was");
        }
        write_text(R"({ "server": { "address": "https://new-host.example", "port": 44330, "accessKey": "k" } })");
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) ==
                  MoveOutcome::ChangedSinceStart,
              "a file repointed to another host is not moved (that host was never probed)");

        // A file that does not parse is not replaced (the agent reports the manual fix instead).
        const std::string broken = "{ \"server\": { \"port\": 44330, ";
        write_text(broken);
        error.clear();
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) == MoveOutcome::Failed,
              "an unreadable file is not moved");
        Check(!error.empty(), "the failure says why");
        std::ifstream in(path, std::ios::binary);
        std::stringstream ss;
        ss << in.rdbuf();
        in.close();
        CheckEq(ss.str(), broken, "an unreadable file is left as it was");

        std::filesystem::remove(path);
        error.clear();
        Check(hsm::agent::MoveConfigToStandardPort(path.string(), "https://hsm.example", 44330, error) == MoveOutcome::Failed,
              "a missing file is not created");
        Check(!std::filesystem::exists(path), "no file appears where there was none");
    }

    // The watcher's step function decides when config.json gets rewritten; an off-by-one here would
    // move an agent after a single transient failure, or flood the log.
    void RetiredPortWatcherConfirmsAndThrottles()
    {
        using hsm::agent::NextRetiredPortStep;
        using hsm::agent::RetiredPortAction;
        using hsm::agent::RetiredPortStep;
        using hsm::agent::RetiredPortVerdict;
        using hsm::agent::RetiredPortWatchState;
        using hsm::agent::kRetiredPortCheckPeriod;
        using hsm::agent::kRetiredPortConfirmDelay;
        using hsm::agent::kRetiredPortNoticeEveryChecks;

        CheckEq(kRetiredPortNoticeEveryChecks, 12, "failures are reported once per 12 checks");
        Check(kRetiredPortCheckPeriod * kRetiredPortNoticeEveryChecks == std::chrono::hours(1), "12 checks = one hour");
        Check(kRetiredPortConfirmDelay < kRetiredPortCheckPeriod, "the confirming check comes sooner than the next regular one");

        // A service run: the first SwitchToStandard only schedules a confirming check, the second moves.
        {
            RetiredPortWatchState state;
            RetiredPortStep step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
            Check(step.action == RetiredPortAction::Wait, "first sighting does not move");
            Check(step.next_delay == kRetiredPortConfirmDelay, "first sighting is confirmed a minute later");

            step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
            Check(step.action == RetiredPortAction::Move, "confirmed sighting moves");
            Check(step.failure_notice_due, "a failed move is reported at the confirming check");
            Check(step.next_delay == kRetiredPortCheckPeriod, "after the confirming check the regular period applies");

            // The move failed (config not written / helper not started): retried at every check,
            // reported once an hour.
            int notices = 0;
            for (int i = 0; i < kRetiredPortNoticeEveryChecks; ++i)
            {
                step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
                Check(step.action == RetiredPortAction::Move, "a failed move is retried at every check");
                notices += step.failure_notice_due ? 1 : 0;
            }
            CheckEq(notices, 1, "a failed move is reported once in the next 12 checks");
            Check(step.failure_notice_due, "the hourly report falls on the 12th retry");
        }

        // A check in between that sees the retired port answer again resets the confirmation.
        {
            RetiredPortWatchState state;
            NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
            RetiredPortStep step = NextRetiredPortStep(state, RetiredPortVerdict::StillAnswers, true);
            Check(step.action == RetiredPortAction::Wait, "a retired port that answers is left alone");
            Check(step.next_delay == kRetiredPortCheckPeriod, "a port that answers is checked at the regular period");
            step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
            Check(step.action == RetiredPortAction::Wait, "a sighting after an interruption needs a new confirmation");
            step = NextRetiredPortStep(state, RetiredPortVerdict::ServerUnreachable, true);
            step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, true);
            Check(step.action == RetiredPortAction::Wait, "an unreachable check in between also resets it");
        }

        // A console run never moves: it reports at the confirming check, then once an hour.
        {
            RetiredPortWatchState state;
            RetiredPortStep step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, false);
            Check(step.action == RetiredPortAction::Wait, "console: first sighting says nothing yet");
            step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, false);
            Check(step.action == RetiredPortAction::ReportManualMove, "console: the confirming check reports");
            int reports = 0;
            for (int i = 0; i < kRetiredPortNoticeEveryChecks; ++i)
            {
                step = NextRetiredPortStep(state, RetiredPortVerdict::SwitchToStandard, false);
                Check(step.action != RetiredPortAction::Move, "console never moves");
                reports += step.action == RetiredPortAction::ReportManualMove ? 1 : 0;
            }
            CheckEq(reports, 1, "console reports once in the next 12 checks");
        }

        // 443 answers unmarked: reported like "nothing answers" (at once, then hourly), never a move.
        {
            RetiredPortWatchState state;
            int reports = 0;
            for (int i = 0; i < 2 * kRetiredPortNoticeEveryChecks; ++i)
            {
                const RetiredPortStep step = NextRetiredPortStep(state, RetiredPortVerdict::UnrecognisedOnStandard, true);
                Check(step.action != RetiredPortAction::Move, "an unrecognised 443 never causes a move");
                reports += step.action == RetiredPortAction::ReportUnrecognised ? 1 : 0;
            }
            CheckEq(reports, 2, "an unrecognised 443 is reported twice in 24 checks");
        }

        // Nothing answers: reported at once, then once an hour; never a move.
        {
            RetiredPortWatchState state;
            int reports = 0;
            for (int i = 0; i < 2 * kRetiredPortNoticeEveryChecks; ++i)
            {
                const RetiredPortStep step = NextRetiredPortStep(state, RetiredPortVerdict::ServerUnreachable, true);
                Check(step.action != RetiredPortAction::Move, "an unreachable server never causes a move");
                if (i == 0)
                    Check(step.action == RetiredPortAction::ReportUnreachable, "unreachable is reported at the first check");
                reports += step.action == RetiredPortAction::ReportUnreachable ? 1 : 0;
            }
            CheckEq(reports, 2, "unreachable is reported twice in 24 checks");
        }

        // A port that keeps answering is never acted on.
        {
            RetiredPortWatchState state;
            for (int i = 0; i < 2 * kRetiredPortNoticeEveryChecks; ++i)
                Check(NextRetiredPortStep(state, RetiredPortVerdict::StillAnswers, true).action == RetiredPortAction::Wait,
                      "an answering retired port is never acted on");
        }
    }

    // --- Scratch files for the update tests ----------------------------------------------------

    // A scratch directory under %TEMP% that the test removes again.
    struct ScratchDir
    {
        std::filesystem::path path;

        explicit ScratchDir(const std::string& tag)
        {
            path = std::filesystem::temp_directory_path() /
                   ("hsm_agent_" + tag + "_" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
            std::filesystem::create_directories(path);
        }

        ~ScratchDir()
        {
            std::error_code ec;
            std::filesystem::remove_all(path, ec);
        }
    };

    void WriteText(const std::filesystem::path& path, const std::string& content)
    {
        std::ofstream stream(path, std::ios::binary | std::ios::trunc);
        stream << content;
    }

    std::string ReadText(const std::filesystem::path& path)
    {
        std::ifstream stream(path, std::ios::binary);
        std::ostringstream buffer;
        buffer << stream.rdbuf();
        return buffer.str();
    }

#ifdef _WIN32
    // --- Data-dir DACL (#1279) ---------------------------------------------------------------------
    //
    // Drive the real EnsureDirectories() against a scratch %ProgramData% (the env var is redirected),
    // seeded with the pre-#1279 state: a data dir that hands BUILTIN\Users read down to config.json and
    // logs\, exactly what %ProgramData% gives every subfolder.

    constexpr const char* kSystemSid = "S-1-5-18";
    constexpr const char* kAdminsSid = "S-1-5-32-544";
    constexpr const char* kUsersSid = "S-1-5-32-545";
    constexpr const char* kEveryoneSid = "S-1-1-0";
    constexpr const char* kAuthenticatedUsersSid = "S-1-5-11";

    struct AceInfo
    {
        std::string sid;
        BYTE type = 0;
        BYTE flags = 0;
        ACCESS_MASK mask = 0;
    };

    struct DaclInfo
    {
        bool read = false;
        bool is_protected = false;
        std::vector<AceInfo> aces;
    };

    std::vector<BYTE> WellKnownSid(WELL_KNOWN_SID_TYPE type)
    {
        std::vector<BYTE> sid(SECURITY_MAX_SID_SIZE);
        DWORD size = static_cast<DWORD>(sid.size());
        if (!CreateWellKnownSid(type, nullptr, sid.data(), &size))
            sid.clear();
        return sid;
    }

    DaclInfo ReadDacl(const std::filesystem::path& path)
    {
        DaclInfo info;
        PACL dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &dacl, nullptr, &sd) != ERROR_SUCCESS)
            return info;
        info.read = true;

        SECURITY_DESCRIPTOR_CONTROL control = 0;
        DWORD revision = 0;
        if (GetSecurityDescriptorControl(sd, &control, &revision))
            info.is_protected = (control & SE_DACL_PROTECTED) != 0;

        for (DWORD i = 0; dacl != nullptr && i < dacl->AceCount; ++i)
        {
            void* raw = nullptr;
            if (!GetAce(dacl, i, &raw))
                continue;
            const auto* header = static_cast<const ACE_HEADER*>(raw);
            AceInfo ace;
            ace.type = header->AceType;
            ace.flags = header->AceFlags;
            // ACCESS_ALLOWED_ACE and ACCESS_DENIED_ACE share the {Header, Mask, SidStart} layout.
            const auto* allowed = static_cast<const ACCESS_ALLOWED_ACE*>(raw);
            ace.mask = allowed->Mask;
            LPSTR text = nullptr;
            if (ConvertSidToStringSidA(const_cast<DWORD*>(&allowed->SidStart), &text))
            {
                ace.sid = text;
                LocalFree(text);
            }
            info.aces.push_back(ace);
        }
        LocalFree(sd);
        return info;
    }

    bool HasAceFor(const DaclInfo& info, const std::string& sid)
    {
        for (const auto& ace : info.aces)
            if (ace.sid == sid)
                return true;
        return false;
    }

    // No ACE may name Users / Everyone / Authenticated Users, and only SYSTEM + Administrators may be
    // granted anything at all (that also rules out the test runner's own user SID inherited from %TEMP%).
    const std::string& VectorSid()
    {
        static const std::string sid = hsm::agent::vector::ServiceSidString(L"HsmVector");
        return sid;
    }

    // `vector`: the folder or file is one the agent's Vector has an ACE on.
    void CheckOnlySystemAndAdmins(const DaclInfo& info, const std::string& what, bool vector = false)
    {
        Check(info.read, what + ": DACL readable");
        for (const char* wide : { kUsersSid, kEveryoneSid, kAuthenticatedUsersSid })
            Check(!HasAceFor(info, wide), what + ": no ACE for wide principal " + wide);
        for (const auto& ace : info.aces)
            Check(ace.sid == kSystemSid || ace.sid == kAdminsSid || (vector && ace.sid == VectorSid()), what + ": unexpected ACE for " + ace.sid);
        Check(HasAceFor(info, kSystemSid), what + ": SYSTEM has an ACE");
        Check(HasAceFor(info, kAdminsSid), what + ": Administrators has an ACE");
    }

    // A hardened directory: protected, exactly SYSTEM + Administrators, explicit full control that
    // sub-folders and files inherit — icacls shows `(OI)(CI)(F)` and no `(I)`. Beside them the agent's Vector:
    // it reads `logs` and what is in it, and passes through the data dir alone.
    void CheckHardenedDirectory(const std::filesystem::path& path, const std::string& what, bool logs = false)
    {
        const DaclInfo info = ReadDacl(path);
        CheckOnlySystemAndAdmins(info, what, true);
        Check(info.is_protected, what + ": DACL is protected (inheritance from the parent disabled)");
        CheckEq(info.aces.size(), std::size_t{ 3 }, what + ": exactly three ACEs");
        for (const auto& ace : info.aces)
        {
            if (ace.sid == VectorSid())
            {
                namespace rights = hsm::agent::vector::rights;
                Check(ace.type == ACCESS_ALLOWED_ACE_TYPE, what + ": allow ACE for Vector");
                Check(ace.mask == (logs ? rights::kReadExecute : rights::kPassThrough), what + ": Vector's rights");
                Check((ace.flags & (OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE)) == (logs ? OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE : 0),
                      what + ": Vector's inheritance");
                continue;
            }
            Check(ace.type == ACCESS_ALLOWED_ACE_TYPE, what + ": allow ACE for " + ace.sid);
            Check(ace.mask == FILE_ALL_ACCESS, what + ": full control for " + ace.sid);
            Check((ace.flags & (OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE)) == (OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE),
                  what + ": (OI)(CI) for " + ace.sid);
            Check((ace.flags & INHERITED_ACE) == 0, what + ": explicit (not inherited) ACE for " + ace.sid);
        }
    }

    void SetDacl(const std::filesystem::path& path, std::vector<BYTE>& sid, DWORD permissions, ACCESS_MODE mode, SECURITY_INFORMATION extra,
                 DWORD inheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT)
    {
        PACL old_dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (mode == GRANT_ACCESS)
            GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &old_dacl, nullptr, &sd);
        EXPLICIT_ACCESS_W entry = {};
        entry.grfAccessPermissions = permissions;
        entry.grfAccessMode = mode;
        entry.grfInheritance = inheritance;
        entry.Trustee.TrusteeForm = TRUSTEE_IS_SID;
        entry.Trustee.ptstrName = reinterpret_cast<LPWSTR>(sid.data());
        PACL dacl = nullptr;
        if (SetEntriesInAclW(1, &entry, old_dacl, &dacl) == ERROR_SUCCESS)
        {
            SetNamedSecurityInfoW(const_cast<LPWSTR>(path.c_str()), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | extra, nullptr, nullptr, dacl, nullptr);
            LocalFree(dacl);
        }
        if (sd != nullptr)
            LocalFree(sd);
    }

    void WriteFileBytes(const std::filesystem::path& path, const std::string& text);

    std::string ReadOwnerSid(const std::filesystem::path& path)
    {
        PSID owner = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        std::string text;
        if (GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION, &owner, nullptr, nullptr, nullptr, &sd) == ERROR_SUCCESS)
        {
            LPSTR raw = nullptr;
            if (owner != nullptr && ConvertSidToStringSidA(owner, &raw))
            {
                text = raw;
                LocalFree(raw);
            }
            LocalFree(sd);
        }
        return text;
    }

    // An owner keeps an implicit WRITE_DAC, so anything the agent hardens or writes must be owned by
    // Administrators (or SYSTEM), never by the user who happened to create it.
    void CheckAdminOwned(const std::filesystem::path& path, const std::string& what)
    {
        const std::string owner = ReadOwnerSid(path);
        Check(owner == kAdminsSid || owner == kSystemSid, what + ": owned by Administrators or SYSTEM (got '" + owner + "')");
    }

    // Plant `path` the way a local user could before #1279 and mark it with an explicit (non-inherited)
    // Everyone read ACE: if the agent ever writes into this file instead of a fresh one, the marker ACE
    // (standing in for the planter's own descriptor) ends up on config.json.
    void PlantMarkedFile(const std::filesystem::path& path)
    {
        WriteFileBytes(path, "planted");
        std::vector<BYTE> everyone = WellKnownSid(WinWorldSid);
        SetDacl(path, everyone, FILE_GENERIC_READ, GRANT_ACCESS, 0, NO_INHERITANCE);
        Check(HasAceFor(ReadDacl(path), kEveryoneSid), "setup: planted temp file carries the Everyone marker ACE");
    }

    std::vector<BYTE> CurrentUserSid()
    {
        std::vector<BYTE> sid;
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return sid;
        DWORD size = 0;
        GetTokenInformation(token, TokenUser, nullptr, 0, &size);
        std::vector<BYTE> buffer(size);
        if (size != 0 && GetTokenInformation(token, TokenUser, buffer.data(), size, &size))
        {
            const auto* user = reinterpret_cast<const TOKEN_USER*>(buffer.data());
            const DWORD length = GetLengthSid(user->User.Sid);
            sid.assign(static_cast<const BYTE*>(user->User.Sid), static_cast<const BYTE*>(user->User.Sid) + length);
        }
        CloseHandle(token);
        return sid;
    }

    // True when the token can use BUILTIN\Administrators (elevated admin or SYSTEM). An unelevated UAC
    // token carries the group deny-only, so the hardened DACL locks it out of the files.
    bool IsElevatedAdmin()
    {
        std::vector<BYTE> admins = WellKnownSid(WinBuiltinAdministratorsSid);
        BOOL member = FALSE;
        return !admins.empty() && CheckTokenMembership(nullptr, admins.data(), &member) && member;
    }

    void WriteFileBytes(const std::filesystem::path& path, const std::string& text)
    {
        std::ofstream out(path, std::ios::binary | std::ios::trunc);
        out << text;
    }

    std::string ReadFileBytes(const std::filesystem::path& path)
    {
        std::ifstream in(path, std::ios::binary);
        std::stringstream ss;
        ss << in.rdbuf();
        return ss.str();
    }

    // Scratch %ProgramData% with a pre-#1279 agent data dir in it; restores the env var and removes
    // the tree on exit (re-granting the runner access first, since an unelevated runner is locked out).
    class LegacyDataDir
    {
    public:
        explicit LegacyDataDir(const char* tag, const std::string& config_text)
        {
            root_ = std::filesystem::temp_directory_path() / (std::string("hsm_agent_acl_") + tag + "_" + std::to_string(GetCurrentProcessId()));
            Remove();
            std::filesystem::create_directories(logs());

            wchar_t* old = nullptr;
            std::size_t old_length = 0;
            if (_wdupenv_s(&old, &old_length, L"ProgramData") == 0 && old != nullptr)
            {
                had_old_ = true;
                old_program_data_ = old;
            }
            free(old);
            _wputenv_s(L"ProgramData", root_.c_str());
            // The agent takes ProgramData from the known folder, not the variable (#2040).
            hsm::agent::OverrideProgramDataDirForTests(root_.wstring());

            // What %ProgramData% hands every subfolder: an inheritable BUILTIN\Users read + execute ACE.
            std::vector<BYTE> users = WellKnownSid(WinBuiltinUsersSid);
            SetDacl(data(), users, FILE_GENERIC_READ | FILE_GENERIC_EXECUTE, GRANT_ACCESS, UNPROTECTED_DACL_SECURITY_INFORMATION);
            WriteFileBytes(config(), config_text);
            WriteFileBytes(logs() / "hsm-agent.log", "2026-01-01 INFO pre-#1279 log line\n");

            Check(HasAceFor(ReadDacl(config()), kUsersSid), "setup: legacy config.json inherits a BUILTIN\\Users ACE (else the test is vacuous)");
            Check(HasAceFor(ReadDacl(logs() / "hsm-agent.log"), kUsersSid), "setup: legacy log inherits a BUILTIN\\Users ACE");
        }

        ~LegacyDataDir()
        {
            _wputenv_s(L"ProgramData", had_old_ ? old_program_data_.c_str() : L"");
            hsm::agent::OverrideProgramDataDirForTests(L"");
            Remove();
        }

        LegacyDataDir(const LegacyDataDir&) = delete;
        LegacyDataDir& operator=(const LegacyDataDir&) = delete;

        std::filesystem::path data() const { return root_ / "HSM Agent"; }
        std::filesystem::path logs() const { return data() / "logs"; }
        std::filesystem::path config() const { return data() / "config.json"; }

    private:
        void Remove()
        {
            std::error_code ec;
            if (!std::filesystem::exists(root_, ec))
                return;
            // The runner owns everything it created, so it keeps WRITE_DAC even when the hardened DACL
            // denies it everything else: re-grant itself full control, then delete.
            std::vector<BYTE> me = CurrentUserSid();
            if (!me.empty() && std::filesystem::exists(data(), ec))
            {
                SetDacl(data(), me, FILE_ALL_ACCESS, SET_ACCESS, PROTECTED_DACL_SECURITY_INFORMATION);
                SetDacl(logs(), me, FILE_ALL_ACCESS, SET_ACCESS, UNPROTECTED_DACL_SECURITY_INFORMATION);
            }
            std::filesystem::remove_all(root_, ec);
            if (ec)
                std::cerr << "  note: could not remove scratch dir " << root_.string() << ": " << ec.message() << '\n';
        }

        std::filesystem::path root_;
        bool had_old_ = false;
        std::wstring old_program_data_;
    };

    constexpr const char* kLegacyConfig = R"({ "server": { "address": "https://hsm.example.com", "accessKey": "legacy-key-1279" }, "sensors": { "disk": true } })";

    // The effective DACLs after EnsureDirectories(): data dir + logs\ hardened, the files that inherited
    // the wide ACL tightened in place, and a second call (the next service start) is a clean no-op.
    void DirAclIsProtectedSystemAndAdminsOnly()
    {
        LegacyDataDir dir("protected", kLegacyConfig);
        const bool elevated = IsElevatedAdmin();

        for (int start = 1; start <= 2; ++start)
        {
            const std::string run = "start #" + std::to_string(start) + ": ";
            std::vector<std::string> acl_errors;
            Check(hsm::agent::EnsureDirectories(&acl_errors), run + "EnsureDirectories reports the data dir present");
            if (elevated)
            {
                // SYSTEM / an elevated admin can hand ownership to Administrators: no error at all.
                for (const auto& error : acl_errors)
                    Check(false, run + "unexpected ACL error: " + error);
                CheckAdminOwned(dir.data(), run + "data dir");
                CheckAdminOwned(dir.logs(), run + "logs dir");
            }
            else
            {
                // An unelevated token holds Administrators deny-only, so the owner change is refused
                // (ERROR_INVALID_OWNER). The DACL must still be applied (checked below) and the owner
                // failure reported: once per directory, nothing else.
                CheckEq(acl_errors.size(), std::size_t{ 2 }, run + "one owner error per directory when unelevated");
                for (const auto& error : acl_errors)
                    Check(error.find("could not make BUILTIN\\Administrators its owner") != std::string::npos,
                          run + "unelevated error is the owner fallback, not a DACL failure: " + error);
            }

            Check(hsm::agent::ProgramDataAgentDir() == dir.data().wstring(), run + "agent paths follow the redirected %ProgramData%");
            CheckHardenedDirectory(dir.data(), run + "data dir");
            CheckHardenedDirectory(dir.logs(), run + "logs dir", true);
            CheckOnlySystemAndAdmins(ReadDacl(dir.config()), run + "existing config.json");
            CheckOnlySystemAndAdmins(ReadDacl(dir.logs() / "hsm-agent.log"), run + "existing log file", true);
            // Unelevated, the data dir's step has already locked this process out of logs, so the second step cannot
            // reach the files in it; the agent itself runs as SYSTEM or elevated.
            if (IsElevatedAdmin())
                Check(HasAceFor(ReadDacl(dir.logs() / "hsm-agent.log"), VectorSid().c_str()), run + "Vector reads the existing log file");
        }
    }

    // The agent itself (SYSTEM / an elevated admin) keeps working inside the hardened dir: an existing
    // config survives the upgrade intact, and the directive rewrite (WriteAgentConfig: write
    // config.json.tmp + rename over config.json) succeeds and lands with the same narrow inherited DACL.
    void DirAclAdminReadsAndRewritesConfig()
    {
        if (!IsElevatedAdmin())
        {
            std::cout << "skipped: needs an elevated (admin) process — the hardened DACL admits only SYSTEM + Administrators\n";
            g_skipped = true;
            return;
        }

        LegacyDataDir dir("rewrite", kLegacyConfig);
        // The pre-#1279 attack: a local user plants config.json.tmp. Hardening only replaces inherited
        // ACEs, so the planted file keeps its own explicit ones (and, for a real planter, its owner).
        const auto planted = dir.data() / "config.json.tmp";
        PlantMarkedFile(planted);

        std::vector<std::string> acl_errors;
        Check(hsm::agent::EnsureDirectories(&acl_errors), "EnsureDirectories reports the data dir present");
        for (const auto& error : acl_errors)
            Check(false, "unexpected ACL error: " + error);
        CheckAdminOwned(dir.data(), "data dir");
        CheckAdminOwned(dir.logs(), "logs dir");
        Check(HasAceFor(ReadDacl(planted), kEveryoneSid), "setup: hardening alone leaves the planted temp file's explicit ACE");

        const std::string before = ReadFileBytes(dir.config());
        CheckEq(before, std::string{ kLegacyConfig }, "upgrade keeps config.json byte-identical");
        AgentConfig config = ParseOk(before);
        CheckEq(config.access_key, std::string{ "legacy-key-1279" }, "access key still readable by the agent");

        config.sensors_disk = false; // what a sensor-group directive does
        std::string error;
        Check(hsm::agent::WriteAgentConfig(dir.config().string(), config, error), "directive rewrite succeeds: " + error);
        const AgentConfig reparsed = ParseOk(ReadFileBytes(dir.config()));
        Check(!reparsed.sensors_disk, "rewritten flag persisted");
        CheckEq(reparsed.access_key, std::string{ "legacy-key-1279" }, "rewrite keeps the access key");
        std::error_code ec;
        Check(!std::filesystem::exists(dir.data() / "config.json.tmp", ec), "no config.json.tmp left behind");

        const DaclInfo rewritten = ReadDacl(dir.config());
        CheckOnlySystemAndAdmins(rewritten, "rewritten config.json");
        for (const auto& ace : rewritten.aces)
            Check((ace.flags & INHERITED_ACE) != 0, "rewritten config.json ACE for " + ace.sid + " is inherited from the hardened dir");
        CheckAdminOwned(dir.config(), "rewritten config.json");
    }

    // WriteAgentConfig must never write the key into a pre-existing config.json.tmp (trunc keeps that
    // file's owner + descriptor and the rename carries them onto config.json): it deletes the stale
    // file and creates a fresh one, or fails loudly when the stale file cannot be deleted. Runs
    // unelevated in a plain scratch dir: only the temp-file handling is under test here.
    void ConfigRewriteReplacesPlantedTempFile()
    {
        const auto dir = std::filesystem::temp_directory_path() / ("hsm_agent_planted_tmp_" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        std::filesystem::remove_all(dir, ec);
        std::filesystem::create_directories(dir);
        const auto config_path = dir / "config.json";
        const auto planted = dir / "config.json.tmp";

        AgentConfig config = ParseOk(kLegacyConfig);
        std::string error;
        Check(hsm::agent::WriteAgentConfig(config_path.string(), config, error), "initial write: " + error);

        // A planted temp file is replaced, not reused: its marker ACE must not reach config.json.
        PlantMarkedFile(planted);
        config.sensors_disk = false;
        Check(hsm::agent::WriteAgentConfig(config_path.string(), config, error), "rewrite over a planted temp file succeeds: " + error);
        Check(!HasAceFor(ReadDacl(config_path), kEveryoneSid), "config.json does not carry the planted temp file's descriptor");
        Check(!ParseOk(ReadFileBytes(config_path)).sensors_disk, "rewrite content landed");
        Check(!std::filesystem::exists(planted, ec), "no config.json.tmp left behind");

        // A stale temp file that cannot be deleted (held open without FILE_SHARE_DELETE) fails the
        // rewrite loudly and leaves config.json untouched.
        WriteFileBytes(planted, "planted");
        const std::string before = ReadFileBytes(config_path);
        HANDLE held = CreateFileW(planted.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        Check(held != INVALID_HANDLE_VALUE, "setup: hold the stale temp file open");
        config.sensors_disk = true;
        error.clear();
        Check(!hsm::agent::WriteAgentConfig(config_path.string(), config, error), "rewrite refuses an undeletable stale temp file");
        Check(error.find("stale temp config") != std::string::npos, "the refusal names the stale temp file: " + error);
        CheckEq(ReadFileBytes(config_path), before, "config.json untouched when the rewrite is refused");
        if (held != INVALID_HANDLE_VALUE)
            CloseHandle(held);

        std::filesystem::remove_all(dir, ec);
    }

    // A roll keeps the old lines under a name a module's folder is read for (.log), replaces the previous rolled
    // file and the name of agents before 0.10.0, and never empties a file it could not move away.
    void LogRollsToANameVectorReads()
    {
        const auto dir = std::filesystem::temp_directory_path() / ("hsm_agent_log_roll_" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        std::filesystem::remove_all(dir, ec);
        std::filesystem::create_directories(dir);
        const auto path = dir / "hsm-agent.log";
        const auto rolled = dir / "hsm-agent.1.log";
        WriteFileBytes(dir / "hsm-agent.log.1", "rolled by an older agent\n");
        {
            hsm::agent::FileLogger log(path.wstring(), hsm::collector::LogLevel::Info, 80);
            log.Write(hsm::collector::LogLevel::Info, "first line of the log, forty characters");
            // As Vector holds it: shared for deletion, so the file can be moved away.
            HANDLE held = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                      OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            Check(held != INVALID_HANDLE_VALUE, "setup: hold the log open as Vector does");
            log.Write(hsm::collector::LogLevel::Error, "second line of the log, forty character");
            Check(ReadFileBytes(rolled).find("first line") != std::string::npos, "the old lines are in hsm-agent.1.log");
            Check(ReadFileBytes(path).find("second line") != std::string::npos, "the new line is in hsm-agent.log");
            Check(ReadFileBytes(path).find("first line") == std::string::npos, "the log starts anew");
            Check(!std::filesystem::exists(dir / "hsm-agent.log.1", ec), "the rolled file of an older agent is gone");
            CloseHandle(held);

            log.Write(hsm::collector::LogLevel::Info, "third line of the log, forty characters");
            Check(ReadFileBytes(rolled).find("second line") != std::string::npos, "the next roll replaces the rolled file");

            held = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            Check(held != INVALID_HANDLE_VALUE, "setup: hold the log open without sharing its deletion");
            log.Write(hsm::collector::LogLevel::Info, "fourth line of the log, forty character");
            const std::string kept = ReadFileBytes(path);
            Check(kept.find("third line") != std::string::npos && kept.find("fourth line") != std::string::npos,
                  "a file that cannot be moved away is written on, not emptied");
            CloseHandle(held);
        }
        std::filesystem::remove_all(dir, ec);
    }

    // Owner + DACL of `path` as SDDL, to prove a refused call left the target untouched.
    std::string SecuritySddl(const std::filesystem::path& path)
    {
        PSECURITY_DESCRIPTOR sd = nullptr;
        std::string text;
        constexpr SECURITY_INFORMATION kWhat = OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
        if (GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, kWhat, nullptr, nullptr, nullptr, nullptr, &sd) == ERROR_SUCCESS)
        {
            LPSTR raw = nullptr;
            if (ConvertSecurityDescriptorToStringSecurityDescriptorA(sd, SDDL_REVISION_1, kWhat, &raw, nullptr))
            {
                text = raw;
                LocalFree(raw);
            }
            LocalFree(sd);
        }
        return text;
    }

    bool IsReparsePoint(const std::filesystem::path& path)
    {
        const DWORD attributes = GetFileAttributesW(path.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
    }

    // A directory junction needs no privilege (unlike a symlink), so this runs unelevated.
    bool MakeJunction(const std::filesystem::path& link, const std::filesystem::path& target)
    {
        const std::wstring command = L"mklink /J \"" + link.wstring() + L"\" \"" + target.wstring() + L"\" >nul";
        return _wsystem(command.c_str()) == 0 && IsReparsePoint(link);
    }

    bool MentionsReparsePoint(const std::vector<std::string>& errors)
    {
        for (const auto& error : errors)
            if (error.find("reparse point") != std::string::npos)
                return true;
        return false;
    }

    // A non-admin could pre-create the data dir or logs\ as a junction to a directory of their choice
    // (legacy dirs let Users create entries). Running as SYSTEM, the agent must refuse to retarget
    // owner + DACL through it: the call fails with a reparse-point error and the target is untouched.
    void DirAclRefusesReparsePoints()
    {
        const auto root = std::filesystem::temp_directory_path() / ("hsm_agent_reparse_" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        std::filesystem::remove_all(root, ec);
        const auto target = root / "victim";
        std::filesystem::create_directories(target, ec);
        const std::string target_before = SecuritySddl(target);
        Check(!target_before.empty(), "setup: target security descriptor readable");

        // 1. The helper itself, on a junction.
        const auto link = root / "link";
        Check(MakeJunction(link, target), "setup: mklink /J created a junction");
        std::string error;
        Check(!hsm::agent::ApplyAgentDirectoryDacl(link.wstring(), error), "ApplyAgentDirectoryDacl refuses a junction");
        Check(error.find("reparse point") != std::string::npos, "the refusal names the reparse point: " + error);
        CheckEq(SecuritySddl(target), target_before, "junction target's owner + DACL unchanged");
        Check(IsReparsePoint(link), "the junction itself is left in place");

        // 2. EnsureDirectories with the data dir itself planted as a junction: nothing is created or
        //    hardened behind it, and the refusal is reported.
        const auto program_data = root / "pd";
        std::filesystem::create_directories(program_data, ec);
        Check(MakeJunction(program_data / "HSM Agent", target), "setup: data dir planted as a junction");
        wchar_t* old = nullptr;
        std::size_t old_length = 0;
        const bool had_old = _wdupenv_s(&old, &old_length, L"ProgramData") == 0 && old != nullptr;
        const std::wstring old_value = had_old ? old : L"";
        free(old);
        _wputenv_s(L"ProgramData", program_data.c_str());
        hsm::agent::OverrideProgramDataDirForTests(program_data.wstring());

        std::vector<std::string> acl_errors;
        hsm::agent::EnsureDirectories(&acl_errors);
        CheckEq(acl_errors.size(), std::size_t{ 1 }, "one error: the refused data dir");
        Check(MentionsReparsePoint(acl_errors), "data-dir junction reported as a reparse point");
        Check(!std::filesystem::exists(target / "logs", ec), "logs\\ not created through the junction");
        CheckEq(SecuritySddl(target), target_before, "data-dir junction target unchanged");

        // 3. A real data dir whose logs\ was planted as a junction: the data dir is still hardened,
        //    logs\ is refused and its target untouched.
        RemoveDirectoryW((program_data / "HSM Agent").c_str()); // removes the junction, not the target
        std::filesystem::create_directories(program_data / "HSM Agent", ec);
        Check(MakeJunction(program_data / "HSM Agent" / "logs", target), "setup: logs\\ planted as a junction");
        acl_errors.clear();
        hsm::agent::EnsureDirectories(&acl_errors);
        Check(MentionsReparsePoint(acl_errors), "logs junction reported as a reparse point");
        CheckHardenedDirectory(program_data / "HSM Agent", "data dir next to a planted logs junction");
        CheckEq(SecuritySddl(target), target_before, "logs junction target unchanged");

        _wputenv_s(L"ProgramData", had_old ? old_value.c_str() : L"");
        hsm::agent::OverrideProgramDataDirForTests(L"");

        // Cleanup: re-grant the (owning) runner access to the hardened data dir, drop the junctions
        // without touching their target, then delete the scratch tree.
        std::vector<BYTE> me = CurrentUserSid();
        if (!me.empty())
            SetDacl(program_data / "HSM Agent", me, FILE_ALL_ACCESS, SET_ACCESS, PROTECTED_DACL_SECURITY_INFORMATION);
        RemoveDirectoryW((program_data / "HSM Agent" / "logs").c_str());
        RemoveDirectoryW(link.c_str());
        std::filesystem::remove_all(root, ec);
        if (ec)
            std::cerr << "  note: could not remove scratch dir " << root.string() << ": " << ec.message() << '\n';
    }

    // #2026: --update replaces the exe that runs it, which must be the binary the HSMAgent service
    // is registered with, wherever the agent is installed (#1812). A service installed from another
    // folder would go on running its own exe while the health gate passed on it, and the update would
    // be reported a success that never reached the service. The registered path is resolved the way
    // Windows starts the service (quotes, arguments, a path left unquoted), and compared as one
    // entry of one directory — the same file, in the same directory, under the same name — so that
    // another spelling of the installed exe is not mistaken for another, and a hard link to it is
    // not taken for it. What --update asks of it is ServiceBinaryIs; these are its parts and its
    // answers, checked against what CreateProcess starts for the same text.
    void ServiceBinaryPathNamesTheExe()
    {
        using hsm::agent::ExeOfServiceBinaryPath;
        using hsm::agent::SameFile;

        Check(ExeOfServiceBinaryPath(L"\"C:\\Program Files\\HSM Agent\\hsm-agent.exe\"") == L"C:\\Program Files\\HSM Agent\\hsm-agent.exe",
              "the installer quotes a path with spaces");
        Check(ExeOfServiceBinaryPath(L"\"D:\\Agents\\hsm-agent.exe\" --service") == L"D:\\Agents\\hsm-agent.exe",
              "the arguments after a quoted exe are not part of it");
        Check(ExeOfServiceBinaryPath(L"\"C:\\Program Files\\HSM Agent\\hsm-agent.exe") == L"C:\\Program Files\\HSM Agent\\hsm-agent.exe",
              "a quote that is never closed");

        const std::filesystem::path dir = std::filesystem::temp_directory_path() / ("hsm_agent_same_file_" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        std::filesystem::remove_all(dir, ec);
        std::filesystem::create_directories(dir, ec);
        const std::filesystem::path file = dir / "hsm-agent.exe";
        const std::filesystem::path other = dir / "other.exe";
        WriteFileBytes(file, "one");
        WriteFileBytes(other, "two");

        // Unquoted: Windows starts the first piece of the text that names a file, so the files are real.
        Check(ExeOfServiceBinaryPath(file.wstring() + L" --service") == file.wstring(),
              "the arguments after an unquoted exe are not part of it");
        Check(ExeOfServiceBinaryPath((dir / "hsm-agent").wstring() + L" --service") == file.wstring(),
              "an unquoted exe without its extension");
        Check(ExeOfServiceBinaryPath((dir / "HSM-AGENT.EXE").wstring() + L" -Service") == (dir / "HSM-AGENT.EXE").wstring(),
              "the file is found whatever the case, and the spelling is kept as registered");
        const std::wstring missing = (dir / "missing").wstring() + L" --service";
        Check(ExeOfServiceBinaryPath(missing) == missing, "a registration that names no file is handed back as it is");

        // A folder of the path with ".exe" in its own name.
        const std::filesystem::path nested = dir / "tools.exe.x";
        std::filesystem::create_directories(nested, ec);
        const std::filesystem::path nested_file = nested / "hsm-agent.exe";
        WriteFileBytes(nested_file, "one");
        Check(ExeOfServiceBinaryPath(nested_file.wstring() + L" -Service") == nested_file.wstring(),
              "an unquoted path is not cut at a \".exe\" inside a folder name");

        // Unquoted with spaces: the first piece that names a file is started, the shortest first.
        const std::filesystem::path spaced = dir / "Program Files" / "HSM Agent";
        std::filesystem::create_directories(spaced, ec);
        const std::filesystem::path spaced_file = spaced / "hsm-agent.exe";
        WriteFileBytes(spaced_file, "one");
        Check(ExeOfServiceBinaryPath(spaced_file.wstring()) == spaced_file.wstring(),
              "an unquoted path with spaces, with nothing shorter in the way");
        const std::filesystem::path rogue = dir / "Program.exe";
        WriteFileBytes(rogue, "three");
        Check(ExeOfServiceBinaryPath(spaced_file.wstring()) == rogue.wstring(),
              "a \"Program.exe\" next to it is what Windows starts: it is the one named");

        // A folder named like a shorter piece is not a file: Windows skips it.
        std::filesystem::remove(rogue);
        std::filesystem::create_directory(rogue, ec);
        Check(ExeOfServiceBinaryPath(spaced_file.wstring()) == spaced_file.wstring(), "a folder named like a shorter piece does not stop the search");
        const std::wstring folder_only = rogue.wstring() + L" x.exe";
        Check(ExeOfServiceBinaryPath(folder_only) == folder_only, "a folder names no file");
        std::filesystem::remove(rogue);

        Check(ExeOfServiceBinaryPath(L"\"" + (dir / "hsm-agent").wstring() + L"\" --service") == file.wstring(),
              "a quoted name without its extension: .exe is added, as Windows adds it");
        Check(ExeOfServiceBinaryPath(L"hsm-agent.exe --service") == L"hsm-agent.exe --service",
              "a bare name is not looked up here, whatever the current folder holds");

        const auto same = [&](const std::filesystem::path& spelling, const std::string& what) {
            Check(SameFile(file.wstring(), spelling.wstring()), what);
            Check(SameFile(spelling.wstring(), file.wstring()), what + " (the other way round)");
        };

        same(file, "a file is the same as itself");
        same(dir / "." / "hsm-agent.exe", "a dot segment is not another file");
        same(dir / L".." / dir.filename() / "hsm-agent.exe", "a path through the parent folder is the same file");

        // The 8.3 name of the folder, on a volume that has them.
        wchar_t short_path[MAX_PATH] = {};
        if (GetShortPathNameW(dir.c_str(), short_path, MAX_PATH) > 0 && std::wstring(short_path) != dir.wstring())
            same(std::filesystem::path(short_path) / "hsm-agent.exe", "the short name of the folder names the same file");
        else
            std::cout << "skipped: the temp folder's volume has no 8.3 names\n";

        Check(!SameFile(file.wstring(), other.wstring()), "another file is not the same");
        Check(!SameFile(file.wstring(), (dir / "missing.exe").wstring()), "a missing file is not the same as anything");
        Check(!SameFile((dir / "missing.exe").wstring(), (dir / "missing.exe").wstring()), "not even as itself");

        // The half of the decision that --update also applies to itself: is this exe the installed one?
        using hsm::agent::IsExe;
        using hsm::agent::IsFile;
        Check(IsFile(file.wstring()), "IsFile: a file");
        Check(!IsFile(dir.wstring()), "IsFile: a folder is not a file");
        Check(!IsFile((dir / "missing.exe").wstring()), "IsFile: nothing there is not a file");
        std::wstring slashed = file.wstring();
        for (auto& c : slashed)
            if (c == L'\\')
                c = L'/';
        Check(IsExe(file.wstring(), file.wstring()), "IsExe: the same path");
        Check(IsExe((dir / "." / "hsm-agent.exe").wstring(), file.wstring()), "the same path with a dot segment");
        Check(IsExe(slashed, file.wstring()), "the same path with forward slashes");
        Check(!IsExe(other.wstring(), file.wstring()), "another file is not it");
        Check(!IsExe(file.wstring().substr(2), file.wstring()), "a path without its drive is never taken for it");

        // The same file through another entry of the directory. --update renames the entry that the
        // exe running it names: a service registered with the other entry would go on starting the
        // old binary from it, under a health gate that passes on it. (A hard link needs no
        // elevation to make; checked on this machine: the file id is the same, the folder or the
        // name is not.)
        const std::filesystem::path elsewhere = dir / "elsewhere";
        std::filesystem::create_directories(elsewhere, ec);
        const std::filesystem::path linked_elsewhere = elsewhere / "hsm-agent.exe";
        Check(CreateHardLinkW(linked_elsewhere.c_str(), file.c_str(), nullptr) != FALSE, "setup: a hard link, in another folder");
        const std::filesystem::path linked_beside = dir / "agent-two.exe";
        Check(CreateHardLinkW(linked_beside.c_str(), file.c_str(), nullptr) != FALSE, "setup: a hard link, under another name");
        Check(SameFile(file.wstring(), linked_elsewhere.wstring()), "a hard link is the same file");
        Check(!IsExe(file.wstring(), linked_elsewhere.wstring()), "in another folder, it is not the same entry");
        Check(!IsExe(file.wstring(), linked_beside.wstring()), "under another name in the same folder, it is not either");
        Check(!IsExe(linked_elsewhere.wstring(), file.wstring()), "and not the other way round");

        // The folder of a path, for the two to be in the same one: the root of a drive keeps its
        // separator, since a bare "C:" is the current directory of the drive, not its root.
        using hsm::agent::DirectoryOfPath;
        Check(DirectoryOfPath(L"C:\\hsm-agent.exe") == L"C:\\", "the root of a drive");
        Check(DirectoryOfPath(L"C:/hsm-agent.exe") == L"C:\\", "the root of a drive, with a forward slash");
        Check(DirectoryOfPath(L"D:\\HSM Agent\\hsm-agent.exe") == L"D:\\HSM Agent", "a folder");
        Check(DirectoryOfPath(L"\\\\server\\share\\Agent\\hsm-agent.exe") == L"\\\\server\\share\\Agent", "a share");

        // Another spelling of the folder names the same entry: its 8.3 name, on a volume that has
        // them, and a junction to it.
        if (GetShortPathNameW(dir.c_str(), short_path, MAX_PATH) > 0 && std::wstring(short_path) != dir.wstring())
            Check(IsExe((std::filesystem::path(short_path) / "hsm-agent.exe").wstring(), file.wstring()),
                  "the short name of the folder names the same entry");
        else
            std::cout << "skipped: the temp folder's volume has no 8.3 names (for IsExe)\n";
        const std::filesystem::path junction = dir / "junction";
        if (MakeJunction(junction, dir))
        {
            Check(IsExe(file.wstring(), (junction / "hsm-agent.exe").wstring()), "the same entry through a junction to its folder");
            Check(IsExe((junction / "hsm-agent.exe").wstring(), file.wstring()), "and the other way round");
            RemoveDirectoryW(junction.c_str()); // removes the junction, not its target
        }
        else
        {
            std::cout << "skipped: a junction could not be made\n";
        }

        // A file symlink is the same file through another entry too. It needs elevation, or
        // Developer Mode: checked where it can be made.
        const std::filesystem::path sym_other_name = elsewhere / "agent-link.exe";
        if (CreateSymbolicLinkW(sym_other_name.c_str(), file.c_str(), SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE) != FALSE)
        {
            Check(SameFile(file.wstring(), sym_other_name.wstring()), "a file symlink is the same file");
            Check(!IsExe(file.wstring(), sym_other_name.wstring()), "under another name, it is not the same entry");
            const std::filesystem::path elsewhere_more = dir / "through-a-link";
            std::filesystem::create_directories(elsewhere_more, ec);
            const std::filesystem::path sym_same_name = elsewhere_more / "hsm-agent.exe";
            Check(CreateSymbolicLinkW(sym_same_name.c_str(), file.c_str(), SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE) != FALSE,
                  "setup: a file symlink under the same name, in another folder");
            Check(!IsExe(file.wstring(), sym_same_name.wstring()), "under the same name in another folder, it is not either");
            DeleteFileW(sym_other_name.c_str());
            DeleteFileW(sym_same_name.c_str());
        }
        else
        {
            std::cout << "skipped: a file symlink could not be made (unelevated)\n";
        }

        // The decision of --update: is the service registered with the installed exe, `file`?
        using hsm::agent::ServiceBinaryIs;
        Check(ServiceBinaryIs(L"\"" + file.wstring() + L"\"", file.wstring()), "the same path in quotes");
        Check(ServiceBinaryIs(L"\"" + file.wstring() + L"\" --service", file.wstring()), "with arguments after it");
        Check(ServiceBinaryIs(file.wstring() + L" --service", file.wstring()), "unquoted, with arguments");
        Check(ServiceBinaryIs(L"\"" + (dir / "hsm-agent").wstring() + L"\" --service", file.wstring()), "without the extension");
        Check(ServiceBinaryIs(L"\"" + slashed + L"\"", file.wstring()), "with forward slashes");
        Check(!ServiceBinaryIs(L"\"" + other.wstring() + L"\" --service", file.wstring()),
              "another file of the same folder: it is that one the service runs");

        // Not fully qualified: the service finds it through the search path of its own account. The
        // current folder holds the installed exe here, as it does when --update is run from it.
        wchar_t previous_directory[MAX_PATH] = {};
        const DWORD previous_length = GetCurrentDirectoryW(MAX_PATH, previous_directory);
        SetCurrentDirectoryW(dir.c_str());
        Check(!ServiceBinaryIs(L"hsm-agent.exe --service", file.wstring()), "a bare name is never the installed exe");
        Check(!ServiceBinaryIs(L"\"hsm-agent.exe\"", file.wstring()), "not in quotes either");
        Check(!ServiceBinaryIs(file.wstring().substr(2), file.wstring()), "not a path without its drive");
        if (previous_length != 0 && previous_length < MAX_PATH)
            SetCurrentDirectoryW(previous_directory);

        std::filesystem::remove_all(dir, ec);
    }

    // #2033: the agent's own requests to its server never travel in plain text, whatever scheme
    // server.address names — the Key header, the manifest and the binary are on them. A plain TCP
    // listener stands in for the server: what reaches it must open with a TLS handshake, from a
    // session that verifies the certificate and from one that would accept any.
    void ServerHttpSpeaksTlsOnly()
    {
        using hsm::agent::HttpGet;
        using hsm::agent::ParseServerUrl;
        using hsm::agent::WinHttpSession;

        const auto http = ParseServerUrl("http://hsm.example/install", 443);
        const auto https = ParseServerUrl("https://hsm.example/install", 443);
        Check(http.ok && http.host == "hsm.example" && http.port == 443, "an http:// address is the same server, host and port");
        Check(https.ok && https.host == "hsm.example" && https.port == 443, "as an https:// one");
        Check(ParseServerUrl("https://hsm.example:44330/x", 443).host == "hsm.example" && ParseServerUrl("https://hsm.example:44330/x", 443).port == 443 &&
                  ParseServerUrl("https://[::1]:8443", 443).host == "[::1]" && ParseServerUrl("https://[::1]", 443).host == "[::1]",
              "the config's port always, a port written into the address dropped as the collector's endpoint builder drops it; a bracketed IPv6 literal keeps its colons");
        Check(ParseServerUrl("hsm.example", 8443).port == 8443,
              "the config's port, where the address names none");
        Check(!ParseServerUrl("https://", 443).ok, "no host, no server");

        WSADATA wsa = {};
        struct Winsock
        {
            ~Winsock() { WSACleanup(); }
        } winsock;
        Check(WSAStartup(MAKEWORD(2, 2), &wsa) == 0, "Winsock starts");

        for (const bool allow_untrusted : { false, true })
        {
            const std::string run = allow_untrusted ? "a session that accepts any certificate: " : "";

            // A listener of its own for each session: nothing of the previous one waits in its queue.
            const SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            struct CloseSocket
            {
                SOCKET socket;
                ~CloseSocket() { closesocket(socket); }
            } close_listener{ listener };
            sockaddr_in address = {};
            address.sin_family = AF_INET;
            address.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            const int bound = bind(listener, reinterpret_cast<const sockaddr*>(&address), sizeof(address));
            Check(bound == 0 && listen(listener, 4) == 0, run + "a plain listener binds 127.0.0.1");
            int address_size = sizeof(address);
            getsockname(listener, reinterpret_cast<sockaddr*>(&address), &address_size);
            const int port = ntohs(address.sin_port);

            std::vector<unsigned char> received;
            std::thread server([&] {
                // Every connection gets the same fatal alert, a retry included: no handshake is ever
                // completed, and the client gives up at once. Once the first bytes are in, a moment
                // without a new connection ends the wait.
                for (;;)
                {
                    fd_set readable;
                    FD_ZERO(&readable);
                    FD_SET(listener, &readable);
                    const bool first = received.empty();
                    timeval wait{ first ? 5 : 0, first ? 0 : 300000 };
                    if (select(0, &readable, nullptr, nullptr, &wait) <= 0)
                        return;
                    const SOCKET client = accept(listener, nullptr, nullptr);
                    if (client == INVALID_SOCKET)
                        return;
                    CloseSocket close_client{ client };
                    DWORD timeout_ms = 5000;
                    setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeout_ms), sizeof(timeout_ms));
                    unsigned char bytes[1024];
                    const int count = recv(client, reinterpret_cast<char*>(bytes), sizeof(bytes), 0);
                    if (count <= 0)
                        continue; // a connection opened and never used
                    if (first)
                        received.assign(bytes, bytes + count);
                    const unsigned char alert[] = { 0x15, 0x03, 0x03, 0x00, 0x02, 0x02, 0x28 };
                    send(client, reinterpret_cast<const char*>(alert), sizeof(alert), 0);
                }
            });

            WinHttpSession sess("127.0.0.1", port, allow_untrusted, WINHTTP_ACCESS_TYPE_NO_PROXY);
            std::vector<char> body;
            const int status = HttpGet(sess, L"/tls-only-probe", L"", body, nullptr, nullptr, 5000);
            server.join();

            Check(status == 0, run + "no HTTP answer comes from a plain listener");
            Check(received.size() >= 3 && received[0] == 0x16 && received[1] == 0x03, run + "what arrives opens with a TLS handshake record (0x16, 0x03)");
            const std::string request_line = "GET /tls-only-probe";
            Check(std::search(received.begin(), received.end(), request_line.begin(), request_line.end()) == received.end(),
                  run + "and the request is not there in clear text");
        }
    }

    // #1812: the update files live next to the running exe, wherever the service was installed (a
    // 64-bit service under "Program Files (x86)" staged its update in "Program Files" before).
    std::wstring RunningExeForTest()
    {
        std::wstring path(MAX_PATH, L'\0');
        const DWORD length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
        path.resize(length);
        return path;
    }

    void UpdatePathsFollowRunningExe()
    {
        const std::wstring exe = RunningExeForTest();
        const std::wstring dir = exe.substr(0, exe.find_last_of(L"\\/"));
        const std::string narrow_dir = std::filesystem::path(dir).string();

        // A %ProgramFiles% that names some other folder must not matter.
        wchar_t* old_value = nullptr;
        std::size_t old_len = 0;
        _wdupenv_s(&old_value, &old_len, L"ProgramFiles");
        _wputenv_s(L"ProgramFiles", L"C:\\Somewhere Else");

        CheckEq(std::filesystem::path(hsm::agent::NewExePath()).string(), narrow_dir + "\\hsm-agent.new.exe", "staged exe next to the running exe");
        CheckEq(std::filesystem::path(hsm::agent::OldExePath()).string(), narrow_dir + "\\hsm-agent.old.exe", "previous exe next to the running exe");

        _wputenv_s(L"ProgramFiles", old_value != nullptr ? old_value : L"");
        std::free(old_value);

        // The derivation itself, for the install folder of the bug report.
        const auto x86 = hsm::agent::UpdateFilesFor(L"C:\\Program Files (x86)\\HSM Agent\\hsm-agent.exe");
        Check(x86.dir == L"C:\\Program Files (x86)\\HSM Agent", "x86 install dir");
        Check(x86.exe == L"C:\\Program Files (x86)\\HSM Agent\\hsm-agent.exe", "x86 exe");
        Check(x86.new_exe == L"C:\\Program Files (x86)\\HSM Agent\\hsm-agent.new.exe", "x86 staged exe");
        Check(x86.old_exe == L"C:\\Program Files (x86)\\HSM Agent\\hsm-agent.old.exe", "x86 previous exe");
        Check(hsm::agent::UpdateFilesFor(L"hsm-agent.exe").exe.empty(), "a bare file name has no install dir");
        Check(hsm::agent::UpdateFilesFor(L"").new_exe.empty(), "an unresolved exe has no update files");
    }

    // #2026: a start of the agent removes what an update leaves behind. What --update still holds
    // must survive that: the staged file is held without sharing until the service has stopped, so
    // a service started meanwhile — the SCM's recovery, a --restart-service helper — cannot take the
    // binary from between the stop and the swap.
    void UpdateStartRemovesWhatIsNotHeld()
    {
        ScratchDir dir{ "start" };
        const std::wstring staged = (dir.path / "hsm-agent.new.exe").wstring();
        const std::wstring previous = (dir.path / "hsm-agent.old.exe").wstring();
        WriteText(staged, "new");
        WriteText(previous, "old");

        // Held as --update holds its staged file: without sharing.
        const HANDLE held = CreateFileW(staged.c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        Check(held != INVALID_HANDLE_VALUE, "setup: the staged file, held without sharing");
        Check(!hsm::agent::RemoveUpdateFile(staged), "a held staged file is not removed");
        Check(std::filesystem::exists(staged), "and is where it was");
        CloseHandle(held);

        Check(hsm::agent::RemoveUpdateFile(staged), "let go of, it goes");
        Check(!std::filesystem::exists(staged), "and is gone");
        Check(hsm::agent::RemoveUpdateFile(previous), "the previous binary goes when asked");
        Check(!hsm::agent::RemoveUpdateFile(previous) && !hsm::agent::RemoveUpdateFile((dir.path / "missing.exe").wstring()),
              "nothing there: nothing removed");
    }

    // The registration is read from the real SCM, with the call that asks for its size first: a
    // reader that took that call for a failure made --check-update and --update refuse always (error
    // 122). The service is one every Windows has, and it is only looked at.
    void UpdateReadsARealServiceRegistration()
    {
        SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
        Check(scm != nullptr, "the SCM is opened");
        if (scm == nullptr)
            return;

        SC_HANDLE svc = OpenServiceW(scm, L"EventLog", SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
        Check(svc != nullptr, "the EventLog service is opened");
        if (svc == nullptr)
        {
            CloseServiceHandle(scm);
            return;
        }

        hsm::agent::ServiceRegistration registration;
        CheckEq(hsm::agent::ReadServiceRegistration(svc, registration), DWORD(ERROR_SUCCESS), "a service's registration is read");
        Check(!registration.binary_path.empty(), "and names a binary");
        Check(registration.start_type <= SERVICE_DISABLED, "and a start type that is one");

        // Behind the seam: a service registered with another binary than this exe is told apart from
        // one whose registration cannot be read.
        const std::wstring mine = RunningExeForTest();
        CheckEq(int(hsm::agent::ScmServiceControlFor(svc, {})->RunsExe(mine)), int(hsm::agent::ServiceBinaryMatch::Different),
                "another service runs another binary");

        SC_HANDLE status_only = OpenServiceW(scm, L"EventLog", SERVICE_QUERY_STATUS);
        Check(status_only != nullptr, "the EventLog service is opened without the right to read its registration");
        if (status_only != nullptr)
        {
            CheckEq(hsm::agent::ReadServiceRegistration(status_only, registration), DWORD(ERROR_ACCESS_DENIED),
                    "a handle without SERVICE_QUERY_CONFIG reads nothing");
            CheckEq(int(hsm::agent::ScmServiceControlFor(status_only, {})->RunsExe(mine)), int(hsm::agent::ServiceBinaryMatch::Unknown),
                    "what cannot be read is not another binary");
            CloseServiceHandle(status_only);
        }

        Check(hsm::agent::ReadServiceRegistration(nullptr, registration) != ERROR_SUCCESS, "a handle that is no service's reads nothing");

        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }

    // Whether this process's token holds a privilege, and whether it is switched on then.
    bool TokenHolds(const wchar_t* name, bool& enabled)
    {
        enabled = false;
        HANDLE token = nullptr;
        LUID luid = {};
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token) || !LookupPrivilegeValueW(nullptr, name, &luid))
            return false;
        bool held = false;
        DWORD size = 0;
        GetTokenInformation(token, TokenPrivileges, nullptr, 0, &size); // no buffer: asks for the size
        std::vector<BYTE> buffer(size);
        if (size != 0 && GetTokenInformation(token, TokenPrivileges, buffer.data(), size, &size))
        {
            const auto* privileges = reinterpret_cast<const TOKEN_PRIVILEGES*>(buffer.data());
            for (DWORD i = 0; i < privileges->PrivilegeCount; ++i)
            {
                const LUID& theirs = privileges->Privileges[i].Luid;
                if (theirs.LowPart == luid.LowPart && theirs.HighPart == luid.HighPart)
                {
                    held = true;
                    enabled = (privileges->Privileges[i].Attributes & SE_PRIVILEGE_ENABLED) != 0;
                }
            }
        }
        CloseHandle(token);
        return held;
    }

    // --update asks the service's process for a right with a privilege switched on for one call
    // (ScopedPrivilege). One every token keeps off stands in for SeDebugPrivilege, which only an
    // elevated token holds; one an administrator's token does not hold is what a token without the
    // privilege is told by.
    void UpdatePrivilegeIsSwitchedOnForAMoment()
    {
        bool before = true;
        if (!TokenHolds(L"SeIncreaseWorkingSetPrivilege", before) || before)
        {
            std::cout << "  this token holds no privilege that is off\n";
            g_skipped = true;
            return;
        }

        {
            const hsm::agent::ScopedPrivilege scope(L"SeIncreaseWorkingSetPrivilege");
            Check(scope.switched(), "a privilege the token holds is switched on: error " + std::to_string(scope.error()));
            bool now = false;
            TokenHolds(L"SeIncreaseWorkingSetPrivilege", now);
            Check(now, "and the token says so while the scope lives");
            {
                // Off for a moment in there: what a token that has it on from the start needs.
                const hsm::agent::ScopedPrivilege off(L"SeIncreaseWorkingSetPrivilege", false);
                Check(off.switched(), "and switched off: error " + std::to_string(off.error()));
                TokenHolds(L"SeIncreaseWorkingSetPrivilege", now);
                Check(!now, "and the token says so while that lives");
            }
            TokenHolds(L"SeIncreaseWorkingSetPrivilege", now);
            Check(now, "and on again once that is gone, as the outer one asked");
        }
        bool after = true;
        TokenHolds(L"SeIncreaseWorkingSetPrivilege", after);
        Check(!after, "and it is off again once the scope is gone");

        const bool tcb = TokenHolds(L"SeTcbPrivilege", before);
        const hsm::agent::ScopedPrivilege none(L"SeTcbPrivilege");
        CheckEq(none.switched(), tcb, "a privilege the token does not hold is not switched on");
        if (!tcb)
            CheckEq(none.error(), DWORD(ERROR_NOT_ALL_ASSIGNED), "and says so");
    }

    // The PR's tenth review found the service's process asked for two rights in one open, as the
    // administrator who ran --update: the service runs as LocalSystem, and whether its process grants
    // that account the right to wait for it or to end it is the machine's to say. A process whose
    // DACL grants nothing stands in for it — this very process, for the moment. The right is asked for
    // plainly, then once with SeDebugPrivilege: a token that holds it gets the handle, and the
    // privilege is off again afterwards; a token without it is refused, with the error to say so.
    void UpdateProcessTheDaclRefusesIsOpenedByPrivilege()
    {
        // A process that is none is refused for another reason than access.
        DWORD error = ERROR_SUCCESS;
        Check(hsm::agent::OpenServiceProcess(0, PROCESS_TERMINATE, error) == nullptr, "no process, no handle");
        CheckEq(error, DWORD(ERROR_INVALID_PARAMETER), "and that is the error");

        bool debug_on = false;
        const bool holds_debug = TokenHolds(L"SeDebugPrivilege", debug_on);

        // A token can have SeDebugPrivilege switched on from the start — the CI runner's does — and
        // then opens whatever the DACL says. For the case here it is switched off, and back on after.
        std::unique_ptr<hsm::agent::ScopedPrivilege> debug_off;
        if (holds_debug && debug_on)
        {
            debug_off = std::make_unique<hsm::agent::ScopedPrivilege>(L"SeDebugPrivilege", false);
            TokenHolds(L"SeDebugPrivilege", debug_on);
            Check(!debug_on, "setup: SeDebugPrivilege is switched off for this case");
        }

        const DWORD pid = GetCurrentProcessId();
        // What the process grants is had without any privilege.
        const HANDLE had = hsm::agent::OpenServiceProcess(pid, PROCESS_TERMINATE, error);
        CheckEq(error, DWORD(ERROR_SUCCESS), "a right the process grants is had plainly");
        if (had == nullptr)
        {
            std::cout << "  this token cannot open its own process to begin with\n";
            g_skipped = true;
            return;
        }
        CloseHandle(had);

        // The DACL as it is, put back whatever comes.
        PACL original = nullptr;
        PSECURITY_DESCRIPTOR descriptor = nullptr;
        const DWORD read = GetSecurityInfo(GetCurrentProcess(), SE_KERNEL_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &original,
                                           nullptr, &descriptor);
        CheckEq(read, DWORD(ERROR_SUCCESS), "setup: the DACL of this process is read");
        if (read != ERROR_SUCCESS)
            return;
        struct Restore
        {
            PACL dacl;
            PSECURITY_DESCRIPTOR descriptor;
            DWORD Now()
            {
                const DWORD code = SetSecurityInfo(GetCurrentProcess(), SE_KERNEL_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, dacl, nullptr);
                LocalFree(descriptor);
                descriptor = nullptr;
                return code;
            }
            ~Restore()
            {
                if (descriptor != nullptr)
                    Now();
            }
        } restore{ original, descriptor };

        BYTE empty[sizeof(ACL)] = {};
        InitializeAcl(reinterpret_cast<ACL*>(empty), sizeof(empty), ACL_REVISION);
        CheckEq(SetSecurityInfo(GetCurrentProcess(), SE_KERNEL_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr,
                                reinterpret_cast<ACL*>(empty), nullptr),
                DWORD(ERROR_SUCCESS), "setup: a DACL with no ACE is put on this process");

        const HANDLE plain = OpenProcess(PROCESS_TERMINATE, FALSE, pid);
        const bool plainly = plain != nullptr;
        if (plain != nullptr)
            CloseHandle(plain);
        if (plainly)
        {
            std::cout << "  this token's process is opened whatever its DACL says, with SeDebugPrivilege off or absent\n";
            g_skipped = true;
            return;
        }

        const HANDLE opened = hsm::agent::OpenServiceProcess(pid, PROCESS_TERMINATE, error);
        if (holds_debug)
        {
            Check(opened != nullptr, "a right the DACL refuses is opened with SeDebugPrivilege, which this token holds: error " +
                                         std::to_string(error));
        }
        else
        {
            Check(opened == nullptr, "a token without SeDebugPrivilege is refused the right");
            CheckEq(error, DWORD(ERROR_ACCESS_DENIED), "and the error says how");
        }
        if (opened != nullptr)
            CloseHandle(opened);

        // The privilege was on for that call alone: asked for plainly again, the right is refused as before.
        const HANDLE again = OpenProcess(PROCESS_TERMINATE, FALSE, pid);
        Check(again == nullptr, "the privilege is not left on");
        if (again != nullptr)
            CloseHandle(again);

        CheckEq(restore.Now(), DWORD(ERROR_SUCCESS), "the DACL is put back");
        const HANDLE back = OpenProcess(PROCESS_TERMINATE, FALSE, pid);
        Check(back != nullptr, "and the right is had plainly again, as to begin with");
        if (back != nullptr)
            CloseHandle(back);

        // As it was, where it was switched off above.
        if (debug_off)
        {
            debug_off.reset();
            TokenHolds(L"SeDebugPrivilege", debug_on);
            Check(debug_on, "SeDebugPrivilege is back on, as the token had it");
        }
    }

    // One --update at a time on a machine (UpdateLock). The PR's eleventh review found nothing to
    // keep two apart: a second one, staging its binary while the first is in its health gate, would
    // stop the service under that gate, and a good version be rolled back. The lock is a file of
    // the data directory, which admits only SYSTEM and Administrators (#1279): a name any user
    // could make — as a mutex in Global\ can be, without a privilege — would let one unprivileged
    // account hold it forever and refuse every update. Here it is taken in the temp directory,
    // where every token may write, so no precondition is needed.
    void UpdateOneUpdateAtATime()
    {
        const std::wstring lock = (std::filesystem::temp_directory_path() /
                                   ("hsm_agent_update_lock_" + std::to_string(GetCurrentProcessId()) + ".lock"))
                                      .wstring();
        {
            const hsm::agent::UpdateLock first(lock);
            Check(first.state() == hsm::agent::UpdateLock::State::Taken, "the update's lock is taken: error " + std::to_string(first.error()));
            const hsm::agent::UpdateLock second(lock);
            Check(second.state() == hsm::agent::UpdateLock::State::HeldByAnother, "and one taken meanwhile is another update's");
        }
        Check(!std::filesystem::exists(lock), "nothing is left at the name once the update has let go");
        const hsm::agent::UpdateLock again(lock);
        Check(again.state() == hsm::agent::UpdateLock::State::Taken, "let go of, it is taken again");

        // A directory that is not there: NotTaken, with the error of the open — not HeldByAnother,
        // which would be read as another --update running.
        const std::wstring nowhere = (std::filesystem::temp_directory_path() /
                                      ("hsm_agent_update_lock_absent_" + std::to_string(GetCurrentProcessId())) / "update.lock")
                                         .wstring();
        const hsm::agent::UpdateLock missing(nowhere);
        Check(missing.state() == hsm::agent::UpdateLock::State::NotTaken, "a lock whose directory is not there is not taken");
        CheckEq(missing.error(), DWORD(ERROR_PATH_NOT_FOUND), "and the error is the open's: the path is not found");
        Check(!std::filesystem::exists(nowhere), "and nothing was created on the way");
    }

    // --- What stands between the server and the binary --update installs (#2026) -------------------
    // The checks themselves, as they are: what a later change to them would get past CI otherwise.

    void UpdateManifestCarriesAVersionAndAHash()
    {
        using hsm::agent::ParseVersionManifest;
        hsm::agent::Offered offered;
        Check(ParseVersionManifest(R"({ "version": "0.6.9", "sha256": "AbC=" })", offered), "a manifest with both");
        CheckEq(offered.version, std::string("0.6.9"), "the version");
        CheckEq(offered.sha256, std::string("AbC="), "the SHA-256");
        Check(ParseVersionManifest(R"({"sha256":"d","version":"1.2.3","updateEnabled":true})", offered) && offered.version == "1.2.3" &&
                  offered.sha256 == "d",
              "the fields in another order, and another field beside them");

        // Both there and both said: a SHA-256 that is not in the manifest is not one.
        Check(!ParseVersionManifest(R"({ "version": "0.6.9" })", offered), "no SHA-256");
        Check(!ParseVersionManifest(R"({ "sha256": "AbC=" })", offered), "no version");
        Check(!ParseVersionManifest(R"({ "version": "0.6.9", "sha256": "" })", offered), "an empty SHA-256");
        Check(!ParseVersionManifest(R"({ "version": "", "sha256": "AbC=" })", offered), "an empty version");
        Check(!ParseVersionManifest(R"({ "version": "0.6.9", "sha256": 123 })", offered), "a SHA-256 that is not a string");
        Check(!ParseVersionManifest("", offered), "no answer at all");
        Check(!ParseVersionManifest("<html>a proxy's page</html>", offered), "not a manifest");
    }

    void UpdateCertificateIsCheckedUnlessAccepted()
    {
        using hsm::agent::SkipsCertificateChecks;
        using hsm::agent::UntrustedCertificate;
        AgentConfig config;
        for (const bool config_allows : { false, true })
        {
            config.allow_untrusted_certificate = config_allows;
            // --update without --allow-untrusted verifies the server's certificate whatever the
            // config says: the hash the binary is checked against comes over that connection.
            Check(!SkipsCertificateChecks(config, UntrustedCertificate::Refused), "Refused never skips the checks");
            CheckEq(SkipsCertificateChecks(config, UntrustedCertificate::AsTheConfigSays), config_allows, "as the config says, and only so");
        }
    }

    void UpdateStagedBinaryIsHashedAndRemovedOnAMismatch()
    {
        ScratchDir dir{ "stage" };
        const std::filesystem::path file = dir.path / "hsm-agent.new.exe";
        const std::wstring path = file.wstring();
        hsm::agent::StagedFile staged;
        std::string error;
        const std::vector<char> download{ 'a', 'b', 'c' };
        const std::string abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"; // SHA-256("abc")

        Check(hsm::agent::StageDownloaded(download, abc, path, staged, error), "a download whose SHA-256 is the manifest's is staged: " + error);
        Check(staged.handle != INVALID_HANDLE_VALUE, "and held");
        // Held without sharing: nothing else opens it, not to read.
        const HANDLE other = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        Check(other == INVALID_HANDLE_VALUE, "held open without sharing while it is staged");
        if (other != INVALID_HANDLE_VALUE)
            CloseHandle(other);
        staged.Reset();
        CheckEq(ReadText(file), std::string("abc"), "let go, it is what was downloaded");
        std::filesystem::remove(file);

        // Larger than one read of the hash: the whole file is hashed, chunk after chunk.
        // (SHA-256 of a million 'a'.)
        const std::vector<char> million(1000000, 'a');
        Check(hsm::agent::StageDownloaded(million, "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", path, staged, error),
              "a download of many chunks is hashed whole: " + error);
        staged.Reset();
        std::filesystem::remove(file);

        // Another hash than the manifest's: refused, and nothing is left to swap in.
        const std::string other_hash(64, '0');
        Check(!hsm::agent::StageDownloaded(download, other_hash, path, staged, error), "another SHA-256 is refused");
        Check(error.find("SHA-256 mismatch") != std::string::npos && error.find(abc) != std::string::npos, "the message says both hashes: " + error);
        Check(staged.handle == INVALID_HANDLE_VALUE, "nothing is held");
        Check(!std::filesystem::exists(file), "and nothing is left staged");

        // An empty download, and a place the file cannot be written to.
        Check(!hsm::agent::StageDownloaded({}, abc, path, staged, error) && !std::filesystem::exists(file), "an empty download is refused");
        const std::wstring nowhere = (dir.path / "no such folder" / "hsm-agent.new.exe").wstring();
        Check(!hsm::agent::StageDownloaded(download, abc, nowhere, staged, error) && staged.handle == INVALID_HANDLE_VALUE,
              "a file that cannot be written is refused: " + error);
    }

    // --- The stop / swap / start / health gate / rollback of --update (#2026), on a temp dir -----
    // A scripted service stands in for the SCM: never a real one.

    // Scripted stand-in for the SCM. Each call pops the next scripted answer (the last one repeats)
    // and is counted; TryStart also notes which binary was in place, so a test can tell which
    // version the service was started on.
    class FakeService final : public hsm::agent::ServiceControl
    {
    public:
        explicit FakeService(std::filesystem::path exe) : exe_(std::move(exe)) {}

        DWORD state = SERVICE_RUNNING;                      // what State() says before the stop ...
        DWORD state_later = SERVICE_STOPPED;                // ... and after the update's tries to start something: it
                                                            // stopped it by then, unless the test says else
        std::vector<bool> stop_answers{ true };
        std::vector<DWORD> start_answers{ ERROR_SUCCESS };  // ERROR_SUCCESS: started by this call;
                                                            // ERROR_SERVICE_ALREADY_RUNNING: something else had it running
        std::vector<bool> running_answers{ true };
        std::vector<hsm::agent::ServiceBinaryMatch> binary_answers{ hsm::agent::ServiceBinaryMatch::Same };
        std::function<void()> at_gate; // called as the gate is waited for: what happens meanwhile, on the machine

        int state_calls = 0, stop_calls = 0, start_calls = 0, running_calls = 0, runs_exe_calls = 0;
        std::vector<std::string> started_on; // content of the exe at each TryStart()

        DWORD State() override { return state_calls++ == 0 ? state : state_later; }
        bool Stop(unsigned) override { return Next(stop_answers, stop_calls++); }
        DWORD TryStart() override
        {
            started_on.push_back(ReadText(exe_));
            return Next(start_answers, start_calls++);
        }
        bool WaitUntilRunning(unsigned) override
        {
            if (at_gate)
                at_gate();
            return Next(running_answers, running_calls++);
        }
        hsm::agent::ServiceBinaryMatch RunsExe(const std::wstring&) override
        {
            const std::size_t i = static_cast<std::size_t>(runs_exe_calls++);
            return binary_answers[i < binary_answers.size() ? i : binary_answers.size() - 1];
        }

    private:
        template <class T>
        static T Next(const std::vector<T>& answers, int index)
        {
            if (answers.empty())
                return T{};
            return answers[static_cast<std::size_t>(index) < answers.size() ? static_cast<std::size_t>(index) : answers.size() - 1];
        }

        std::filesystem::path exe_;
    };

    // An install dir with hsm-agent.exe ("old") and, unless said otherwise, a staged
    // hsm-agent.new.exe ("new"); what the update said is kept.
    struct ApplyFixture
    {
        ScratchDir dir{ "apply" };
        hsm::agent::UpdateFiles files;
        std::vector<std::string> said, errors;
        hsm::agent::ApplyHooks hooks;
        int released = 0;

        explicit ApplyFixture(bool staged = true)
        {
            files = hsm::agent::UpdateFilesFor((dir.path / "hsm-agent.exe").wstring());
            WriteText(files.exe, "old");
            if (staged)
                WriteText(files.new_exe, "new");
            hooks.log = [this](bool error, const std::string& message) {
                if (error)
                    errors.push_back(message);
                else
                    said.push_back(message);
            };
            hooks.release_staged = [this] { ++released; };
        }

        int Apply(FakeService& service) { return hsm::agent::ApplyStagedUpdate(files, service, { "0.6.7", "0.6.8" }, hooks); }
        std::string Exe() const { return ReadText(files.exe); }
        bool Has(const std::wstring& path) const { return std::filesystem::exists(path); }
        bool Said(const char* what, bool as_error = false) const
        {
            for (const auto& message : as_error ? errors : said)
                if (message.find(what) != std::string::npos)
                    return true;
            return false;
        }
    };

    void ApplyUpdateSwapsAndStartsTheNewBinary()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        CheckEq(fx.Apply(service), 0, "update applied");
        CheckEq(fx.Exe(), std::string("new"), "new binary in place");
        CheckEq(ReadText(fx.files.old_exe), std::string("old"), "previous binary kept as hsm-agent.old.exe");
        Check(!fx.Has(fx.files.new_exe), "nothing left staged");
        CheckEq(fx.released, 1, "the staged file was let go of, once");
        CheckEq(service.stop_calls, 1, "stopped once, for the swap");
        CheckEq(service.start_calls, 1, "started once");
        CheckEq(service.started_on.front(), std::string("new"), "started on the new binary");
        CheckEq(fx.errors.size(), std::size_t{ 0 }, "no errors");
    }

    void ApplyUpdateNothingStagedChangesNothing()
    {
        ApplyFixture fx(/*staged=*/false);
        FakeService service(fx.files.exe);
        CheckEq(fx.Apply(service), 1, "nothing to apply");
        CheckEq(fx.Exe(), std::string("old"), "binary untouched");
        Check(!fx.Has(fx.files.old_exe), "no rename happened");
        CheckEq(service.stop_calls, 0, "the service is not stopped for nothing");
        CheckEq(service.start_calls, 0, "nor started");
    }

    void ApplyUpdateServiceNotStoppedKeepsBinary()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.stop_answers = { false };
        CheckEq(fx.Apply(service), 1, "abandoned");
        CheckEq(fx.Exe(), std::string("old"), "binary untouched");
        Check(!fx.Has(fx.files.new_exe), "staged exe discarded");
        Check(!fx.Has(fx.files.old_exe), "no rename happened");
        CheckEq(service.start_calls, 0, "a service that would not stop is left as it is: it may still be stopping");
    }

    void ApplyUpdateRenameFailureStartsOldBinary()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        {
            // Hold hsm-agent.exe open without FILE_SHARE_DELETE: it cannot be renamed.
            HANDLE lock = CreateFileW(fx.files.exe.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            Check(lock != INVALID_HANDLE_VALUE, "setup: exe locked");
            CheckEq(fx.Apply(service), 1, "rename failure reported");
            CloseHandle(lock);
        }
        CheckEq(fx.Exe(), std::string("old"), "old binary in place");
        Check(!fx.Has(fx.files.new_exe), "staged exe discarded");
        CheckEq(service.start_calls, 1, "the service is started again");
        CheckEq(service.started_on.front(), std::string("old"), "on the old binary");
        Check(!fx.errors.empty(), "the failure is logged");
    }

    void ApplyUpdateFailedStartRollsBack()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.start_answers = { ERROR_SERVICE_REQUEST_TIMEOUT, ERROR_SUCCESS }; // the new binary does not start, the previous one does
        CheckEq(fx.Apply(service), 2, "rolled back");
        CheckEq(fx.Exe(), std::string("old"), "rolled back to the old binary");
        Check(!fx.Has(fx.files.new_exe), "the failed binary is removed");
        Check(!fx.Has(fx.files.old_exe), "nothing left as hsm-agent.old.exe");
        CheckEq(service.start_calls, 2, "started twice: new, then old");
        CheckEq(service.started_on.back(), std::string("old"), "the service ends on the old binary");
        Check(fx.Said("rolled back to 0.6.7", true), "says what happened, and to which version");
    }

    void ApplyUpdateHealthGateRollsBack()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.running_answers = { false, true }; // the new binary never reaches RUNNING
        CheckEq(fx.Apply(service), 2, "rolled back");
        CheckEq(service.stop_calls, 2, "stopped for the swap, then the new version for the rollback");
        CheckEq(fx.Exe(), std::string("old"), "rolled back to the old binary");
        Check(!fx.Has(fx.files.new_exe), "the failed binary is removed");
        CheckEq(service.started_on.back(), std::string("old"), "the service ends on the old binary");
    }

    void ApplyUpdateRetriesStartAfterRollback()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        // The new binary fails the gate; the previous one needs two tries (it did not come up within
        // the gate at the first) before it runs.
        service.running_answers = { false, false, true };
        CheckEq(fx.Apply(service), 2, "rolled back in the end");
        CheckEq(service.start_calls, 3, "new once, old twice");
        CheckEq(service.stop_calls, 3, "for the swap, the new version, and the old one's first try");
        CheckEq(service.started_on.back(), std::string("old"), "the service ends on the old binary");
    }

    void ApplyUpdatePreviousVersionNotRunningIsNotRolledBack()
    {
        // 2 promises an orchestrator that the machine is as it was. When the previous version does
        // not run in the end, it is 1.
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.running_answers = { false }; // neither the new version nor the previous one comes up
        CheckEq(fx.Apply(service), 1, "not 2: the previous version does not run again");
        CheckEq(service.start_calls, 4, "new once, the previous one three times");
        Check(fx.Said("start it by hand", true), "the operator is told to start the service by hand");
    }

    void ApplyUpdatePreviousVersionStillStartingIsSaidSo()
    {
        // The previous version is left starting after its last try: it is the version the
        // administrator had, and it may still come up. What the machine is left like is read again
        // for the message: "start it by hand" would end in "already running".
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.running_answers = { false };
        service.state_later = SERVICE_START_PENDING;
        CheckEq(fx.Apply(service), 1, "not 2: the previous version does not run");
        Check(fx.Said("it is still starting", true), "says that the service is still starting");
        Check(!fx.Said("it is stopped, start it by hand", true), "and not that it is stopped");
    }

    void ApplyUpdateUnreadableStateChangesNothing()
    {
        // Which the service was — running, or stopped — decides what the update must leave it like.
        // A state that cannot be read (State() answers 0) is not taken for "running": that would
        // have a service that was stopped started by the rollback and left running.
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.state = 0;
        CheckEq(fx.Apply(service), 1, "refused");
        CheckEq(fx.Exe(), std::string("old"), "binary untouched");
        Check(!fx.Has(fx.files.new_exe), "the staged file is discarded");
        CheckEq(fx.released, 1, "and let go of, as the swap would let go of it");
        CheckEq(service.stop_calls + service.start_calls, 0, "the service is neither stopped nor started");
        Check(fx.Said("cannot read the state of the HSMAgent service", true), "says why");
    }

    void ApplyUpdateRefusesAnotherBinary()
    {
        // A copy of the exe somewhere else (a --console run, one taken from a bundle) must not swap
        // its own folder and report the service updated. The service is left alone.
        using hsm::agent::ServiceBinaryMatch;
        {
            ApplyFixture fx;
            FakeService service(fx.files.exe);
            service.binary_answers = { ServiceBinaryMatch::Different };
            CheckEq(fx.Apply(service), 1, "refused");
            CheckEq(fx.Exe(), std::string("old"), "binary untouched");
            Check(!fx.Has(fx.files.new_exe), "staged exe discarded");
            Check(!fx.Has(fx.files.old_exe), "no rename happened");
            CheckEq(service.stop_calls, 0, "does not stop a service it cannot update");
            CheckEq(service.start_calls, 0, "nor start one");
        }

        // A check that cannot tell is not taken for a yes.
        {
            ApplyFixture fx;
            FakeService service(fx.files.exe);
            service.binary_answers = { ServiceBinaryMatch::Unknown };
            CheckEq(fx.Apply(service), 1, "refused");
            CheckEq(fx.Exe(), std::string("old"), "binary untouched");
            Check(!fx.Has(fx.files.new_exe), "staged exe discarded");
            CheckEq(service.stop_calls, 0, "nothing is stopped");
        }
    }

    void ApplyUpdateUnstoppableNewBinaryIsNotReportedAsRolledBack()
    {
        // The new version cannot be stopped: the previous binary is put back for the next start, and
        // nothing is started — a start would change nothing next to the one that refuses the stop,
        // and claim the previous version runs.
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.running_answers = { false };
        service.stop_answers = { true, false }; // the stop for the swap, then the one the new version refuses
        CheckEq(fx.Apply(service), 1, "not 2");
        CheckEq(service.start_calls, 1, "only the new version was started");
        CheckEq(fx.Exe(), std::string("old"), "the previous binary is back for the next start");
        Check(fx.Said("may still be running", true), "the log says the new version may still be running");
    }

    // Something else holds the name hsm-agent.new.exe when the rollback comes: it took it once the
    // staged file was let go of and renamed away. The failed binary cannot go back under that name
    // then. It is overwritten by the previous one — the removal it would get — and the update does
    // not report it as left behind; what is at that name is not the update's to describe.
    void ApplyUpdateFailedBinaryThatCannotBeMovedAsideIsOverwritten()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.running_answers = { false, true }; // the new version fails its gate, the previous one passes
        HANDLE squatter = INVALID_HANDLE_VALUE;    // a file something else keeps at the staged name
        service.at_gate = [&] {
            if (squatter != INVALID_HANDLE_VALUE)
                return;
            WriteText(fx.files.new_exe, "someone else's");
            squatter = CreateFileW(fx.files.new_exe.c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        };
        const int code = fx.Apply(service);
        if (squatter != INVALID_HANDLE_VALUE)
            CloseHandle(squatter);

        Check(squatter != INVALID_HANDLE_VALUE, "setup: the staged name was taken and held during the gate");
        CheckEq(code, 2, "rolled back, and the previous version started again");
        CheckEq(fx.Exe(), std::string("old"), "the previous binary is back as hsm-agent.exe");
        Check(!fx.Has(fx.files.old_exe), "and gone from hsm-agent.old.exe");
        CheckEq(ReadText(fx.files.new_exe), std::string("someone else's"), "the file that took the staged name is where it was");
        Check(!fx.Said("could not be removed", true), "and the update does not say the failed binary stayed behind");
        Check(service.started_on.size() == 2 && service.started_on[0] == "new" && service.started_on[1] == "old",
              "started on the new binary, then on the previous one");
    }

    void ApplyUpdateStoppedBeforeIsStoppedAgain()
    {
        // The gate has to start the service. One that was stopped before the update is stopped again:
        // the update leaves the machine as its administrator had it.
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.state = SERVICE_STOPPED;
        CheckEq(fx.Apply(service), 0, "update applied");
        CheckEq(fx.Exe(), std::string("new"), "new binary in place");
        CheckEq(service.start_calls, 1, "started once, for the gate");
        CheckEq(service.stop_calls, 2, "asked to stop before the swap (it was already) and again after the gate");
        Check(fx.Said("stopped before the update"), "says why it stops the service it just started");
    }

    void ApplyUpdateRollbackOnAStoppedServiceStartsNothing()
    {
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.state = SERVICE_STOPPED;
        service.running_answers = { false, true };
        CheckEq(fx.Apply(service), 2, "rolled back, and that is all");
        CheckEq(fx.Exe(), std::string("old"), "the previous binary is back");
        CheckEq(service.start_calls, 1, "only the new version was started: the service was stopped before");
        Check(!fx.Has(fx.files.new_exe), "the refused binary is removed: nothing runs it");
    }

    void ApplyUpdateStartedAgainBySomethingElseIsRestarted()
    {
        // Between the stop and the start, something else started the service (a restart helper, the
        // SCM's recovery), on whichever binary was in place at that moment. What runs is not known
        // to be the new binary: it is stopped, and started once more by the update.
        ApplyFixture fx;
        FakeService service(fx.files.exe);
        service.start_answers = { ERROR_SERVICE_ALREADY_RUNNING, ERROR_SUCCESS };
        CheckEq(fx.Apply(service), 0, "update applied");
        CheckEq(service.stop_calls, 2, "stopped for the swap, and once more what something else started");
        CheckEq(service.start_calls, 2, "taken for running once, then started by the update");
        CheckEq(service.started_on.back(), std::string("new"), "and it is the new binary that runs");
        Check(fx.Said("started again by something else"), "says what it saw");
    }
#endif // _WIN32

    const std::map<std::string, std::function<void()>>& Tests()
    {
        static const std::map<std::string, std::function<void()>> tests = {
            { "agent_config_minimal_applies_defaults", MinimalConfigAppliesDefaults },
            { "agent_config_full_maps_every_field", FullConfigMapsEveryField },
            { "agent_config_rejects_blank_access_key", BlankAccessKeyIsRejected },
            { "agent_config_rejects_missing_address", MissingAddressIsRejected },
            { "agent_config_rejects_bad_port", BadPortIsRejected },
            { "agent_config_rejects_unknown_transport", UnknownTransportIsRejected },
            { "agent_config_rejects_malformed_json", MalformedJsonIsRejected },
            { "agent_config_rejects_wrong_typed_field", WrongTypedFieldIsRejected },
            { "agent_config_ignores_unknown_fields", UnknownFieldsAreIgnored },
            { "agent_config_decodes_string_escapes", StringEscapesDecode },
            { "agent_config_write_read_roundtrip", WriteReadRoundTrip },
            { "agent_topcpu_config_parses_and_defaults", TopCpuConfigParsesAndDefaults },
            { "agent_topcpu_rejects_bad_config", TopCpuRejectsBadConfig },
            { "agent_product_logs_config_is_off_by_default", ProductLogsConfigIsOffByDefault },
            { "agent_config_retired_update_section_loads", RetiredUpdateSectionLoads },
            { "agent_update_version_judged_with_and_without_downgrade", UpdateVersionJudgedWithAndWithoutDowngrade },
            { "agent_sensor_group_flag_maps_names", SensorGroupFlagMapsNames },
            { "agent_launch_hint_message_guides_the_operator", LaunchHintMessageGuidesTheOperator },
            { "agent_retired_port_names_only_the_old_two", RetiredPortNamesOnlyTheOldTwo },
            { "agent_retired_port_verdict_follows_the_probes", RetiredPortVerdictFollowsTheProbes },
            { "agent_retired_port_notices_name_the_fix", RetiredPortNoticesNameTheFix },
            { "agent_retired_port_watcher_confirms_and_throttles", RetiredPortWatcherConfirmsAndThrottles },
            { "agent_retired_port_move_keeps_the_file_as_it_is_now", RetiredPortMoveKeepsTheFileAsItIsNow },
            { "agent_install_exit_code_keeps_vector_failures_apart", InstallExitCodeKeepsVectorFailuresApart },
#ifdef _WIN32
            { "agent_dir_acl_is_protected_system_and_admins_only", DirAclIsProtectedSystemAndAdminsOnly },
            { "agent_dir_acl_admin_reads_and_rewrites_config", DirAclAdminReadsAndRewritesConfig },
            { "agent_config_rewrite_replaces_planted_temp_file", ConfigRewriteReplacesPlantedTempFile },
            { "agent_log_rolls_to_a_name_vector_reads", LogRollsToANameVectorReads },
            { "agent_dir_acl_refuses_reparse_points", DirAclRefusesReparsePoints },
            { "agent_service_binary_path_names_the_exe", ServiceBinaryPathNamesTheExe },
            { "agent_server_http_speaks_tls_only", ServerHttpSpeaksTlsOnly },
            { "agent_update_paths_follow_running_exe", UpdatePathsFollowRunningExe },
            { "agent_update_start_removes_what_is_not_held", UpdateStartRemovesWhatIsNotHeld },
            { "agent_update_reads_a_real_service_registration", UpdateReadsARealServiceRegistration },
            { "agent_update_privilege_is_switched_on_for_a_moment", UpdatePrivilegeIsSwitchedOnForAMoment },
            { "agent_update_process_the_dacl_refuses_is_opened_by_privilege", UpdateProcessTheDaclRefusesIsOpenedByPrivilege },
            { "agent_update_one_update_at_a_time", UpdateOneUpdateAtATime },
            { "agent_update_manifest_needs_a_version_and_a_hash", UpdateManifestCarriesAVersionAndAHash },
            { "agent_update_certificate_is_checked_unless_accepted", UpdateCertificateIsCheckedUnlessAccepted },
            { "agent_update_staged_binary_is_hashed_and_removed_on_a_mismatch", UpdateStagedBinaryIsHashedAndRemovedOnAMismatch },
            { "agent_apply_update_swaps_and_starts_the_new_binary", ApplyUpdateSwapsAndStartsTheNewBinary },
            { "agent_apply_update_nothing_staged_changes_nothing", ApplyUpdateNothingStagedChangesNothing },
            { "agent_apply_update_service_not_stopped_keeps_binary", ApplyUpdateServiceNotStoppedKeepsBinary },
            { "agent_apply_update_rename_failure_starts_old_binary", ApplyUpdateRenameFailureStartsOldBinary },
            { "agent_apply_update_failed_start_rolls_back", ApplyUpdateFailedStartRollsBack },
            { "agent_apply_update_health_gate_rolls_back", ApplyUpdateHealthGateRollsBack },
            { "agent_apply_update_retries_start_after_rollback", ApplyUpdateRetriesStartAfterRollback },
            { "agent_apply_update_previous_version_not_running_is_not_rolled_back", ApplyUpdatePreviousVersionNotRunningIsNotRolledBack },
            { "agent_apply_update_previous_version_still_starting_is_said_so", ApplyUpdatePreviousVersionStillStartingIsSaidSo },
            { "agent_apply_update_unreadable_state_changes_nothing", ApplyUpdateUnreadableStateChangesNothing },
            { "agent_apply_update_refuses_another_binary", ApplyUpdateRefusesAnotherBinary },
            { "agent_apply_update_unstoppable_new_binary_is_not_reported_as_rolled_back", ApplyUpdateUnstoppableNewBinaryIsNotReportedAsRolledBack },
            { "agent_apply_update_failed_binary_that_cannot_be_moved_aside_is_overwritten", ApplyUpdateFailedBinaryThatCannotBeMovedAsideIsOverwritten },
            { "agent_apply_update_stopped_before_is_stopped_again", ApplyUpdateStoppedBeforeIsStoppedAgain },
            { "agent_apply_update_rollback_on_a_stopped_service_starts_nothing", ApplyUpdateRollbackOnAStoppedServiceStartsNothing },
            { "agent_apply_update_started_again_by_something_else_is_restarted", ApplyUpdateStartedAgainBySomethingElseIsRestarted },
#endif
        };
        return tests;
    }
} // namespace

int main(int argc, char** argv)
{
    if (argc < 2)
    {
        std::cerr << "usage: hsm_agent_tests <test_name>\n";
        for (const auto& test : Tests())
            std::cerr << "  " << test.first << '\n';
        return 2;
    }

    const std::string name = argv[1];
    const auto& tests = Tests();
    const auto it = tests.find(name);
    if (it == tests.end())
    {
        std::cerr << "unknown test: " << name << '\n';
        return 2;
    }

    it->second();
    if (g_failures != 0)
    {
        std::cerr << name << ": " << g_failures << " check(s) failed\n";
        return 1;
    }
    if (g_skipped)
    {
        std::cout << name << ": skipped\n";
        return 77;
    }
    std::cout << name << ": ok\n";
    return 0;
}
