#include "agent/agent_runtime.hpp"

#include "agent/retired_port.hpp"

#ifdef _WIN32
#include "agent/apply_update.hpp"
#include "agent/config.hpp"
#include "agent/paths.hpp"
#include "agent/server_http.hpp"
#endif

#include <chrono>
#include <exception>
#include <filesystem>
#include <utility>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace hsm::agent
{
    namespace hc = hsm::collector;

#ifdef _WIN32
    namespace
    {
        // Short timeouts: the probe runs on the runtime's main thread between two waits for the stop
        // signal, so a black-holed port must not hold a service stop for long. They apply per phase
        // (resolve, connect, send, receive) and the connect one per resolved address, so one probe of a
        // black-holed dual-stack host can still take about twice this; a stop that arrives meanwhile
        // waits for that one probe only (the runtime skips the second).
        constexpr int kProbeTimeoutMs = 2000;

        // True when an HSM Sensor API answers on `port` of the configured server host: a
        // `GET /api/sensors/testConnection` there returns 200 within a few seconds, over https (as the
        // agent's collector sends, even for an `http://` address) and under the config's certificate
        // policy, without a proxy (the collector's transport does not use the WinHTTP one), and
        // whether that answer carries the `X-Hsm-Server` marker that only an HSM server's
        // testConnection sets. Used by the retired-port check (#1655). `port` always wins over a port
        // written into `server.address`, the way the collector's endpoint builder treats it.
        PortAnswer ProbeServerPort(const AgentConfig& config, int port)
        {
            const ServerUrl url = ParseServerUrl(config.server_address, port);
            if (!url.ok)
                return PortAnswer::Nothing;

            // `url.port` is `port` (ParseServerUrl drops a port written into server.address, as the
            // collector's endpoint builder does), and the question here is about the port the
            // collector is using.
            //
            // Over TLS whatever scheme server.address names, as the collector sends its data (the
            // agent never enables its plaintext transport, so MakeEndpoints, allow_plaintext = false,
            // sends an "http://" address over https as well): HttpGet speaks TLS only. A plain-HTTP
            // probe would get a 400 from the server's TLS listener and call a working server unreachable.
            // No WinHTTP proxy: the collector's libcurl transport ignores the machine-wide WinHTTP proxy
            // (netsh winhttp), so a probe through it could see a different network than the data does
            // (a proxy that only lets CONNECT through to 443 would make a working 44330 look dead).
            // Not matched: libcurl does follow HTTPS_PROXY / ALL_PROXY from the service's environment,
            // and this probe does not. On such a host the probe goes direct while the data goes through
            // that proxy; the two-checks-in-a-row rule and the hourly notices are what is left.
            WinHttpSession sess(url.host, port, config.allow_untrusted_certificate, WINHTTP_ACCESS_TYPE_NO_PROXY);
            if (!sess.Valid())
                return PortAnswer::Nothing;

            std::vector<char> body;
            std::wstring marker_name = Utf8ToWide(kServerMarkerHeader); // retired_port.hpp
            std::string marker;
            const int status = HttpGet(sess, L"/api/sensors/testConnection", L"", body, &marker_name, &marker, kProbeTimeoutMs);
            if (status != 200)
                return PortAnswer::Nothing;
            // Exactly the value the server sends. A "not a stranger" check, not authentication: any
            // service on 443 of that host can send it (see kServerMarkerHeader).
            return marker == kServerMarkerValue ? PortAnswer::HsmServer : PortAnswer::Unidentified;
        }
    } // namespace
#endif

    AgentRuntime::AgentRuntime(AgentConfig config, LogFn log)
        : config_(std::move(config)), log_(std::move(log))
    {
    }

    void AgentRuntime::Log(hc::LogLevel level, const std::string& message) const
    {
        if (log_)
            log_(level, message);
    }

    std::string AgentRuntime::ResolveComputerName() const
    {
        if (!config_.ComputerNameIsAuto())
            return config_.computer_name;

#ifdef _WIN32
        // Physical DNS host name matches what the .NET collector reports for the local machine.
        wchar_t buffer[256];
        DWORD size = static_cast<DWORD>(std::size(buffer));
        if (GetComputerNameExW(ComputerNamePhysicalDnsHostname, buffer, &size) && size > 0)
        {
            const int needed = WideCharToMultiByte(CP_UTF8, 0, buffer, static_cast<int>(size), nullptr, 0, nullptr, nullptr);
            if (needed > 0)
            {
                std::string utf8(static_cast<std::size_t>(needed), '\0');
                WideCharToMultiByte(CP_UTF8, 0, buffer, static_cast<int>(size), utf8.data(), needed, nullptr, nullptr);
                return utf8;
            }
        }
#endif
        // Fall back to an empty name (the collector omits an empty computer segment).
        return std::string{};
    }

    hc::CollectorOptions AgentRuntime::BuildOptions() const
    {
        hc::CollectorOptions options;
        options.access_key = config_.access_key;
        options.server_address = config_.server_address;
        options.port = config_.port;
        options.module = config_.module;
        options.computer_name = ResolveComputerName();
        options.allow_untrusted_server_certificate = config_.allow_untrusted_certificate;
        if (config_.collect_period_ms > 0)
            options.package_collect_period_ms = config_.collect_period_ms;
        return options;
    }

    void AgentRuntime::WaitForStop()
    {
        std::unique_lock<std::mutex> lock(mutex_);
        cv_.wait(lock, [this] { return stop_requested_; });
    }

    void AgentRuntime::SetServiceConfigPath(std::wstring path)
    {
        service_config_path_ = std::move(path);
    }

    void AgentRuntime::SetConsoleConfigPath(std::wstring path)
    {
        console_config_path_ = std::move(path);
    }

    bool AgentRuntime::StopRequested()
    {
        std::lock_guard<std::mutex> lock(mutex_);
        return stop_requested_;
    }

    void AgentRuntime::WaitForStopWatchingRetiredPort()
    {
#ifdef _WIN32
        // The schedule, the confirmation and the throttling are decided by NextRetiredPortStep
        // (retired_port.cpp, unit-tested); this loop runs the probes and carries out the step.
        const bool can_move = !service_config_path_.empty();
        RetiredPortWatchState state;
        std::chrono::milliseconds delay = kRetiredPortFirstCheckDelay;

        for (;;)
        {
            {
                std::unique_lock<std::mutex> lock(mutex_);
                if (cv_.wait_for(lock, delay, [this] { return stop_requested_; }))
                    return;
            }

            const RetiredPortVerdict verdict = JudgeRetiredPort(config_.port, [this](int port) {
                // A stop that arrived during the previous probe ends the check without another one.
                if (StopRequested())
                    return PortAnswer::Nothing;
                return ProbeServerPort(config_, port);
            });
            if (StopRequested())
                return;

            const RetiredPortStep step = NextRetiredPortStep(state, verdict, can_move);
            delay = step.next_delay;

            switch (step.action)
            {
            case RetiredPortAction::Wait:
                continue;
            case RetiredPortAction::ReportUnreachable:
                Log(hc::LogLevel::Error, RetiredPortUnreachableNotice(config_.port, can_move));
                continue;
            case RetiredPortAction::ReportUnrecognised:
                Log(hc::LogLevel::Error, RetiredPortUnrecognisedNotice(config_.port));
                continue;
            case RetiredPortAction::ReportManualMove:
                // A foreground run: report, do not touch the file or the service.
                Log(hc::LogLevel::Error, RetiredPortManualMoveNotice(config_.port));
                continue;
            case RetiredPortAction::Move:
                break;
            }

            // Same persist-then-restart sequence as a sensor-group directive: the collector's endpoint
            // is built once at Start, so the new port needs a fresh process, and config_ itself is
            // left alone: the directive handler (on the collector's thread) reads its strings too, so
            // it is never reassigned as a whole. The file is read back and only the port changes, and
            // only while it still names the address and port that were probed (MoveConfigToStandardPort).
            //
            // The directive handler (collector thread) also writes config.json from a copy of
            // config_, and nothing serializes the two writers. They cannot overlap: a directive
            // arrives in the response to a data POST, or (server.transport = session, #1660 step 5)
            // as a push on the collector session, which is a connection to the same port; and the
            // move happens only after the configured port stopped answering on two checks in a
            // row, so no POST through it, no session on it, and no directive, can be in flight.
            // Revisit this if a directive can ever arrive another way.
            std::string cfg_err;
            MoveOutcome outcome = MoveOutcome::Failed;
            try
            {
                // The narrow conversion throws for a path the active code page cannot represent.
                outcome = MoveConfigToStandardPort(std::filesystem::path(service_config_path_).string(),
                                                   config_.server_address, config_.port, cfg_err);
            }
            catch (const std::exception& ex)
            {
                cfg_err = ex.what();
            }
            if (outcome == MoveOutcome::ChangedSinceStart)
            {
                if (step.failure_notice_due)
                    Log(hc::LogLevel::Error, RetiredPortChangedSinceStartNotice(config_.port));
                continue;
            }
            if (outcome != MoveOutcome::Moved)
            {
                if (step.failure_notice_due)
                    Log(hc::LogLevel::Error,
                        RetiredPortManualMoveNotice(config_.port) +
                            " (The agent could not rewrite config.json itself: " + cfg_err + ")");
                continue;
            }

            if (!SpawnRestartService())
            {
                if (step.failure_notice_due)
                    Log(hc::LogLevel::Error,
                        "config: server.port " + std::to_string(config_.port) +
                            " no longer answers; config.json now says \"port\": 443, but the restart helper could"
                            " not be started. Restart the HSMAgent service to apply.");
                continue;
            }

            Log(hc::LogLevel::Info, RetiredPortSwitchNotice(config_.port));
            RequestStop();
            return;
        }
#else
        WaitForStop();
#endif
    }

    void AgentRuntime::RequestStop()
    {
        {
            std::lock_guard<std::mutex> lock(mutex_);
            stop_requested_ = true;
        }
        cv_.notify_all();
    }

    int AgentRuntime::Run(const std::function<void()>& on_started)
    {
        try
        {
#ifdef _WIN32
            // A staged hsm-agent.new.exe of an update that never got to its swap goes now that this
            // version runs. One that --update still holds, without sharing, is left where it is: a
            // service started meanwhile cannot take the binary from between the stop and the swap
            // (RemoveUpdateFile, tested). The previous binary (hsm-agent.old.exe) goes once this run
            // has reported RUNNING, below.
            RemoveUpdateFile(NewExePath());
#endif

            hc::CollectorOptions opts = BuildOptions();

#ifdef _WIN32
            // X-Agent-Version: how the server tells an agent that acts on directives from an ordinary
            // collector (#1198); only the former is sent any.
            opts.extra_request_headers.push_back({"X-Agent-Version", HSM_AGENT_VERSION});

            // Handle server directives delivered via data-POST response headers (#1198), or pushed
            // on the collector session when server.transport is "session" (#1660 step 5).
            opts.on_server_directive = [this](const std::string& verb, const std::string& payload)
            {
                if (verb == "sensor-disable" || verb == "sensor-enable")
                {
                    const bool enable = (verb == "sensor-enable");
                    const std::string& group = payload;
                    bool AgentConfig::* member = SensorGroupFlag(group);
                    if (member == nullptr)
                    {
                        Log(hc::LogLevel::Error, "directive: unknown sensor group '" + group + "'");
                        return;
                    }

                    // The server re-sends the full desired state (all six groups) on EVERY data POST,
                    // delivered as separate headers processed one-by-one. Act only when THIS group
                    // actually changes — checked against the live config_, which we update in place
                    // below so a second changed group in the SAME response accumulates instead of
                    // clobbering the first. Unchanged groups return here (no restart loop).
                    if (config_.*member == enable)
                        return;

                    // Persist a copy with this one flag flipped. config_ itself is only ever bool-mutated
                    // (below, after a successful write), never whole-struct reassigned: the runtime
                    // thread reads its std::string members in the retired-port watcher, so a
                    // string-reallocating assign here would be a data race / use-after-free.
                    AgentConfig updated = config_;
                    updated.*member = enable;

                    // Save to the file this run was loaded from, never to the default path on behalf
                    // of a --config run, and restart only the service (#1773, PlanSensorGroupDirective).
                    const bool is_service = !service_config_path_.empty();
                    const SensorGroupDirectivePlan plan =
                        PlanSensorGroupDirective(is_service ? service_config_path_ : console_config_path_, is_service);
                    const std::string what = "directive: " + verb + ":" + group;

                    if (plan.persist_path.empty())
                    {
                        // No config file to save to. Record the flag so the server's re-sent state
                        // does not repeat this notice on every push.
                        config_.*member = enable;
                        Log(hc::LogLevel::Error, what + " — not saved: this run has no config file; change config.json and restart to apply");
                        return;
                    }

                    std::string cfg_err;
                    std::string cfg_path_log;
                    bool written = false;
                    try
                    {
                        const std::filesystem::path cfg_path(plan.persist_path);
                        const auto u8 = cfg_path.u8string();
                        cfg_path_log.assign(u8.begin(), u8.end());
                        // The narrow conversion throws for a path the active code page cannot represent.
                        written = WriteAgentConfig(cfg_path.string(), updated, cfg_err);
                    }
                    catch (const std::exception& ex)
                    {
                        cfg_err = ex.what();
                    }

                    if (plan.apply == SensorGroupApply::NextStart)
                    {
                        // A foreground run: never stop, never touch the installed service. Record the
                        // flag either way, so the server's re-sent state (every data POST) is quiet
                        // after this one notice instead of rewriting the file and logging again.
                        config_.*member = enable;
                        if (written)
                            Log(hc::LogLevel::Info,
                                what + " — saved to " + cfg_path_log +
                                    "; a console run keeps running, the change applies on its next start");
                        else
                            Log(hc::LogLevel::Error,
                                what + " — could not save it to " + cfg_path_log + ": " + cfg_err +
                                    "; a console run keeps running without it");
                        return;
                    }

                    if (!written)
                    {
                        // Persist failed — do NOT restart and do NOT touch config_: a restart would
                        // reload the unchanged file and the re-sent directive would just fail again.
                        Log(hc::LogLevel::Error, "directive: failed to update config.json (not restarting): " + cfg_err);
                        return;
                    }

                    // A sensor-group change only takes effect on a fresh process — the collector's
                    // sensor set is built once at Start. RequestStop() alone just stops the service:
                    // the SCM does NOT auto-restart a graceful (exit-0) stop, only a crash. So spawn the
                    // detached --restart-service helper FIRST; it outlives this process, waits for
                    // STOPPED, then StartService()s us back up (the no-swap twin of what --update
                    // does). If several groups change in ONE response, only the first
                    // spawns the helper and calls RequestStop — the helper re-reads the now fully
                    // updated config.json, so the rest just record their flag.
                    bool already_stopping;
                    {
                        std::lock_guard<std::mutex> lock(mutex_);
                        already_stopping = stop_requested_;
                    }
                    if (!already_stopping && !SpawnRestartService())
                    {
                        // Could not spawn the restarter: do NOT stop (that would leave the agent down)
                        // and do NOT mark config_ applied, so the server's next re-send retries the
                        // spawn. The new value is already on disk, so a manual restart also applies it.
                        Log(hc::LogLevel::Error, "directive: could not spawn restart helper; config saved, will apply on next restart");
                        return;
                    }

                    config_.*member = enable; // bool-only mutation (no string realloc -> no data race)
                    Log(hc::LogLevel::Info,
                        "directive: " + verb + ":" + group +
                            (already_stopping ? " — applies on the pending restart" : " — restarting to apply"));
                    if (!already_stopping)
                        RequestStop();
                }
            };
#endif

            hc::Collector collector(opts);

            // Install the log sink first so configuration/transport diagnostics are captured.
            if (log_)
                collector.SetLogger(log_);

            // Real server transport (#1165) + the Windows PDH/Win32 live readers (#1164). Both must be
            // installed before Start. `server.transport` picks requests or the collector session
            // (#1668); there is no fallback from one to the other.
            if (config_.UsesSession())
                collector.UseSessionTransport();
            else
                collector.UseHttpTransport();
            collector.InstallWindowsMetricSources();

            // Standard host catalog, gated by the config groups. `computer` is the umbrella bundle
            // (CPU/RAM/disks/network/OS info); the finer system/disk/network flags select subsets only
            // when the umbrella is disabled. Module + process are independent.
            if (config_.sensors_computer)
            {
                collector.AddAllComputerSensors();
            }
            else
            {
                if (config_.sensors_system)
                    collector.AddSystemMonitoringSensors();
                if (config_.sensors_disk)
                    collector.AddDiskMonitoringSensors();
                if (config_.sensors_network)
                    collector.AddAllNetworkSensors();
            }

            if (config_.sensors_process)
            {
                // Register the process sensors individually and SKIP the managed-only
                // "ThreadPool thread count" — it is a .NET CLR concept (no managed thread pool
                // exists in a native C++ process, so the native source can only report 0).
                // The collector library still exposes it via AddProcessMonitoringSensors for
                // managed consumers, so parity/conformance is untouched; only this agent omits it.
                collector.AddDefaultSensor(hc::DefaultSensor::ProcessCpu);
                collector.AddDefaultSensor(hc::DefaultSensor::ProcessMemory);
                collector.AddDefaultSensor(hc::DefaultSensor::ProcessThreadCount);
            }

            // NOTE: do NOT override ".module/Collector version" with the agent's version — the
            // collector is a separate product (HSMDataCollector line, reported via
            // HSM_COLLECTOR_PRODUCT_VERSION) from this agent (HSM_AGENT_VERSION). They carry
            // distinct version numbers on purpose: ".module/Collector version" = collector product,
            // ".module/Version" = this agent.
            if (config_.sensors_module)
                // The agent IS the monitored application, so report its own build version
                // (HSM_AGENT_VERSION) as ".module/Version" — it then tracks every update,
                // instead of the static config placeholder. Falls back to config only if a custom
                // productVersion was explicitly set to a non-default value.
                collector.AddAllModuleSensors(
                    (config_.product_version.empty() || config_.product_version == "1.0.0.0")
                        ? HSM_AGENT_VERSION
                        : config_.product_version);

            // Periodic "top processes by CPU" sensors (#1175/#1179). Windows-only; the collector
            // rejects the call on non-Windows, so guard here to avoid a fatal throw on Linux builds.
#ifdef _WIN32
            if (config_.top_cpu_enabled)
                collector.EnableTopCpuSensors(
                    config_.top_cpu_count,
                    config_.top_cpu_min_percent,
                    std::chrono::milliseconds(config_.top_cpu_period_ms));
#endif

            // TCP connection failure rate (failures/min) — an admin "velocity of failure" signal
            // (service down / port exhaustion). Windows-only; the collector rejects the call on other
            // platforms, so guard here. Lightweight single sensor, enabled by default.
#ifdef _WIN32
            collector.EnableTcpConnectionFailureRateSensor(std::chrono::milliseconds(60000));
#endif

            // Raise the built-in Total CPU sensor to Error when CPU stays high. The default catalog
            // already WARNS at EmaMean > 50%; here we additionally flip it to ERROR at the same point
            // (5-min confirmation suppresses transient bursts). Done by attaching an extra alert to the
            // existing sensor — NOT a catalog change, so the shared default/golden/managed stay put.
            // add_default_sensor is idempotent by path: AddAllComputerSensors already created Total CPU,
            // this returns that same handle; we attach before Start (rebuilds its registration) and free
            // the handle (the collector still owns the sensor). Cross-platform (Total CPU is universal).
            {
                // Build the alert BEFORE acquiring the sensor handle so a throw from the fluent builder
                // (CreateAlert/Build use ThrowIfFailed) can't leak the handle.
                const hc::Alert cpu_error_alert =
                    collector.CreateAlert(hc::AlertKind::Bar)
                        .If(hc::AlertProperty::EmaMean, hc::AlertOperation::GreaterThan, "50")
                        .AsSensorError()
                        .ThenNotify("[$product]$path CPU sustained above 50% (EMA mean $value$unit)")
                        .WithIcon(hc::AlertIcon::Error)
                        .WithConfirmationPeriod(std::chrono::minutes(5))
                        .Build();

                hsm_sensor_t* cpu_sensor = nullptr;
                if (hsm_collector_add_default_sensor(collector.handle(), HSM_DEFAULT_TOTAL_CPU, nullptr, &cpu_sensor) == HSM_RESULT_OK &&
                    cpu_sensor != nullptr)
                {
                    hsm_sensor_attach_alert(cpu_sensor, cpu_error_alert.handle());
                    hsm_sensor_release(cpu_sensor);
                }
            }

            Log(hc::LogLevel::Info,
                "HSM Agent starting: streaming to " + config_.server_address + ":" + std::to_string(config_.port));

            // A config that still names 44330/44333 (#1655): say so at every start, then watch the
            // port below. The server cannot report a connection that never reaches it. The log has
            // no warning level: the notices that describe a working or self-healed state are Info,
            // "nothing answers" is Error (it reaches the Windows Event Log).
            const bool retired_port = IsRetiredServerPort(config_.port);
            if (retired_port)
                Log(hc::LogLevel::Info, RetiredPortStartupNotice(config_.port, !service_config_path_.empty()));

            collector.Start();

            if (on_started)
                on_started();

#ifdef _WIN32
            // hsm-agent.old.exe is the rollback target of --update, so it goes only once this run has
            // reported RUNNING. Until then the command may still roll back to it; while the --update
            // process runs, which is the image it runs under, the delete fails anyway. A leftover is
            // removed at the next start, or by the next update before its swap.
            RemoveUpdateFile(OldExePath());
#endif
            if (retired_port)
                WaitForStopWatchingRetiredPort();
            else
                WaitForStop();

            Log(hc::LogLevel::Info, "HSM Agent stopping...");
            collector.Stop(); // bounded graceful drain (capped internally)
            Log(hc::LogLevel::Info, "HSM Agent stopped.");
            return 0;
        }
        catch (const std::exception& ex)
        {
            Log(hc::LogLevel::Error, std::string{ "HSM Agent fatal error: " } + ex.what());
            return 1;
        }
    }
} // namespace hsm::agent
