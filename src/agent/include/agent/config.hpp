#pragma once

/// @file
/// @brief HSM Agent configuration: the `config.json` schema, its parser, and the file loader.
///
/// The config is the ONLY per-install input. The signed `hsm-agent.exe` is byte-identical across all
/// downloads; everything machine/product-specific (server address, access key, identity, sensor
/// groups) lives here so the PE is never patched (Authenticode invariant, epic #1167).
///
/// This translation unit is platform-agnostic (no collector / Win32 includes) so the parser can be
/// unit-tested on every CI lane. `"auto"` computer-name resolution and the mapping onto
/// CollectorOptions happen in the Windows runtime (agent_runtime.cpp).

#include <string>

namespace hsm::agent
{
    /// The fully-parsed agent configuration. Every field has a sensible default so a minimal
    /// `{ "server": { "address": "...", "accessKey": "..." } }` already monitors the whole host.
    struct AgentConfig
    {
        // server.*
        std::string server_address; ///< required, non-blank
        int port = 443;              ///< HSM server port
        std::string access_key;     ///< required, non-blank
        bool allow_untrusted_certificate = false;
        /// How the collector talks to the server: "session" (one WebSocket to the collector session
        /// endpoint, the default since 0.6.0; nothing is sent over the HTTP routes) or "http"
        /// (a request per batch, for a server without sessions or a proxy without WebSockets).
        std::string transport = "session";

        bool UsesSession() const { return transport == "session"; }

        // identity.*
        std::string computer_name = "auto"; ///< "auto"/empty → resolved to the machine name at runtime
        std::string module = "HSM Agent";

        // sensors.* group gates (default: monitor everything host-level)
        bool sensors_computer = true;
        bool sensors_system = true;
        bool sensors_disk = true;
        bool sensors_network = true;
        bool sensors_module = true;
        bool sensors_process = false; ///< per-process sensors are opt-in

        // periods.*
        int collect_period_ms = 0; ///< 0 → collector default (15000)

        // topCpu.* — periodic "top processes by CPU" sensors (issue #1175). Opt-in. Each tick the
        // agent samples per-process CPU, aggregates by exe name, and posts the CPU% of the busiest
        // names (in the top `count` AND >= `min_percent`) to `Top CPU processes/<exe>` Double sensors.
        // Names that don't qualify a given tick get no value → natural gaps in their series.
        // NOTE: these defaults are mirrored server-side in AgentInstallerBundle.BuildConfigJson (the
        // download bundle's topCpu block) — keep the two in sync when changing them.
        bool top_cpu_enabled = false;
        int top_cpu_period_ms = 60000;     ///< sampling/post interval; must be > 0
        double top_cpu_min_percent = 1.0;  ///< skip anything below this %CPU (of the whole machine)
        int top_cpu_count = 10;            ///< how many of the busiest names to post per tick

        // module-sensor product version
        std::string product_version = "1.0.0.0";

        /// True once `computer_name` should be replaced by the resolved machine name.
        bool ComputerNameIsAuto() const;
    };

    /// Parse `config.json` text into `out`. Returns false and fills `error` with a human-readable
    /// message on malformed JSON, a wrong-typed field, or a blank required field (address/accessKey).
    /// On success `out` is fully populated (defaults applied for absent fields).
    bool ParseAgentConfig(const std::string& json_text, AgentConfig& out, std::string& error);

    /// Read `path` and parse it. Returns false and fills `error` if the file cannot be opened or the
    /// content fails `ParseAgentConfig`.
    bool LoadAgentConfig(const std::string& path, AgentConfig& out, std::string& error);

    /// Serialize `config` back to `path` in config.json format. Called when a sensor-enable/disable
    /// server directive arrives so the change persists to the next start (the service restarts right
    /// away; a console run applies it the next time it starts, #1773).
    bool WriteAgentConfig(const std::string& path, const AgentConfig& config, std::string& error);

    /// Map a sensor-group directive name ("computer"/"system"/"disk"/"network"/"module"/"process")
    /// to the AgentConfig flag it toggles, or nullptr for an unknown group. Single source of truth
    /// shared by the runtime directive handler (#1198) and its unit test, so the name↔field mapping
    /// can never silently drift.
    bool AgentConfig::* SensorGroupFlag(const std::string& group);

    /// How a changed sensor group (#1198) takes effect once it is saved.
    enum class SensorGroupApply
    {
        RestartService, ///< the service: spawn the --restart-service helper and stop
        NextStart,      ///< a foreground run: keep running; the saved change applies on its next start
    };

    /// Where a sensor-group directive is saved, and how it then takes effect (#1773).
    struct SensorGroupDirectivePlan
    {
        std::wstring persist_path; ///< the config.json to rewrite; empty when this run has none
        SensorGroupApply apply = SensorGroupApply::NextStart;
    };

    /// The choice the runtime directive handler makes. `run_config_path` is the config.json this run
    /// was loaded from (the `--config` file, or the default path when none was given); `is_service` is
    /// true only for the SCM-started service. The change is saved to the file the run was loaded from
    /// and nowhere else, so a console test run with `--config` never rewrites the installed service's
    /// `%ProgramData%\HSM Agent\config.json`; and only the service restarts itself to apply it, a
    /// console run neither stops nor bounces the installed service.
    SensorGroupDirectivePlan PlanSensorGroupDirective(const std::wstring& run_config_path, bool is_service);
} // namespace hsm::agent
