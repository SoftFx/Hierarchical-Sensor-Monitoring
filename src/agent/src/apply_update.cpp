// HSM Agent — the stop / swap / start / health gate / rollback of --update (#2026).
//
// An administrator runs --update on the machine (update_command.cpp). It downloads the binary the
// agent's own server offers, checks it and stages it as hsm-agent.new.exe, then calls
// ApplyStagedUpdate, in this very process, with the real HSMAgent service:
//   1. Make sure the service is registered with the exe that runs the command, the one the swap
//      replaces. One registered with another binary would go on running that one, and the health
//      gate would pass on it: nothing is changed.
//   2. Stop the service, and wait up to 60 s for it to stop and its process to exit (a start before
//      that collides with the previous process). A service that is still starting cannot take the
//      stop yet: it is asked again until it runs. The process of the service is opened as this
//      process's token can: it runs as LocalSystem and the command as an administrator, so a right
//      the process does not grant is asked for with SeDebugPrivilege, on for that call alone
//      (OpenServiceProcess); one that cannot be had at all is said where it is missed.
//   3. MoveFileEx: hsm-agent.exe → hsm-agent.old.exe   (rename, not delete; rollback target)
//   4. MoveFileEx: hsm-agent.new.exe → hsm-agent.exe    (atomic rename)
//   5. Start the service — a start of this own: one already running was started by something else
//      in the meantime (a restart helper, the SCM's recovery), on whichever binary was in place at
//      that moment, and is stopped and started once more — then the health gate: wait up to 30 s for
//      RUNNING, and no longer once the service has stopped instead. When the service does not reach
//      RUNNING, stop it (asked for 15 s; a process still hung in START_PENDING is ended), put the
//      previous binary back and start it again, with up to three tries. A service that was stopped
//      before the update is stopped again once the gate is passed.
//
// The install directory is the directory of the exe that runs --update (#1812), the service's own.
// This process is that binary, so the swap renames a running image (allowed on Windows) and never
// deletes one. The service removes hsm-agent.old.exe at its next start, once it reports RUNNING:
// the start right after the swap comes while this process still runs under that name.
//
// Everything that differs between machines — the service — is behind ServiceControl (ScmServiceControl
// here, a scripted one in the tests), so the swap, the gate and the rollback run on a temp directory.
//
// Exit codes, apart from the agent's usual 1 (error), so that a script or an orchestrator can tell
// the outcomes apart:
//   2   the new version did not pass the health gate, was rolled back, and the previous version
//       runs again (when it ran before)
//   1   every other failure, and the message says what the machine is left like: the service is
//       registered with another binary (nothing is changed), the new version would not stop for the
//       rollback (it runs on until someone stops it), or the previous version could not be put back
//       or started again.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <winsvc.h>

#include "agent/apply_update.hpp"
#include "agent/paths.hpp"

#include <functional>
#include <iostream>
#include <memory>
#include <string>
#include <vector>

namespace
{
    constexpr const wchar_t* kServiceName = L"HSMAgent";

    std::string Narrow(const std::wstring& w)
    {
        if (w.empty())
            return {};
        const int needed = WideCharToMultiByte(CP_UTF8, 0, w.c_str(), -1, nullptr, 0, nullptr, nullptr);
        if (needed <= 0)
            return {};
        std::string s(static_cast<std::size_t>(needed - 1), '\0');
        WideCharToMultiByte(CP_UTF8, 0, w.c_str(), -1, s.data(), needed, nullptr, nullptr);
        return s;
    }

    std::string LastError()
    {
        return std::to_string(GetLastError());
    }

    bool Move(const std::wstring& from, const std::wstring& to)
    {
        return MoveFileExW(from.c_str(), to.c_str(), MOVEFILE_REPLACE_EXISTING) != FALSE;
    }

    void Report(WORD type, const std::string& msg)
    {
        HANDLE event_source = RegisterEventSourceW(nullptr, kServiceName);
        if (!event_source)
            return;
        const int needed = MultiByteToWideChar(CP_UTF8, 0, msg.c_str(), -1, nullptr, 0);
        std::wstring wide(needed > 1 ? static_cast<std::size_t>(needed - 1) : 0, L'\0');
        if (needed > 1)
            MultiByteToWideChar(CP_UTF8, 0, msg.c_str(), -1, wide.data(), needed);
        const wchar_t* strings[] = { wide.c_str() };
        ReportEventW(event_source, type, 0, 0, nullptr, 1, 0, strings, nullptr);
        DeregisterEventSource(event_source);
    }

    // ---- The real HSMAgent service behind the seam ---------------------------------------------

    class ScmServiceControl final : public hsm::agent::ServiceControl
    {
    public:
        // `service` is the caller's handle to the HSMAgent service, and stays the caller's.
        ScmServiceControl(SC_HANDLE service, const hsm::agent::ApplyLogFn& log) : svc_(service), log_(log)
        {
            // Remember the process that runs the service now. Once it reports STOPPED it still holds
            // the single-instance mutex until it exits, and a start in that window fails the gate.
            SERVICE_STATUS_PROCESS status = {};
            QueryStatus(status);
        }

        ~ScmServiceControl() override
        {
            CloseProcesses();
        }

        ScmServiceControl(const ScmServiceControl&) = delete;
        ScmServiceControl& operator=(const ScmServiceControl&) = delete;

        DWORD State() override
        {
            SERVICE_STATUS_PROCESS status = {};
            return QueryStatus(status) ? status.dwCurrentState : 0;
        }

        bool Stop(unsigned timeout_ms) override
        {
            const ULONGLONG deadline = GetTickCount64() + timeout_ms;
            bool stop_taken = false;
            SERVICE_STATUS_PROCESS status = {};
            while (true)
            {
                if (!QueryStatus(status))
                    return false;
                if (status.dwCurrentState == SERVICE_STOPPED)
                {
                    WaitForProcessExit(deadline);
                    return true;
                }
                if (GetTickCount64() >= deadline)
                    break;

                // One that took a stop is only waited for: asked again, a service that reports its
                // stopping late could refuse the repeat.
                if (stop_taken)
                {
                    Sleep(500);
                    continue;
                }

                SERVICE_STATUS report = {};
                if (ControlService(svc_, SERVICE_CONTROL_STOP, &report))
                {
                    stop_taken = true;
                }
                else
                {
                    // Refused: the state is read again, it may have changed since.
                    if (!QueryStatus(status))
                        return false;
                    if (status.dwCurrentState == SERVICE_STOPPED)
                    {
                        WaitForProcessExit(deadline);
                        return true;
                    }
                    // A stop under way, not this one's.
                    stop_taken = status.dwCurrentState == SERVICE_STOP_PENDING;
                    // Still starting: asked again. Refused for good by anything else (paused, for one).
                    if (!stop_taken && status.dwCurrentState != SERVICE_START_PENDING)
                        return false;
                }
                Sleep(500);
            }

            const ULONGLONG more = GetTickCount64() + kExtraStopWaitMs;

            // A graceful stop in progress (the collector drains its queue) gets more time, not an end.
            if (status.dwCurrentState == SERVICE_STOP_PENDING)
            {
                if (!WaitForState(SERVICE_STOPPED, more))
                    return false;
                WaitForProcessExit(more);
                return true;
            }

            // A binary hung in START_PENDING cannot take the stop. It failed the health gate, so its
            // process is ended; the SCM then reports the service stopped. One that cannot be ended —
            // its process could not be opened for that, or refuses it — is said and left running:
            // not a rollback.
            if (status.dwCurrentState != SERVICE_START_PENDING)
                return false;
            if (terminate_ == nullptr)
            {
                SayCannotEnd(terminate_error_);
                return false;
            }
            SetLastError(ERROR_SUCCESS);
            if (!TerminateProcess(terminate_, ERROR_SERVICE_REQUEST_TIMEOUT))
            {
                SayCannotEnd(GetLastError());
                return false;
            }
            if (!WaitForState(SERVICE_STOPPED, more))
                return false;
            WaitForProcessExit(more);
            return true;
        }

        DWORD TryStart() override
        {
            if (StartServiceW(svc_, 0, nullptr))
                return ERROR_SUCCESS;
            return GetLastError();
        }

        bool WaitUntilRunning(unsigned timeout_ms) override
        {
            return WaitForState(SERVICE_RUNNING, GetTickCount64() + timeout_ms);
        }

        hsm::agent::ServiceBinaryMatch RunsExe(const std::wstring& exe_path) override
        {
            using hsm::agent::ServiceBinaryMatch;

            hsm::agent::ServiceRegistration registration;
            if (hsm::agent::ReadServiceRegistration(svc_, registration) != ERROR_SUCCESS || registration.binary_path.empty())
                return ServiceBinaryMatch::Unknown;

            // The registration is taken as the SCM holds it: an ImagePath that is REG_EXPAND_SZ in
            // the registry is expanded by the time QueryServiceConfig returns it (sc qc prints
            // AarSvc's %SystemRoot% path expanded), so it is not expanded a second time.
            return hsm::agent::ServiceBinaryIs(registration.binary_path, exe_path) ? ServiceBinaryMatch::Same : ServiceBinaryMatch::Different;
        }

    private:
        // The status of the service, and two handles to the process that runs it, each with the one
        // right its use needs: to wait for it (`SYNCHRONIZE`) and to end it (`PROCESS_TERMINATE`).
        // This runs as the administrator who ran --update, not as the SYSTEM the service runs as,
        // so each is asked for as this token can get it (OpenServiceProcess); what is not granted is
        // remembered with its error, and said where the wait or the end is skipped. A process that
        // is this one's is never taken for it.
        bool QueryStatus(SERVICE_STATUS_PROCESS& status)
        {
            DWORD needed = 0;
            if (!QueryServiceStatusEx(svc_, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status), sizeof(status), &needed))
                return false;
            if (status.dwProcessId != 0 && status.dwProcessId != process_id_ && status.dwProcessId != GetCurrentProcessId())
            {
                CloseProcesses();
                wait_ = hsm::agent::OpenServiceProcess(status.dwProcessId, SYNCHRONIZE, wait_error_);
                terminate_ = hsm::agent::OpenServiceProcess(status.dwProcessId, PROCESS_TERMINATE, terminate_error_);
                process_id_ = status.dwProcessId;
                // Gone by the time it is asked for: nothing to wait for or to end, and nothing wrong.
                if (wait_error_ == ERROR_INVALID_PARAMETER)
                    wait_error_ = 0;
                if (terminate_error_ == ERROR_INVALID_PARAMETER)
                    terminate_error_ = 0;
            }
            return true;
        }

        void CloseProcesses()
        {
            if (wait_ != nullptr)
                CloseHandle(wait_);
            if (terminate_ != nullptr)
                CloseHandle(terminate_);
            wait_ = terminate_ = nullptr;
            wait_error_ = terminate_error_ = 0;
        }

        // Said once, with its error: a process that could not be ended goes on running, and what
        // the update makes of that is not a rollback. Nothing is said of error 0, a process that is
        // gone: there is nothing to end.
        void SayCannotEnd(DWORD error)
        {
            if (error == ERROR_SUCCESS || cannot_end_said_)
                return;
            cannot_end_said_ = true;
            if (log_)
                log_(true, "update: cannot end the HSMAgent service's process, still hung in its start (error " + std::to_string(error) + ")");
        }

        // Polls until `target` or the deadline. Waiting for RUNNING ends early (false) when the
        // service stopped instead: there is nothing to wait for.
        bool WaitForState(DWORD target, ULONGLONG deadline)
        {
            while (true)
            {
                SERVICE_STATUS_PROCESS status = {};
                if (!QueryStatus(status))
                    return false;
                if (status.dwCurrentState == target)
                    return true;
                if (target == SERVICE_RUNNING && status.dwCurrentState == SERVICE_STOPPED)
                    return false;
                if (GetTickCount64() >= deadline)
                    return false;
                Sleep(500);
            }
        }

        // Waits, at most until the deadline, for the process that ran the service to exit. One that
        // outlives the deadline is not waited for further: the next start then collides with it and
        // fails its gate, which the update deals with. The same is risked when the process could not
        // be opened to wait for: said then, once, since the update goes on.
        void WaitForProcessExit(ULONGLONG deadline)
        {
            if (wait_ == nullptr)
            {
                if (wait_error_ != 0 && !no_wait_said_)
                {
                    no_wait_said_ = true;
                    if (log_)
                        log_(false, "update: cannot wait for the HSMAgent service's process to exit (error " + std::to_string(wait_error_) +
                                        "): the service is not waited for beyond its STOPPED, and a start that finds the process"
                                        " still there fails its health gate (the update is rolled back then)");
                }
                return;
            }
            const ULONGLONG now = GetTickCount64();
            const DWORD left = now < deadline ? static_cast<DWORD>(deadline - now) : 0;
            if (WaitForSingleObject(wait_, left) == WAIT_OBJECT_0)
            {
                CloseProcesses();
                process_id_ = 0; // the id may be reused by the next service process
            }
        }

        static constexpr DWORD kExtraStopWaitMs = 30000; // after the stop's own time is up

        SC_HANDLE svc_ = nullptr;
        hsm::agent::ApplyLogFn log_;
        HANDLE wait_ = nullptr;      // SYNCHRONIZE: to wait for the process to exit
        DWORD wait_error_ = 0;       // why there is none, while there is a process to wait for
        HANDLE terminate_ = nullptr; // PROCESS_TERMINATE: to end a process hung in its start
        DWORD terminate_error_ = 0;  // why there is none
        DWORD process_id_ = 0;
        bool no_wait_said_ = false;
        bool cannot_end_said_ = false;
    };
} // namespace

namespace hsm::agent
{
    namespace
    {
        constexpr unsigned kStopTimeoutMs = 60000;   // the stop before the swap, and the one after the gate
        constexpr unsigned kHealthGateMs = 30000;
        constexpr unsigned kRollbackStopMs = 15000;  // the stop of a version that failed the gate
        constexpr int kStartAttempts = 3;            // for the previous version, after a rollback

        enum class StartOutcome
        {
            Started,     // by this process, and running
            NotStarted,  // StartService failed (`error` says how): nothing runs, or a process it started still hangs in its start
            NotRunning,  // started by this process, and not running at the end of the gate
            WouldNotStop // started by something else, and it would not stop: it runs on
        };

        // Start the service and see it RUNNING, from a start of this process. One that is already
        // running was started by something else since the service was last seen stopped — a restart
        // helper that a directive spawned, the SCM's recovery — on whichever binary was in place at
        // that moment, which need not be the one in place now: it is stopped and started once more,
        // so that what reaches the gate is known to be the binary in place.
        //
        // A start that fails, or a version that does not reach RUNNING within the gate, gets another
        // try while there is one: what was started is stopped first, so that every try starts from a
        // stopped service. What was started on the last try is not stopped: it is left as it is, and
        // the caller says what the service is doing then. `error` is the error of the start that
        // failed; for a version that did not reach RUNNING it is ERROR_SERVICE_REQUEST_TIMEOUT.
        StartOutcome StartOnTheBinaryInPlace(ServiceControl& service, int attempts, DWORD& error, const std::function<void(const std::string&)>& info)
        {
            for (int attempt = 1;; ++attempt)
            {
                const bool last = attempt == attempts;
                error = service.TryStart();
                if (error == ERROR_SERVICE_ALREADY_RUNNING)
                {
                    info("update: the HSMAgent service was started again by something else in the meantime: stopping and starting it once more,"
                         " on the binary in place");
                    error = ERROR_SUCCESS;
                    if (!service.Stop(kStopTimeoutMs))
                        return StartOutcome::WouldNotStop;
                    error = service.TryStart();
                }
                if (error != ERROR_SUCCESS)
                {
                    if (last)
                        return StartOutcome::NotStarted;
                    continue;
                }

                // Said before the wait, as it happens: the Event Log is the trail of the update.
                info("update: health gate: waiting up to 30 s for the service to reach RUNNING");
                if (service.WaitUntilRunning(kHealthGateMs))
                    return StartOutcome::Started;

                // Started, and not running: it stopped, or is still starting at the end of the gate.
                error = ERROR_SERVICE_REQUEST_TIMEOUT;
                if (last)
                    return StartOutcome::NotRunning;
                if (!service.Stop(kRollbackStopMs))
                    return StartOutcome::WouldNotStop;
            }
        }

        // Wait until the service status matches `target_state` or timeout_ms elapses.
        // Uses GetTickCount64() to avoid the 32-bit wrap every ~49 days.
        bool WaitForServiceState(SC_HANDLE svc, DWORD target_state, DWORD timeout_ms)
        {
            const ULONGLONG deadline = GetTickCount64() + timeout_ms;
            while (true)
            {
                SERVICE_STATUS status = {};
                if (!QueryServiceStatus(svc, &status))
                    return false;
                if (status.dwCurrentState == target_state)
                    return true;
                if (GetTickCount64() >= deadline)
                    return false;
                Sleep(500);
            }
        }

        // The new binary back to hsm-agent.new.exe, the previous one back as hsm-agent.exe, and the
        // failed one removed: it is not what the service is registered with any more, and a later
        // update stages its own under that name. False when there was no previous binary to put back:
        // the new one then stays where it is — a version that did not pass the gate is still what the
        // service is registered with. `failed_removed` says whether the failed binary is gone: it went
        // back to hsm-agent.new.exe and was removed from there, or it could not go there and was
        // overwritten by the previous one. One that could not be removed (it still runs) stays as
        // hsm-agent.new.exe until the next start of the service.
        bool PutPreviousBack(const UpdateFiles& files, bool& failed_removed)
        {
            failed_removed = false;
            // Nothing is moved until the previous binary is known to be there.
            if (!IsFile(files.old_exe))
                return false;

            // The failed binary back to hsm-agent.new.exe, to be removed next. One that cannot go
            // there — the name is taken by a file something else holds — is overwritten by the
            // previous binary below instead: the removal it would get. The previous binary is what
            // must go back, whatever became of the failed one.
            const bool moved_aside = MoveFileExW(files.exe.c_str(), files.new_exe.c_str(), MOVEFILE_REPLACE_EXISTING) != FALSE;
            if (!MoveFileExW(files.old_exe.c_str(), files.exe.c_str(), MOVEFILE_REPLACE_EXISTING))
            {
                // The new binary was moved out of the way: it goes back, so that there is one. Only
                // that one: nothing else at that name is put under the service.
                if (moved_aside)
                    MoveFileExW(files.new_exe.c_str(), files.exe.c_str(), MOVEFILE_REPLACE_EXISTING);
                return false;
            }

            failed_removed = !moved_aside || DeleteFileW(files.new_exe.c_str()) != FALSE;
            return true;
        }

        // What the machine is left like when the previous version did not come up on the last try.
        // What was started then is not stopped (StartOnTheBinaryInPlace): it is the version the
        // administrator had, and it may still come up. The service is read once more for this, and
        // "stopped" is said only of one that is: a message that has an operator start a service that
        // is still starting ends in "already running".
        std::string HowTheServiceWasLeft(DWORD state)
        {
            switch (state)
            {
            case SERVICE_STOPPED:
                return "it is stopped, start it by hand (sc start HSMAgent)";
            case SERVICE_START_PENDING:
                return "it is still starting, and may come up by itself: look at it (sc query HSMAgent), and start it by hand"
                       " (sc start HSMAgent) if it ends stopped";
            case SERVICE_STOP_PENDING:
                return "it is still stopping: start it by hand (sc start HSMAgent) once it has stopped";
            case SERVICE_RUNNING:
                return "it is running, later than its gate: look at it (sc query HSMAgent)";
            default:
                return "its state is another, or could not be read (sc query HSMAgent): start it by hand (sc start HSMAgent) if it is stopped";
            }
        }
    } // namespace

    // The size of the registration is asked for first: a call with no buffer fails with
    // ERROR_INSUFFICIENT_BUFFER by design, and that call is not a failure. The registration can grow
    // between two calls (the service is reconfigured meanwhile), so a buffer that turns out too short
    // is asked for again.
    DWORD ReadServiceRegistration(SC_HANDLE service, ServiceRegistration& registration)
    {
        std::vector<BYTE> buffer;
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            DWORD needed = 0;
            if (QueryServiceConfigW(service, buffer.empty() ? nullptr : reinterpret_cast<QUERY_SERVICE_CONFIGW*>(buffer.data()),
                                    static_cast<DWORD>(buffer.size()), &needed))
            {
                const auto* config = reinterpret_cast<const QUERY_SERVICE_CONFIGW*>(buffer.data());
                registration.binary_path = config->lpBinaryPathName == nullptr ? std::wstring() : config->lpBinaryPathName;
                registration.start_type = config->dwStartType;
                return ERROR_SUCCESS;
            }

            // Too small: the size is known now, and the registration is read into a buffer of it.
            const DWORD code = GetLastError();
            if (code != ERROR_INSUFFICIENT_BUFFER || needed == 0)
                return code;
            buffer.assign(needed, 0);
        }
        return ERROR_INSUFFICIENT_BUFFER;
    }

    ScopedPrivilege::ScopedPrivilege(const wchar_t* name, bool on)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token_))
        {
            error_ = GetLastError();
            return;
        }
        TOKEN_PRIVILEGES asked = {};
        asked.PrivilegeCount = 1;
        asked.Privileges[0].Attributes = on ? SE_PRIVILEGE_ENABLED : 0;
        if (!LookupPrivilegeValueW(nullptr, name, &asked.Privileges[0].Luid))
        {
            error_ = GetLastError();
            return;
        }

        // The state before goes into a buffer that holds every privilege of the token. The first
        // call has no buffer on purpose: it fails, and tells the size.
        DWORD size = 0;
        GetTokenInformation(token_, TokenPrivileges, nullptr, 0, &size);
        before_.assign(size > sizeof(TOKEN_PRIVILEGES) ? size : sizeof(TOKEN_PRIVILEGES), 0);

        SetLastError(ERROR_SUCCESS);
        DWORD returned = 0;
        if (!AdjustTokenPrivileges(token_, FALSE, &asked, static_cast<DWORD>(before_.size()),
                                   reinterpret_cast<TOKEN_PRIVILEGES*>(before_.data()), &returned))
        {
            error_ = GetLastError();
            before_.clear();
            return;
        }
        // The call answers success for a privilege the token does not hold too: the error says.
        error_ = GetLastError();
        if (error_ != ERROR_SUCCESS)
            before_.clear();
    }

    ScopedPrivilege::~ScopedPrivilege()
    {
        if (!before_.empty())
            AdjustTokenPrivileges(token_, FALSE, reinterpret_cast<TOKEN_PRIVILEGES*>(before_.data()), 0, nullptr, nullptr);
        if (token_ != nullptr)
            CloseHandle(token_);
    }

    HANDLE OpenServiceProcess(DWORD process_id, DWORD access, DWORD& error)
    {
        error = ERROR_SUCCESS;
        HANDLE process = OpenProcess(access, FALSE, process_id);
        if (process != nullptr)
            return process;
        error = GetLastError();
        if (error != ERROR_ACCESS_DENIED)
            return nullptr;

        // Refused for access: once more with the privilege switched on, for this call alone.
        const ScopedPrivilege debug(L"SeDebugPrivilege");
        if (!debug.switched())
            return nullptr;
        process = OpenProcess(access, FALSE, process_id);
        if (process == nullptr)
            error = GetLastError();
        return process;
    }

    UpdateLock::UpdateLock(const std::wstring& lock_path)
    {
        // The file is opened without sharing, so a second open while one is held is refused, and
        // deleted as its handle closes, so an update that ended — or died — leaves nothing to be
        // cleared. DELETE is asked for explicitly: without it the handle would not delete the
        // file on close. The handle is kept only when taken: `file_` is null or a handle to
        // close, never INVALID_HANDLE_VALUE.
        SetLastError(ERROR_SUCCESS);
        const HANDLE file = CreateFileW(lock_path.c_str(), DELETE | GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_ALWAYS,
                                        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            error_ = GetLastError();

            // Refused for access. A file being deleted (the holder's handle carries
            // FILE_FLAG_DELETE_ON_CLOSE) refuses to be opened, and only its holder puts it in that
            // state; one held without sharing is refused as well. What a file the token cannot even
            // see — a directory that keeps the token out — answers is not told apart from the rest:
            // the lock is NotTaken, and the error says so. (--update has passed the checks of
            // Prepare by here — the exe, elevation, the service — so an ordinary mistake has said
            // what to do already, and what is left is the machine's own to explain.) Only an
            // account the data directory admits can hold the file, and the only one that takes it
            // is --update.
            if ((error_ == ERROR_ACCESS_DENIED || error_ == ERROR_SHARING_VIOLATION) && IsFile(lock_path))
            {
                error_ = ERROR_SUCCESS;
                state_ = State::HeldByAnother;
            }
            return;
        }
        file_ = file;
        state_ = State::Taken;
    }

    UpdateLock::~UpdateLock()
    {
        if (file_ != nullptr)
            CloseHandle(file_); // the file goes with it: the handle carries FILE_FLAG_DELETE_ON_CLOSE
    }

    std::unique_ptr<ServiceControl> ScmServiceControlFor(SC_HANDLE service, const ApplyLogFn& log)
    {
        return std::make_unique<ScmServiceControl>(service, log);
    }

    int ApplyStagedUpdate(const UpdateFiles& files, ServiceControl& service, const UpdateVersions& versions, const ApplyHooks& hooks)
    {
        const auto info = [&hooks](const std::string& message) {
            if (hooks.log)
                hooks.log(false, message);
        };
        const auto error = [&hooks](const std::string& message) {
            if (hooks.log)
                hooks.log(true, message);
        };

        // The staged file is of no use once the update is given up before the swap. It is let go of
        // first: held without sharing, it could not be deleted.
        const auto discard_staged = [&hooks, &files] {
            if (hooks.release_staged)
                hooks.release_staged();
            DeleteFileW(files.new_exe.c_str());
        };

        // A service that would not stop, so that nothing can be started on the binary in place.
        // The previous binary goes back for its next start, and nothing is started now. Exit code
        // 1, not a rollback: whatever runs goes on running until someone stops it.
        const auto left_running = [&](const std::string& why) {
            bool failed_removed = false;
            const bool back = PutPreviousBack(files, failed_removed);
            error("update: " + why + "; " +
                  std::string(back ? "the previous binary is back as hsm-agent.exe and runs at the next start of the service"
                                  : "the new binary is left as hsm-agent.exe, there was no previous one to put back") +
                  std::string(back && !failed_removed ? "; the failed binary stays as hsm-agent.new.exe until then" : "") +
                  ": stop the service (sc stop HSMAgent) or restart the machine, then start it");
            return 1;
        };

        // The service is stopped. The new binary back to hsm-agent.new.exe, the previous one back as
        // hsm-agent.exe and, when it was running before the update, started again — by this process.
        // Exit code 2, apart from 1: what failed is the new version, not the machine. It is 1 when
        // the previous version does not run in the end: 2 promises an orchestrator that the machine
        // is as it was.
        const auto rolled_back = [&](bool was_running) {
            bool failed_removed = false;
            if (!PutPreviousBack(files, failed_removed))
            {
                error("update: rollback: hsm-agent.old.exe is gone or could not be put back as hsm-agent.exe; the new binary is left as"
                      " hsm-agent.exe; run the install script of the previous release to go back to it");
                return 1;
            }
            if (!failed_removed)
                error("update: the failed binary could not be removed: it stays as hsm-agent.new.exe until the next start of the service");

            if (was_running)
            {
                DWORD start_error = ERROR_SUCCESS;
                const StartOutcome start = StartOnTheBinaryInPlace(service, kStartAttempts, start_error, info);
                if (start == StartOutcome::WouldNotStop)
                {
                    error("update: rollback: the previous binary is back as hsm-agent.exe, but the HSMAgent service would not stop for its"
                          " start on it: stop it (sc stop HSMAgent), then start it");
                    return 1;
                }
                if (start != StartOutcome::Started)
                {
                    // What was started on the last try is not stopped: it may still come up.
                    error("update: rollback: the previous binary is back as hsm-agent.exe, but the HSMAgent service did not come up on it"
                          " (error " + std::to_string(start_error) + "): " + HowTheServiceWasLeft(service.State()));
                    return 1;
                }
            }

            error("update: rolled back to " + versions.previous);
            return kUpdateRolledBackExitCode;
        };

        // --- Nothing to apply, or the service is not the one the swap reaches -------------------

        if (files.exe.empty())
        {
            error("update: cannot resolve the install directory of hsm-agent.exe; nothing is changed");
            return 1;
        }
        if (!IsFile(files.new_exe))
        {
            error("update: nothing is staged as " + Narrow(files.new_exe) + "; nothing is changed");
            discard_staged();
            return 1;
        }

        const ServiceBinaryMatch match = service.RunsExe(files.exe);
        if (match != ServiceBinaryMatch::Same)
        {
            // A service registered with another binary (a manual install from another folder, a
            // copy run from a downloaded bundle) would go on running that one, and the health gate
            // would pass on it: the update would be reported a success that never reached the service.
            error(match == ServiceBinaryMatch::Different
                      ? "update: the HSMAgent service is registered with another binary than " + Narrow(files.exe) +
                            ", the one --update replaces; nothing is changed. Run the install script of a downloaded bundle instead"
                      : "update: cannot tell whether the HSMAgent service is registered with " + Narrow(files.exe) + "; nothing is changed");
            discard_staged();
            return 1;
        }

        // --- Stop the service ------------------------------------------------------------------
        // A service that was running must be running again if the swap fails; one that was
        // stopped stays stopped. Which it was is read here, once: a state that cannot be read is
        // not taken for "running" (State() answers 0 then), which would have a service that was
        // stopped started by the rollback, and left running after the gate.
        const DWORD state_before = service.State();
        if (state_before == 0)
        {
            error("update: cannot read the state of the HSMAgent service; nothing is changed");
            discard_staged();
            return 1;
        }
        const bool was_running = state_before != SERVICE_STOPPED;

        if (was_running)
            info("update: stopping the HSMAgent service (up to 60 s)");
        if (!service.Stop(kStopTimeoutMs))
        {
            // Left as it is: a service that is still stopping cannot be started, and the staged
            // binary is of no use without the swap.
            error("update: cannot stop the HSMAgent service (it did not stop in time, or refused the stop); nothing is changed");
            discard_staged();
            return 1;
        }

        if (was_running)
            info("update: the HSMAgent service is stopped");

        // A failure between the stop and the swap. The old binary is where it was, so the old
        // version runs again if it was running: an update that changed nothing must not leave the
        // agent down.
        const auto interrupted = [&]() {
            if (!was_running)
                return 1;
            const DWORD code = service.TryStart();
            if (code != ERROR_SUCCESS && code != ERROR_SERVICE_ALREADY_RUNNING)
                error("update: the HSMAgent service could not be started again (error " + std::to_string(code) + "): it is stopped, start it");
            return 1;
        };

        // --- The rename dance -------------------------------------------------------------------
        // Rename, never delete: this process is the installed binary itself, which Windows lets
        // be renamed but not removed while it runs. The staged file is let go of here, no sooner:
        // the service is stopped, so nothing starts to delete it as a leftover, and the rename
        // needs it closed.
        if (hooks.release_staged)
            hooks.release_staged();
        DeleteFileW(files.old_exe.c_str()); // a stale .old of an earlier update
        if (!Move(files.exe, files.old_exe))
        {
            error("update: cannot rename hsm-agent.exe to hsm-agent.old.exe (error " + LastError() + "); nothing is changed");
            DeleteFileW(files.new_exe.c_str());
            return interrupted();
        }

        if (!Move(files.new_exe, files.exe))
        {
            const std::string code = LastError();
            // Try to restore the old binary.
            const bool restored = Move(files.old_exe, files.exe);
            error("update: cannot rename hsm-agent.new.exe to hsm-agent.exe (error " + code + ")" +
                  std::string(restored ? "; the previous binary is back in place"
                                       : "; the previous binary could not be put back either: hsm-agent.exe is missing,"
                                         " rename hsm-agent.old.exe to hsm-agent.exe or run the install script again"));
            if (!restored)
                return 1; // nothing to start: both files stay where they are for the manual repair

            DeleteFileW(files.new_exe.c_str());
            return interrupted();
        }

        info("update: binary swapped");

        // --- Start, and the health gate ----------------------------------------------------------
        // Only a start of this own goes through the gate (StartOnTheBinaryInPlace, which waits and
        // says so): what reaches RUNNING is then known to be the new binary.
        DWORD start_error = ERROR_SUCCESS;
        const StartOutcome start = StartOnTheBinaryInPlace(service, 1, start_error, info);
        if (start == StartOutcome::WouldNotStop)
            return left_running("the HSMAgent service, started again by something else during the swap, would not stop within 60 s");

        if (start != StartOutcome::Started)
        {
            // Stop whatever the new version is doing, so that its binary can go back. One that is
            // not stopped then is left running: that is not a rollback.
            error(start == StartOutcome::NotRunning
                      ? "update: version " + versions.offered + " did not reach RUNNING within 30 s"
                      : "update: the HSMAgent service does not start with version " + versions.offered +
                            " (error " + std::to_string(start_error) + ")");
            if (!service.Stop(kRollbackStopMs))
                return left_running("the new version is not stopped 15 s after the health gate failed and may still be running");

            return rolled_back(was_running);
        }

        if (was_running)
        {
            info("update: version " + versions.offered + " is running (the previous one was " + versions.previous + ")");
            return 0;
        }

        // The gate had to start the service. One that was stopped before the update is stopped
        // again: the update leaves the machine as its administrator had it.
        info("update: version " + versions.offered + " passed its health gate (the previous one was " + versions.previous + ")");
        info("update: the HSMAgent service was stopped before the update: stopping it again");
        if (!service.Stop(kStopTimeoutMs))
            error("update: the HSMAgent service, stopped before the update, could not be stopped again: it runs the new version;"
                  " stop it (sc stop HSMAgent)");
        return 0;
    }

    // ---- --restart-service: bounce the service to apply a config change (no binary swap) ----------

    int RunRestartService()
    {
        const auto log = [](const std::string& message) {
            std::cerr << "hsm-agent: " << message << '\n';
            Report(EVENTLOG_INFORMATION_TYPE, message);
        };
        const auto log_err = [](const std::string& message) {
            std::cerr << "hsm-agent: " << message << '\n';
            Report(EVENTLOG_ERROR_TYPE, message);
        };

        SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
        if (!scm)
        {
            log_err("restart: cannot open SCM");
            return 1;
        }

        SC_HANDLE svc = OpenServiceW(scm, kServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
        if (!svc)
        {
            CloseServiceHandle(scm);
            log_err("restart: cannot open HSMAgent service");
            return 1;
        }

        // The caller RequestStop()s right after spawning us, so wait for the graceful shutdown to
        // finish before starting a fresh process (which re-reads config.json).
        log("restart: waiting for HSMAgent to stop (up to 60 s)...");
        if (!WaitForServiceState(svc, SERVICE_STOPPED, 60000))
        {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
            log_err("restart: HSMAgent did not stop within 60 s — leaving it as-is");
            return 1;
        }

        if (!StartServiceW(svc, 0, nullptr))
        {
            const DWORD err = GetLastError();
            // ALREADY_RUNNING: a second --restart-service helper (several groups toggled in one
            // response) already started it — that is success, not failure.
            if (err != ERROR_SERVICE_ALREADY_RUNNING)
            {
                CloseServiceHandle(svc);
                CloseServiceHandle(scm);
                log_err("restart: StartService failed (" + std::to_string(err) + ") — service is stopped");
                return 1;
            }
        }

        log("restart: HSMAgent restarted to apply a configuration change");
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
        return 0;
    }

    bool SpawnRestartService()
    {
        const std::wstring exe_path = CurrentExePath();
        if (exe_path.empty())
            return false;

        std::wstring cmd_line = L"\"" + exe_path + L"\" --restart-service";
        STARTUPINFOW si = {};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi = {};
        if (!CreateProcessW(nullptr, cmd_line.data(), nullptr, nullptr, FALSE, DETACHED_PROCESS | CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi))
            return false;

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return true;
    }

} // namespace hsm::agent
