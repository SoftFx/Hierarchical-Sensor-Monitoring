#pragma once

/// @file
/// @brief AgentRuntime: the long-running host that builds, starts, and gracefully stops the
/// native collector from an AgentConfig. The productionized form of examples/windows-monitor.

#include "agent/config.hpp"

#include <hsm_collector/hsm_collector.hpp>

#include <condition_variable>
#include <functional>
#include <mutex>
#include <string>

namespace hsm::agent
{
    /// Owns the collector for the life of one run. `Run()` blocks on the calling (worker) thread
    /// until `RequestStop()` is called from another thread (the service control handler or a Ctrl-C
    /// handler), then performs a bounded graceful stop. Not copyable.
    class AgentRuntime
    {
    public:
        using LogFn = std::function<void(hsm::collector::LogLevel, const std::string&)>;

        AgentRuntime(AgentConfig config, LogFn log);

        AgentRuntime(const AgentRuntime&) = delete;
        AgentRuntime& operator=(const AgentRuntime&) = delete;

        /// Configure → Start → block until stop requested → bounded Stop. Returns 0 on a clean run,
        /// non-zero on a fatal error (bad options, transport unavailable). A non-zero return lets the
        /// service report a non-zero exit so SCM failure-actions restart it. `on_started` (if set) is
        /// invoked once, right after the collector starts successfully — the service uses it to
        /// transition START_PENDING → RUNNING only after the pipeline is actually live.
        int Run(const std::function<void()>& on_started = {});

        /// Signal the blocked `Run()` to begin shutdown. Thread-safe; idempotent.
        void RequestStop();

        /// Call before `Run()` when the host is the Windows service: the config.json this run was
        /// loaded from. It lets the retired-port check (#1655) rewrite that file and bounce the
        /// service. Without it (a `--console` run) the check only reports what to change: a
        /// foreground run must not rewrite a file it may not own, nor restart a service it is not.
        void SetServiceConfigPath(std::wstring path);

        /// Call before `Run()` for a foreground (`--console`) run: the config.json this run was loaded
        /// from. A sensor-group directive (#1198) is saved to it and applies on the next start; the run
        /// neither stops nor restarts the installed service (#1773). Without a path (and without
        /// `SetServiceConfigPath`) a directive is only reported, never written.
        void SetConsoleConfigPath(std::wstring path);

    private:
        hsm::collector::CollectorOptions BuildOptions() const;
        std::string ResolveComputerName() const;
        void Log(hsm::collector::LogLevel level, const std::string& message) const;
        void WaitForStop();
        /// WaitForStop for a config that names a retired server port (#1655): while waiting, checks
        /// periodically whether that port still answers and moves the agent to 443 when it does not.
        void WaitForStopWatchingRetiredPort();
        bool StopRequested();

        AgentConfig config_;
        LogFn log_;
        std::wstring service_config_path_;
        std::wstring console_config_path_;

        std::mutex mutex_;
        std::condition_variable cv_;
        bool stop_requested_ = false;
    };
} // namespace hsm::agent
