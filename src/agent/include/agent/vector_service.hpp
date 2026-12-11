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
///   also            shared\ (the logins), metrics\ (Vector's internal metrics), staging\, handover\ and
///                   applied.json (the agent's own), all under %ProgramData%\HSM\vector
///   product logs    %ProgramData%\HSM\logs\ (any local account may create its application folder) and
///                   the host's policy %ProgramData%\HSM\logs-policy.json
///
/// `%ProgramData%\HSM` and `%ProgramData%\HSM\vector` are made the agent's own (owner Administrators,
/// a protected SYSTEM + Administrators DACL, reparse points and entries a non-admin owns refused) and
/// each folder Vector uses gets its own grant by `PrepareVectorState` (vector_state_acl.hpp,
/// vector_acl.hpp): Vector runs the configuration there, and the store's write logins live there.
///
/// The service `HsmVector` runs `vector.exe --config-dir <config> --watch-config --threads 2` as the
/// virtual account `NT SERVICE\HsmVector` (ADR-0026 point 18 as amended by #2040 W2) with
/// SeChangeNotifyPrivilege as its only privilege and an unrestricted service SID, and restarts on
/// failure. An HsmVector an earlier agent registered as LocalSystem is converted by the next
/// `--install`. It is registered with manual (demand) start and is NOT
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
#include <system_error>
#include <vector>

namespace hsm::agent::vector
{
    constexpr const wchar_t* kServiceName = L"HsmVector";
    constexpr const wchar_t* kServiceDisplayName = L"HSM Log Shipper (Vector)";
    constexpr const wchar_t* kServiceDescription =
        L"Sends this computer's product logs to the log store the HSM server configures. Vector, "
        L"installed and configured by the HSM Agent.";

    /// The service SID type (`SERVICE_CONFIG_SERVICE_SID_INFO`).
    enum class ServiceSidType
    {
        /// SERVICE_SID_TYPE_UNRESTRICTED: the service SID in the token (the owner's choice).
        Unrestricted,
        /// SERVICE_SID_TYPE_RESTRICTED: write-restricted as well (the smoke's experiment only).
        Restricted,
    };

    /// Where the agent's Vector lives.
    struct VectorLayout
    {
        /// `<agent dir>\vector`: bin\vector.exe and the licence files.
        std::filesystem::path install_dir;
        /// `%ProgramData%\HSM\vector`: protected; holds config\, data\ and the rest below.
        std::filesystem::path state_dir;
        /// `HsmVector`. Another name only for the elevated smoke, which must not touch a real install.
        std::wstring service_name = kServiceName;
        /// Unrestricted. Restricted only for the elevated smoke's experiment.
        ServiceSidType sid_type = ServiceSidType::Unrestricted;

        std::filesystem::path Executable() const { return install_dir / L"bin" / L"vector.exe"; }
        std::filesystem::path ConfigDir() const { return state_dir / L"config"; }
        /// Vector's second `--config-dir` (#2118 part 8): a configuration an administrator of the host
        /// writes by hand, which Vector reads with config's; config's ACL. The agent never writes in it.
        std::filesystem::path LocalDir() const { return state_dir / L"local"; }
        /// Where the configuration is written before it is moved into config, all of it back to back
        /// (#2113: Vector reloads on any change in its folder); config's ACL.
        std::filesystem::path IncomingDir() const { return state_dir / L"incoming"; }
        std::filesystem::path DataDir() const { return state_dir / L"data"; }
        /// The logins (Vector's `file` secret backend) and anything else Vector reads besides its
        /// configuration.
        std::filesystem::path SharedDir() const { return state_dir / L"shared"; }
        /// Vector's internal metrics (its `file` sink).
        std::filesystem::path MetricsDir() const { return state_dir / L"metrics"; }
        /// Where each change is validated first; nothing for Vector.
        std::filesystem::path StagingDir() const { return state_dir / L"staging"; }
        /// Where the agent puts the host configuration it fetched for its product logs pass; nothing
        /// for Vector.
        std::filesystem::path HandoverDir() const { return state_dir / L"handover"; }
        std::filesystem::path HandoverFile() const { return HandoverDir() / L"host-configuration.json"; }
        /// What the last pass applied; nothing for Vector.
        std::filesystem::path AppliedFile() const { return state_dir / L"applied.json"; }
        /// `%ProgramData%\HSM\logs`: the conventional root of product logs.
        std::filesystem::path ProductLogsRoot() const { return state_dir.parent_path() / L"logs"; }
        /// `%ProgramData%\HSM\logs-policy.json`: the host's own limits.
        std::filesystem::path PolicyFile() const { return state_dir.parent_path() / L"logs-policy.json"; }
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
        /// The account, `NT SERVICE\<name>` (a virtual account: no password).
        std::wstring account;
        /// `SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO`: every other privilege is removed from its token.
        std::vector<std::wstring> required_privileges;
        ServiceSidType sid_type = ServiceSidType::Unrestricted;
    };

    /// The spec of `layout.service_name` for `layout`: `NT SERVICE\<name>` with SeChangeNotifyPrivilege
    /// only and the SID type of the layout, manual start, restart after 5 s, 5 s, then 60 s, the count
    /// reset after a day.
    ServiceSpec MakeVectorServiceSpec(const VectorLayout& layout);

    struct ServiceState
    {
        bool exists = false;
        /// Anything but SERVICE_STOPPED (a pending state included).
        bool running = false;
        /// The SERVICE_* state (`service_state`); 0 when it does not exist.
        std::uint32_t current_state = 0;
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
        /// Create the service (own process) with every setting of `spec`, its account included.
        virtual bool Create(const ServiceSpec& spec, std::string& error) = 0;
        /// Bring an existing service to `spec` (command line, account, privileges, SID type,
        /// description, failure actions), keeping its start type: an HsmVector registered as
        /// LocalSystem by an earlier agent becomes `NT SERVICE\HsmVector` here.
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
        /// Makes the state directory the agent's own and grants Vector what it needs:
        /// `PrepareVectorState` (vector_state_acl.hpp) in production. Returns false, with the reason,
        /// when it must not be used.
        std::function<bool(const std::filesystem::path&, std::string&)> protect_directory;
        /// Takes Vector's grants back once the service is deleted: `ReleaseVectorState` in production.
        /// Lines for `log` name what could not be changed; false, with the reason, on a failure.
        std::function<bool(const std::filesystem::path&, std::vector<std::string>&, std::string&)> release_directory;
        /// How long a stop may take. Vector drains for up to 60 s on a stop request.
        std::chrono::milliseconds stop_timeout{ 75000 };
        /// Renames a folder of the swap: `std::filesystem::rename` when empty; the unit tests script it.
        std::function<void(const std::filesystem::path&, const std::filesystem::path&, std::error_code&)> rename;
        /// Waits between rename attempts: `std::this_thread::sleep_for` when empty; a virtual clock in
        /// the unit tests.
        std::function<void(std::chrono::milliseconds)> sleep;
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
    /// Each rename of the swap (and of undoing an interrupted one) is retried while it fails with
    /// ERROR_ACCESS_DENIED or ERROR_SHARING_VIOLATION, what a handle held for a moment causes (an image
    /// section Windows has not released yet just after the stop, an antivirus scanning the new exe):
    /// waits of 100 ms doubling, for up to 10 s in all. Still failing then, the error says how long it
    /// was retried; any other error fails at once. A rename that needed retries leaves a line in `log`.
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
    /// was registered with (`VectorFolderFromCommandLine`), its `.old` and `.new` siblings, the
    /// configuration, the logins (`shared`), `metrics`, `staging`, `handover` and `applied.json`, then
    /// take Vector's grants back (`release_directory`). With no service registered no Vector folder is
    /// deleted: `layout.install_dir` may be a bundle's copy. The data directory stays (read positions: a
    /// reinstall does not send every file still on the host again), and so do `HSM\logs` and the policy
    /// file. Idempotent.
    bool UninstallVector(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                         std::string& error);
} // namespace hsm::agent::vector
