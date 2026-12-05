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
/// `%ProgramData%\HSM` and `%ProgramData%\HSM\vector` are made the agent's own (owner Administrators,
/// a protected SYSTEM + Administrators DACL, reparse points and entries a non-admin owns refused) by
/// `HardenVectorState` (vector_state_acl.hpp): Vector runs the configuration there as LocalSystem, and
/// the store's write logins will live there.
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
#include <cstdint>
#include <filesystem>
#include <functional>
#include <memory>
#include <optional>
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

    /// The Vector folder (`...\vector`) of a registered service command line that starts with the
    /// quoted `...\vector\bin\vector.exe`; nothing for any other command line. The uninstall deletes
    /// the folder the service actually runs from, never a bundle's copy beside the exe that runs
    /// `--uninstall`.
    std::optional<std::filesystem::path> VectorFolderFromCommandLine(const std::wstring& command_line);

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
        /// Anything but SERVICE_STOPPED (a pending state included).
        bool running = false;
        StartType start_type = StartType::Manual;
        /// The registered command line (`lpBinaryPathName`).
        std::wstring command_line;
    };

    /// Service access rights, with the values of winsvc.h (`vector_service_win.cpp` asserts that).
    namespace access
    {
        inline constexpr std::uint32_t kQueryConfig = 0x0001;
        inline constexpr std::uint32_t kChangeConfig = 0x0002;
        inline constexpr std::uint32_t kQueryStatus = 0x0004;
        inline constexpr std::uint32_t kStart = 0x0010;
        inline constexpr std::uint32_t kStop = 0x0020;
        inline constexpr std::uint32_t kDelete = 0x00010000;
    } // namespace access

    /// The access the real SCM opens `HsmVector` with for each `ServiceManager` operation. The fake SCM
    /// of the unit tests checks every call against what Windows documents the call to need (for
    /// instance `SERVICE_START` for failure actions that restart the service), so a missing right
    /// fails a unit test rather than every update in the field.
    namespace operation_access
    {
        inline constexpr std::uint32_t kQuery = access::kQueryStatus | access::kQueryConfig;
        inline constexpr std::uint32_t kReconfigure = access::kChangeConfig | access::kStart;
        inline constexpr std::uint32_t kSetStartType = access::kChangeConfig;
        inline constexpr std::uint32_t kClearFailureActions = access::kChangeConfig;
        inline constexpr std::uint32_t kStop = access::kStop | access::kQueryStatus;
        inline constexpr std::uint32_t kStart = access::kStart;
        inline constexpr std::uint32_t kDelete = access::kDelete;
    } // namespace operation_access

    /// What an update changed and must put back: the start type and whether Vector was to run. Saved
    /// before the service is disabled and deleted only once it is restored, so an update killed in
    /// between is finished by the next `--install`.
    struct Suspension
    {
        StartType start_type = StartType::Manual;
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
        /// Bring an existing service to `spec` (command line, account, description, failure
        /// actions), keeping its start type.
        virtual bool Reconfigure(const ServiceSpec& spec, std::string& error) = 0;
        virtual bool SetStartType(const std::wstring& name, StartType type, std::string& error) = 0;
        /// No failure actions: the SCM restarts nothing until `Reconfigure` sets them again.
        virtual bool ClearFailureActions(const std::wstring& name, std::string& error) = 0;
        /// Stop the service and wait until it has stopped and its process has exited, or `timeout`
        /// has passed (`StopAndWait`).
        virtual bool Stop(const std::wstring& name, std::chrono::milliseconds timeout, std::string& error) = 0;
        virtual bool Start(const std::wstring& name, std::string& error) = 0;
        virtual bool Delete(const std::wstring& name, std::string& error) = 0;
        /// The suspension record of an update, kept with the service (a value under its registry key,
        /// so deleting the service deletes it). `Load` leaves `out` empty when there is none.
        virtual bool SaveSuspension(const std::wstring& name, const Suspension& suspension, std::string& error) = 0;
        virtual bool LoadSuspension(const std::wstring& name, std::optional<Suspension>& out, std::string& error) = 0;
        virtual bool ClearSuspension(const std::wstring& name, std::string& error) = 0;
    };

    /// The real SCM (Windows only).
    std::unique_ptr<ServiceManager> MakeWindowsServiceManager();

    /// Service states, with the values of winsvc.h (`vector_service_win.cpp` asserts that).
    namespace service_state
    {
        inline constexpr std::uint32_t kStopped = 1;
        inline constexpr std::uint32_t kStartPending = 2;
        inline constexpr std::uint32_t kStopPending = 3;
        inline constexpr std::uint32_t kRunning = 4;
        inline constexpr std::uint32_t kContinuePending = 5;
        inline constexpr std::uint32_t kPausePending = 6;
        inline constexpr std::uint32_t kPaused = 7;
    } // namespace service_state

    /// What `StopAndWait` needs from one opened service: the real one in `vector_service_win.cpp`, a
    /// scripted one in the unit tests.
    class StopPort
    {
    public:
        virtual ~StopPort() = default;
        /// The current state (`service_state`) and process id (0 when none).
        virtual bool QueryStatus(std::uint32_t& state, std::uint32_t& process_id, std::string& error) = 0;
        /// Send SERVICE_CONTROL_STOP; false with the Win32 error in `code`.
        virtual bool SendStop(std::uint32_t& code) = 0;
        /// Open `process_id` for waiting (it replaces any process opened before); false with the
        /// Win32 error in `code`.
        virtual bool OpenProcess(std::uint32_t process_id, std::uint32_t& code) = 0;
        /// Wait up to `timeout` for the opened process to exit.
        virtual bool WaitProcess(std::chrono::milliseconds timeout) = 0;
        /// Whether a process with this id still exists (for one that could not be opened for waiting).
        virtual bool ProcessExists(std::uint32_t process_id) = 0;
        virtual std::chrono::steady_clock::time_point Now() = 0;
        virtual void Sleep(std::chrono::milliseconds duration) = 0;
    };

    /// Stop a service and wait until it is stopped and every process it ran in has exited (the image
    /// unmapped, so the caller may replace or delete it), or until `timeout`:
    ///   - a stop request goes only to a running or paused service; start and stop pending are waited
    ///     out, and so is ERROR_SERVICE_CANNOT_ACCEPT_CTRL (1061, still starting);
    ///   - each new process id is opened for waiting; one that cannot be opened is polled for until it
    ///     is gone, and still being there at the deadline is an error naming the reason it could not
    ///     be opened.
    bool StopAndWait(StopPort& port, std::chrono::milliseconds timeout, std::string& error);

    /// What the lifecycle needs besides the SCM.
    struct VectorHost
    {
        ServiceManager& scm;
        /// Makes the state directory the agent's own: `HardenVectorState` (vector_state_acl.hpp) in
        /// production. Returns false, with the reason, when it must not be used.
        std::function<bool(const std::filesystem::path&, std::string&)> protect_directory;
        /// How long a stop may take. Vector drains for up to 60 s on a stop request.
        std::chrono::milliseconds stop_timeout{ 75000 };
    };

    /// Install or update the agent's Vector.
    ///
    /// First a swap interrupted earlier (no `layout.install_dir`, a `<install_dir>.old`) is undone.
    ///
    /// A new service is registered (manual start, not started) after the state directory is secured
    /// and, with `source` (the `vector` folder of an agent bundle, which must hold bin\vector.exe),
    /// the folder copied to `layout.install_dir`.
    ///
    /// An existing `HsmVector` is suspended for the whole step: its start type and running state are
    /// saved with the service (`Suspension`), it is disabled and its failure actions cleared (a Vector
    /// that exits non-zero after its drain counts as a failure, and the SCM would restart whatever
    /// binary is in place), and stopped if running. Then the state directory is secured, the folder
    /// swapped (with `source`), the spec and the saved start type restored, and the service started if
    /// it was running or its start type is automatic (an automatic service found stopped is waiting
    /// out a failure-restart delay). The record is deleted once all of that succeeded; a saved record
    /// found at the start (an update killed half-way) is what is restored.
    ///
    /// A state directory that must not be used leaves the service stopped and disabled, and says so;
    /// a step failing after the suspension otherwise restores failure actions, start type and the
    /// running state and reports every failure. Without `source` and without Vector in
    /// `layout.install_dir`, nothing is done (an agent bundle without Vector).
    ///
    /// Never removes anything from the state directory apart from what securing it moves. Lines
    /// describing each step are appended to `log`. Returns false (with the reason in `error`) on the
    /// first step that fails.
    bool InstallVector(VectorHost& host, const VectorLayout& layout, const std::filesystem::path* source,
                       std::vector<std::string>& log, std::string& error);

    /// Remove the agent's Vector: stop and delete `HsmVector`, delete the Vector folder the service
    /// was registered with (`VectorFolderFromCommandLine`), its `.old` and `.new` siblings and the
    /// configuration directory. With no service registered no Vector folder is deleted:
    /// `layout.install_dir` may be a bundle's copy. The data directory stays (read positions: a
    /// reinstall does not send every file still on the host again). Idempotent.
    bool UninstallVector(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                         std::string& error);
} // namespace hsm::agent::vector
