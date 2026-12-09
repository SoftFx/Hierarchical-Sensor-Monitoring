#pragma once

/// @file
/// @brief The stop / swap / start / health gate / rollback of `--update` (#2026), over the
/// `ServiceControl` seam, and the `--restart-service` helper.
///
/// The commands themselves (`--check-update`, `--update`) are `update_command.hpp`: they download and
/// stage the binary, then hand it to `ApplyStagedUpdate`. What that does to the service goes through
/// `ServiceControl`, the real SCM behind it in the exe and a scripted one in the tests, so the stop,
/// the swap, the health gate and the rollback run against a temp directory without a real service.

#include "agent/paths.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <functional>
#include <memory>
#include <string>
#include <vector>

namespace hsm::agent
{
    // Exit codes of --update apart from the agent's usual 1 (error), so that a script or an
    // orchestrator can tell the outcomes apart.
    constexpr int kUpdateOfferedNewerExitCode = 10; ///< --check-update: the server offers a newer version
    constexpr int kUpdateOfferedOlderExitCode = 11; ///< an older version (--update needs --allow-downgrade)
    constexpr int kUpdateRolledBackExitCode = 2;    ///< --update: the new version did not pass the health gate (it did
                                                    ///< not start, or did not reach RUNNING in 30 s), was rolled back,
                                                    ///< and the previous version runs again when it ran before

    /// Whether the service's registered binary is a given exe.
    enum class ServiceBinaryMatch
    {
        Same,      ///< the service is registered with this very file
        Different, ///< the service is registered with another file
        Unknown,   ///< could not tell (the SCM query failed)
    };

    /// The few service-control calls the swap needs: the seam that lets the stop, the swap, the health
    /// gate and the rollback run against a temp directory in tests, without a real SCM.
    class ServiceControl
    {
    public:
        virtual ~ServiceControl() = default;

        /// The state of the service now (`SERVICE_RUNNING`, `SERVICE_STOPPED`, ...), 0 when it cannot
        /// be read.
        virtual DWORD State() = 0;

        /// Ask the service to stop, and wait up to `timeout_ms` for it to stop and its process to
        /// exit. A service that is still starting cannot take the stop yet: it is asked again until it
        /// runs. A process still hung in START_PENDING when the time is up is ended (it failed the
        /// health gate), one that is stopping gets more time. True when the service stopped; false
        /// as well when a process hung in START_PENDING could not be ended, which the real one says
        /// (`ScmServiceControlFor`).
        virtual bool Stop(unsigned timeout_ms) = 0;

        /// Ask the SCM to start the service: `ERROR_SUCCESS` when this process started it,
        /// `ERROR_SERVICE_ALREADY_RUNNING` when something else had it running, another error when it
        /// did not start.
        virtual DWORD TryStart() = 0;

        /// Wait until the service reports RUNNING. False on timeout, or when it stopped instead.
        virtual bool WaitUntilRunning(unsigned timeout_ms) = 0;

        /// Whether the service is registered with the binary `exe_path`.
        virtual ServiceBinaryMatch RunsExe(const std::wstring& exe_path) = 0;
    };

    /// Log sink of the update: `error` selects the Event Log type.
    using ApplyLogFn = std::function<void(bool error, const std::string& message)>;

    /// The versions an update goes from and to, for what it says of itself.
    struct UpdateVersions
    {
        std::string previous; ///< the version of the exe that runs --update
        std::string offered;  ///< the version the server offered
    };

    /// What --update gives the swap besides the service.
    struct ApplyHooks
    {
        ApplyLogFn log;                       ///< may be empty
        std::function<void()> release_staged; ///< lets the staged file go (it is held open until the
                                              ///< service is stopped); called before the file is renamed or removed
    };

    /// The staged binary is swapped in, the service started, and the health gate passed — or the
    /// previous binary put back and started again. `service` is the HSMAgent service;
    /// `files.new_exe` must be staged. Returns the exit code of --update: 0 updated; 2 the new
    /// version did not pass the health gate, was rolled back, and the previous version runs again
    /// (when it ran before); 1 anything else, and the message says what is left: the service is
    /// registered with another binary (nothing is changed), the new version would not stop for the
    /// rollback, or the previous one could not be put back or started again.
    ///
    /// The service is left as it was: running when it ran, stopped again when it had been stopped
    /// (the gate has to start it for a moment). Only a start made by this process goes through the
    /// gate: a service already running was started by something else, on whichever binary was in
    /// place at that moment, and is stopped and started once more.
    int ApplyStagedUpdate(const UpdateFiles& files, ServiceControl& service, const UpdateVersions& versions, const ApplyHooks& hooks);

    /// What the SCM holds for a service that --update needs to know.
    struct ServiceRegistration
    {
        std::wstring binary_path; ///< as registered: quotes and arguments included
        DWORD start_type = SERVICE_DEMAND_START;
    };

    /// The registration of a service, read from the SCM: `ERROR_SUCCESS` when it can be read, the
    /// Win32 error when not (a handle without `SERVICE_QUERY_CONFIG` gets `ERROR_ACCESS_DENIED`).
    DWORD ReadServiceRegistration(SC_HANDLE service, ServiceRegistration& registration);

    /// A privilege of this process's token, switched on — or, for `on` false, off — for as long as
    /// the object lives, and back as it was when it is gone. One the token does not hold is not
    /// switched: `switched()` is false and `error()` says why (`ERROR_NOT_ALL_ASSIGNED` for a
    /// privilege the token lacks).
    class ScopedPrivilege
    {
    public:
        explicit ScopedPrivilege(const wchar_t* name, bool on = true);
        ~ScopedPrivilege();
        ScopedPrivilege(const ScopedPrivilege&) = delete;
        ScopedPrivilege& operator=(const ScopedPrivilege&) = delete;

        bool switched() const { return error_ == ERROR_SUCCESS; } ///< the privilege is as asked while the object lives
        DWORD error() const { return error_; }

    private:
        HANDLE token_ = nullptr;   ///< this process's token, with the right to adjust its privileges
        std::vector<BYTE> before_; ///< the privilege's state before, for the restore; empty when there is nothing to restore
        DWORD error_ = ERROR_SUCCESS;
    };

    /// The process of the service, opened for one right: `SYNCHRONIZE` to wait for its exit,
    /// `PROCESS_TERMINATE` to end it. --update runs as an administrator and the service as
    /// LocalSystem, and what the process grants that account is the machine's to say: the right is
    /// asked for plainly first and, refused for access, once more with SeDebugPrivilege switched on
    /// for that call — the privilege an administrator's elevated token holds, which opens a process
    /// whatever its DACL grants. (A token that has it switched on already gets the plain open
    /// granted.) Null, and `error` says how the open was refused last, when the token holds no such
    /// privilege or the process refuses it again. A process that is gone answers
    /// `ERROR_INVALID_PARAMETER`.
    HANDLE OpenServiceProcess(DWORD process_id, DWORD access, DWORD& error);

    /// The name of the file --update locks, in the agent's data directory (`ProgramDataAgentDir`).
    constexpr const wchar_t* kUpdateLockFile = L"update.lock";

    /// One --update at a time on a machine, held from before the first change until the command
    /// ends. Two would stage under each other's swap, stop the service under each other's health
    /// gate and move the same three files: one of them would report a good version as failed and
    /// put the previous binary back.
    ///
    /// The lock is a file of the data directory, whose access admits only SYSTEM and Administrators
    /// (#1279): whoever can hold it could have run an --update anyway. A name any user could make —
    /// a mutex in `Global\` needs no privilege to create — would let one unprivileged account hold
    /// it forever and refuse every update with a claim that another update runs. It is opened
    /// without sharing, so a second open while one is held is refused, and deleted as its handle
    /// closes, so an update that died leaves nothing to be cleared. The read-only checks of the
    /// command — the installed exe, elevation, the service, the config and the manifest — run
    /// without it, and say what to do; what changes anything happens under it. --check-update takes
    /// none: it changes nothing, and is not serialized either — run during an --update, it is
    /// served by whichever binary is in place as its process starts.
    class UpdateLock
    {
    public:
        enum class State
        {
            Taken,         ///< this process runs the update, until the object is gone
            HeldByAnother, ///< the lock is held by another process — another --update: refuse
            NotTaken       ///< the lock could not be taken on this machine (`error()`)
        };

        /// Takes the lock at `lock_path` — the data directory's `kUpdateLockFile`; the path is
        /// given so the tests can lock one of their own.
        explicit UpdateLock(const std::wstring& lock_path);
        ~UpdateLock();
        UpdateLock(const UpdateLock&) = delete;
        UpdateLock& operator=(const UpdateLock&) = delete;

        State state() const { return state_; }
        DWORD error() const { return error_; }

    private:
        HANDLE file_ = nullptr;
        State state_ = State::NotTaken;
        DWORD error_ = ERROR_SUCCESS;
    };

    /// The HSMAgent service behind the seam. `service` is an open handle to it, with the rights the
    /// swap needs (`SERVICE_QUERY_STATUS`, `SERVICE_QUERY_CONFIG`, `SERVICE_START`,
    /// `SERVICE_STOP`); it stays the caller's. What cannot be done to the service's process — wait
    /// for it to exit, end it — is said through `log`, which may be empty.
    std::unique_ptr<ServiceControl> ScmServiceControlFor(SC_HANDLE service, const ApplyLogFn& log);

    /// Entry point of the `--restart-service` detached helper. Waits up to 60 s for the HSMAgent
    /// service to reach STOPPED, then StartService()s it again. There is NO binary swap — it just
    /// bounces the service so an on-disk config change (a sensor-group enable/disable directive,
    /// #1198) takes effect, since the collector's sensor set is built once at Start. Returns 0 on
    /// success, non-zero on any failure.
    int RunRestartService();

    /// Spawn THIS exe as a detached `--restart-service` helper. The running service calls this right
    /// before RequestStop()ing: the helper outlives the service process, waits for it to stop, then
    /// starts it back up — a graceful (exit-0) stop is NOT auto-restarted by the SCM. Returns false
    /// if the child process could not be created.
    bool SpawnRestartService();
} // namespace hsm::agent
