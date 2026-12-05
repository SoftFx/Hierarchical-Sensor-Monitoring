#pragma once

/// @file
/// @brief The Vector the agent ships (product logs, #2040; ADR-0026 point 18): its own Windows
/// service, installed, updated and removed with the agent.
///
/// Layout, all of it apart from any Vector installed on the host by other means (Vector's own
/// `vector service install` names its service `vector`; the MSI uses `C:\Program Files\Vector`):
///
///   binary          <agent dir>\vector\bin\vector.exe   the pinned release (`src/vector/vector.pin`),
///                   unmodified; its licences and NOTICE.txt beside it in <agent dir>\vector\
///   configuration   %ProgramData%\HSM\vector\config\     written by the agent only (a later part)
///   data            %ProgramData%\HSM\vector\data\       read positions and buffers: kept across Vector
///                   and agent updates and across an uninstall (the agent has no purge mode)
///
/// `%ProgramData%\HSM\vector` gets the agent's protected SYSTEM + Administrators DACL: the store's
/// write logins will live there.
///
/// The service `HsmVector` runs `vector.exe --config-dir <config> --watch-config --threads 2` as
/// LocalSystem and restarts on failure. It is registered with manual (demand) start and is NOT
/// started by the install: with an empty configuration directory Vector exits at once, and an
/// automatic start would make the service fail and restart on every boot. The part of #2040 that
/// writes the first host configuration switches it to automatic start and starts it; an update keeps
/// whatever start type the service has.
///
/// Every SCM call goes through `ServiceManager`, so the lifecycle is unit-tested with a fake one; the
/// real SCM path is exercised by the CI service smoke (`agent-windows-build.yml`).

#include <chrono>
#include <filesystem>
#include <functional>
#include <memory>
#include <string>
#include <vector>

namespace hsm::agent::vector
{
    constexpr const wchar_t* kServiceName = L"HsmVector";
    constexpr const wchar_t* kServiceDisplayName = L"HSM Log Shipper (Vector)";
    constexpr const wchar_t* kServiceDescription =
        L"Sends this computer's product logs to the log store the HSM server configures. Vector, "
        L"installed and configured by the HSM Agent.";

    /// Where the agent's Vector lives.
    struct VectorLayout
    {
        /// `<agent dir>\vector`: bin\vector.exe and the licence files.
        std::filesystem::path install_dir;
        /// `%ProgramData%\HSM\vector`: protected; holds config\ and data\.
        std::filesystem::path state_dir;

        std::filesystem::path Executable() const { return install_dir / L"bin" / L"vector.exe"; }
        std::filesystem::path ConfigDir() const { return state_dir / L"config"; }
        std::filesystem::path DataDir() const { return state_dir / L"data"; }
    };

    /// The layout beside the agent executable `agent_exe` and under `%ProgramData%`.
    VectorLayout DefaultVectorLayout(const std::filesystem::path& agent_exe);

    /// The service command line: the quoted executable, `--config-dir "<config>" --watch-config
    /// --threads 2`. Never `--dangerously-allow-env-var-interpolation` (ADR-0026 point 16).
    std::wstring VectorCommandLine(const VectorLayout& layout);

    enum class StartType
    {
        Automatic,
        Manual,
        Disabled,
    };

    /// What the service is registered as.
    struct ServiceSpec
    {
        std::wstring name;
        std::wstring display_name;
        std::wstring description;
        std::wstring command_line;
        /// For a new service. An existing service keeps its start type.
        StartType start_type = StartType::Manual;
        /// Restart after these delays on the first, second and later failures (a non-zero exit
        /// counts as a failure); the failure count resets after `reset_period`.
        std::vector<std::chrono::milliseconds> restart_delays;
        std::chrono::seconds reset_period{ 0 };
    };

    /// The spec of `HsmVector` for `layout`: LocalSystem (the default account), manual start,
    /// restart after 5 s, 5 s, then 60 s, the count reset after a day.
    ServiceSpec MakeVectorServiceSpec(const VectorLayout& layout);

    struct ServiceState
    {
        bool exists = false;
        /// Anything but SERVICE_STOPPED.
        bool running = false;
    };

    /// The SCM operations the lifecycle needs. Every call returns false and fills `error` on failure.
    class ServiceManager
    {
    public:
        virtual ~ServiceManager() = default;
        virtual bool Query(const std::wstring& name, ServiceState& state, std::string& error) = 0;
        /// Create the service (LocalSystem, own process) with every setting of `spec`.
        virtual bool Create(const ServiceSpec& spec, std::string& error) = 0;
        /// Bring an existing service to `spec`, keeping its start type.
        virtual bool Reconfigure(const ServiceSpec& spec, std::string& error) = 0;
        /// Ask a running service to stop and wait until it has stopped or `timeout` has passed.
        virtual bool Stop(const std::wstring& name, std::chrono::milliseconds timeout, std::string& error) = 0;
        virtual bool Start(const std::wstring& name, std::string& error) = 0;
        virtual bool Delete(const std::wstring& name, std::string& error) = 0;
    };

    /// The real SCM (Windows only).
    std::unique_ptr<ServiceManager> MakeWindowsServiceManager();

    /// What the lifecycle needs besides the SCM.
    struct VectorHost
    {
        ServiceManager& scm;
        /// Applies the protected SYSTEM + Administrators DACL to a directory (the agent's
        /// `ApplyAgentDirectoryDacl` in production).
        std::function<bool(const std::filesystem::path&, std::string&)> protect_directory;
        /// How long a stop may take. Vector drains for up to 60 s on a stop request.
        std::chrono::milliseconds stop_timeout{ 75000 };
    };

    /// Install or update the agent's Vector.
    ///
    /// With `source` (the `vector` folder of an agent bundle, which must hold bin\vector.exe): a
    /// running `HsmVector` is stopped, the folder's files replace those in `layout.install_dir`, the
    /// service is registered (or brought to the spec, keeping its start type) and started again if
    /// it was running. Without `source` the service is registered for a Vector already in
    /// `layout.install_dir`; with neither, nothing is done (an agent bundle without Vector).
    ///
    /// Always creates the configuration and data directories under the protected state directory;
    /// never removes anything from it. Lines describing each step are appended to `log`. Returns
    /// false (with the reason in `error`) on the first step that fails.
    bool InstallVector(VectorHost& host, const VectorLayout& layout, const std::filesystem::path* source,
                       std::vector<std::string>& log, std::string& error);

    /// Remove the agent's Vector: stop and delete `HsmVector`, delete `layout.install_dir` and the
    /// configuration directory. The data directory stays (read positions: a reinstall does not send
    /// every file still on the host again). Idempotent.
    bool UninstallVector(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                         std::string& error);
} // namespace hsm::agent::vector
