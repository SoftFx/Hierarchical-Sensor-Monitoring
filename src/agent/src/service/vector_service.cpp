// The agent's Vector lifecycle (product logs, #2040): install, update and removal. No Win32 call is
// made here; the SCM is behind ServiceManager (vector_service_win.cpp in production, a fake in the
// unit tests), so every branch of the lifecycle is tested without registering a service.

#include "agent/vector_service.hpp"

#include <algorithm>
#include <cwctype>
#include <system_error>
#include <thread>

namespace hsm::agent::vector
{
    namespace fs = std::filesystem;

    namespace
    {
        std::string Utf8(const fs::path& path) { return path.u8string(); }

        bool Exists(const fs::path& path)
        {
            std::error_code ec;
            return fs::exists(fs::symlink_status(path, ec));
        }

        fs::path Sibling(const fs::path& target, const wchar_t* suffix)
        {
            fs::path sibling = target;
            sibling += suffix;
            return sibling;
        }

        // How long a rename of the swap is retried while the folder is locked, and the first wait
        // (doubled after each attempt, the last one cut to the budget: 100, 200, 400, 800, 1600, 3200
        // and 3700 ms, eight attempts). Just after a process exits Windows may still hold its image
        // section, and an antivirus or the indexer opens a freshly copied or just run exe for a scan;
        // both usually let go within a second or two. Ten seconds is several times that, and still
        // fails a lasting lock (a shell whose current directory is in the folder, a program
        // left running from it) while the operator waits.
        constexpr std::chrono::milliseconds kRenameRetryBudget{ 10000 };
        constexpr std::chrono::milliseconds kRenameFirstWait{ 100 };

        // ERROR_ACCESS_DENIED (a folder with a file open without FILE_SHARE_DELETE inside, or an image
        // section not yet released) and ERROR_SHARING_VIOLATION: what a short-lived handle causes.
        bool IsTransientLock(const std::error_code& ec)
        {
            constexpr int kAccessDenied = 5;
            constexpr int kSharingViolation = 32;
            return ec.category() == std::system_category() && (ec.value() == kAccessDenied || ec.value() == kSharingViolation);
        }

        std::string SecondsText(std::chrono::milliseconds duration)
        {
            const auto ms = duration.count();
            std::string text = std::to_string(ms / 1000);
            if (ms % 1000 >= 100)
                text += "." + std::to_string((ms % 1000) / 100);
            return text + " s";
        }

        // `from` renamed to `to`, retried on a transient lock only, every other error at once. `ec_` is
        // the last error; `Failure` turns it into the text of the error the caller reports.
        class FolderMove
        {
        public:
            FolderMove(const VectorHost& host, std::vector<std::string>* log) : host_(host), log_(log) {}

            bool Run(const fs::path& from, const fs::path& to)
            {
                waited_ = std::chrono::milliseconds(0);
                auto wait = kRenameFirstWait;
                for (;;)
                {
                    ec_.clear();
                    if (host_.rename)
                        host_.rename(from, to, ec_);
                    else
                        fs::rename(from, to, ec_);
                    if (!ec_)
                    {
                        if (waited_.count() > 0 && log_ != nullptr)
                            log_->push_back("moving " + Utf8(from) + " to " + Utf8(to) + " succeeded after " +
                                            SecondsText(waited_) + " of retries: it was locked");
                        return true;
                    }
                    if (!IsTransientLock(ec_) || waited_ >= kRenameRetryBudget)
                        return false;
                    const auto step = (std::min)(wait, kRenameRetryBudget - waited_);
                    if (host_.sleep)
                        host_.sleep(step);
                    else
                        std::this_thread::sleep_for(step);
                    waited_ += step;
                    wait *= 2;
                }
            }

            std::string Failure() const
            {
                std::string text = ec_.message();
                if (waited_.count() > 0)
                    text += " (still failing after " + SecondsText(waited_) + " of retries)";
                return text;
            }

        private:
            const VectorHost& host_;
            std::vector<std::string>* log_;
            std::error_code ec_;
            std::chrono::milliseconds waited_{ 0 };
        };

        // A swap interrupted after the installed folder was moved aside leaves `<target>.old` as the only
        // copy of the previous Vector: move it back.
        bool RecoverInterruptedSwap(const VectorHost& host, const fs::path& target, std::vector<std::string>* log,
                                    std::string& error)
        {
            const fs::path previous = Sibling(target, L".old");
            if (Exists(target) || !Exists(previous))
                return true;
            FolderMove move(host, log);
            if (!move.Run(previous, target))
            {
                error = "the previous Vector is in " + Utf8(previous) + " and cannot be moved back to " +
                        Utf8(target) + ": " + move.Failure();
                return false;
            }
            if (log != nullptr)
                log->push_back("an interrupted Vector update was undone: " + Utf8(previous) + " moved back");
            return true;
        }

        // Copy `source` into a fresh sibling of `target`, then swap it in, so a failed copy leaves the
        // previous Vector in place rather than a half-written folder. `<target>.old` is the only copy
        // of the previous Vector while the swap runs: it is deleted only once `target` is in place,
        // and a swap interrupted earlier (target missing, `.old` present) is undone first. Each rename
        // waits out a transient lock (`FolderMove`).
        bool ReplaceFolder(const VectorHost& host, const fs::path& source, const fs::path& target,
                           std::vector<std::string>& log, std::string& error)
        {
            std::error_code ec;
            const fs::path staging = Sibling(target, L".new");
            const fs::path previous = Sibling(target, L".old");

            if (!RecoverInterruptedSwap(host, target, nullptr, error))
                return false;
            fs::remove_all(staging, ec);
            if (Exists(target))
                fs::remove_all(previous, ec); // a leftover of an earlier successful swap
            ec.clear();

            fs::create_directories(staging, ec);
            if (!ec)
                fs::copy(source, staging, fs::copy_options::recursive | fs::copy_options::overwrite_existing, ec);
            if (ec)
            {
                error = "cannot copy " + Utf8(source) + " to " + Utf8(staging) + ": " + ec.message();
                fs::remove_all(staging, ec);
                return false;
            }

            const bool had_target = Exists(target);
            if (had_target)
            {
                FolderMove aside(host, &log);
                if (!aside.Run(target, previous))
                {
                    error = "cannot move the installed " + Utf8(target) + " aside: " + aside.Failure();
                    fs::remove_all(staging, ec);
                    return false;
                }
            }
            FolderMove in(host, &log);
            if (!in.Run(staging, target))
            {
                error = "cannot move " + Utf8(staging) + " to " + Utf8(target) + ": " + in.Failure();
                if (had_target)
                {
                    FolderMove back(host, &log);
                    if (!back.Run(previous, target))
                        error += "; moving the previous Vector back failed too (" + back.Failure() +
                                 "): it is in " + Utf8(previous);
                }
                return false;
            }
            fs::remove_all(previous, ec); // best effort: a leftover .old folder is harmless now
            return true;
        }

        bool EnsureStateDirectories(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                                    std::string& error)
        {
            // The production callback creates the state directory itself, refusing anything a
            // non-admin could have planted on the way (vector_state_acl.hpp); the subfolders created
            // after it inherit its protected DACL.
            if (host.protect_directory && !host.protect_directory(layout.state_dir, error))
                return false;
            std::error_code ec;
            // The local folder too (#2118 part 8): Vector does not start without it.
            for (const fs::path& dir : { layout.state_dir, layout.ConfigDir(), layout.LocalDir(), layout.DataDir() })
            {
                fs::create_directories(dir, ec);
                if (ec)
                {
                    error = "cannot create " + Utf8(dir) + ": " + ec.message();
                    return false;
                }
            }
            log.push_back("Vector configuration " + Utf8(layout.ConfigDir()) + ", data " + Utf8(layout.DataDir()));
            return true;
        }

        bool SameFolder(const fs::path& a, const fs::path& b)
        {
            std::error_code ec;
            return fs::exists(a, ec) && fs::exists(b, ec) && fs::equivalent(a, b, ec) && !ec;
        }

        bool EqualsIgnoreCase(const std::wstring& a, const wchar_t* b)
        {
            const std::wstring other(b);
            return a.size() == other.size() &&
                   std::equal(a.begin(), a.end(), other.begin(),
                       [](wchar_t x, wchar_t y) { return std::towlower(x) == std::towlower(y); });
        }

        const char* StartTypeName(StartType type)
        {
            switch (type)
            {
            case StartType::Automatic: return "automatic";
            case StartType::Disabled: return "disabled";
            case StartType::Manual:
            default: return "manual";
            }
        }
    } // namespace

    std::wstring VectorCommandLine(const VectorLayout& layout)
    {
        return L"\"" + layout.Executable().wstring() + L"\" --config-dir \"" + layout.ConfigDir().wstring() +
               L"\" --config-dir \"" + layout.LocalDir().wstring() + L"\" --watch-config --threads 2";
    }

    std::optional<fs::path> VectorFolderFromCommandLine(const std::wstring& command_line)
    {
        if (command_line.size() < 2 || command_line[0] != L'"')
            return std::nullopt;
        const std::size_t close = command_line.find(L'"', 1);
        if (close == std::wstring::npos)
            return std::nullopt;
        const fs::path exe(command_line.substr(1, close - 1));
        if (!exe.is_absolute() || !EqualsIgnoreCase(exe.filename().wstring(), L"vector.exe"))
            return std::nullopt;
        const fs::path bin = exe.parent_path();
        if (!EqualsIgnoreCase(bin.filename().wstring(), L"bin"))
            return std::nullopt;
        const fs::path folder = bin.parent_path();
        if (!EqualsIgnoreCase(folder.filename().wstring(), L"vector") || folder == folder.root_path())
            return std::nullopt;
        return folder;
    }

    ServiceSpec MakeVectorServiceSpec(const VectorLayout& layout)
    {
        using std::chrono::milliseconds;
        ServiceSpec spec;
        spec.name = layout.service_name;
        spec.display_name = kServiceDisplayName;
        spec.description = kServiceDescription;
        spec.command_line = VectorCommandLine(layout);
        spec.start_type = StartType::Manual;
        spec.restart_delays = { milliseconds(5000), milliseconds(5000), milliseconds(60000) };
        spec.reset_period = std::chrono::hours(24);
        // A virtual account (owner decision 2, 2026-12-05): the configuration Vector runs comes from the
        // server and may run commands, so it gets only what the install grants it (vector_acl.hpp) and
        // the one privilege that lets it pass through the folders above them.
        spec.account = L"NT SERVICE\\" + layout.service_name;
        spec.required_privileges = { L"SeChangeNotifyPrivilege" };
        spec.sid_type = layout.sid_type;
        return spec;
    }

    bool StopAndWait(StopPort& port, std::chrono::milliseconds timeout, std::string& error)
    {
        constexpr std::uint32_t kCannotAcceptControl = 1061; // ERROR_SERVICE_CANNOT_ACCEPT_CTRL
        constexpr std::uint32_t kNotActive = 1062;           // ERROR_SERVICE_NOT_ACTIVE
        constexpr std::uint32_t kRequestTimeout = 1053;      // ERROR_SERVICE_REQUEST_TIMEOUT
        const auto deadline = port.Now() + timeout;
        const std::string seconds = std::to_string(timeout.count() / 1000);
        const auto poll = std::chrono::milliseconds(250);

        std::uint32_t seen_pid = 0;      // the last process id the service reported
        bool opened = false;             // whether seen_pid is opened for waiting
        std::uint32_t open_error = 0;    // why it could not be opened
        for (;;)
        {
            std::uint32_t state = 0;
            std::uint32_t pid = 0;
            if (!port.QueryStatus(state, pid, error))
                return false;
            if (pid != 0 && pid != seen_pid)
            {
                seen_pid = pid;
                opened = port.OpenProcess(pid, open_error);
            }
            if (state == service_state::kStopped)
            {
                if (seen_pid == 0)
                    return true;
                if (opened)
                {
                    const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - port.Now());
                    if (port.WaitProcess(left.count() > 0 ? left : std::chrono::milliseconds(0)))
                        return true;
                    error = "the HsmVector process " + std::to_string(seen_pid) + " did not exit within " + seconds + " s";
                    return false;
                }
                // Not opened (access denied, say): poll for it rather than assume it is gone.
                if (!port.ProcessExists(seen_pid))
                    return true;
                if (port.Now() >= deadline)
                {
                    error = "the HsmVector process " + std::to_string(seen_pid) + " is still there after " + seconds +
                            " s and could not be opened to wait for it (error " + std::to_string(open_error) + ")";
                    return false;
                }
                port.Sleep(poll);
                continue;
            }
            if (state == service_state::kRunning || state == service_state::kPaused)
            {
                std::uint32_t code = 0;
                // Not accepting controls yet (still starting) or already stopping: wait.
                if (!port.SendStop(code) && code != kNotActive && code != kCannotAcceptControl && code != kRequestTimeout)
                {
                    error = "stopping the HsmVector service failed (error " + std::to_string(code) + ")";
                    return false;
                }
            }
            if (port.Now() >= deadline)
            {
                error = "the HsmVector service did not stop within " + seconds + " s";
                return false;
            }
            port.Sleep(poll);
        }
    }

    bool InstallVector(VectorHost& host, const VectorLayout& layout, const fs::path* source,
                       std::vector<std::string>& log, std::string& error)
    {
        std::error_code ec;
        if (source != nullptr && !fs::is_regular_file(*source / L"bin" / L"vector.exe", ec))
        {
            error = "no bin\\vector.exe in " + Utf8(*source);
            return false;
        }
        // Before anything looks at the installed folder: it may be in `.old` from a killed update.
        if (!RecoverInterruptedSwap(host, layout.install_dir, &log, error))
            return false;
        const bool copy = source != nullptr && !SameFolder(*source, layout.install_dir);
        if (!copy && !fs::is_regular_file(layout.Executable(), ec))
        {
            log.push_back("no Vector in this agent bundle: the log shipper is not installed");
            return true;
        }

        ServiceState state;
        if (!host.scm.Query(layout.service_name, state, error))
            return false;
        const ServiceSpec spec = MakeVectorServiceSpec(layout);

        if (!state.exists)
        {
            if (!EnsureStateDirectories(host, layout, log, error))
                return false;
            if (copy)
            {
                if (!ReplaceFolder(host, *source, layout.install_dir, log, error))
                    return false;
                log.push_back("Vector copied to " + Utf8(layout.install_dir));
            }
            if (!host.scm.Create(spec, error))
                return false;
            log.push_back("service HsmVector registered (manual start, not started)");
            return true;
        }

        // An existing service is suspended for the whole step. A Vector stopping after its drain may
        // exit non-zero, which the SCM counts as a failure and answers with a restart of whatever binary
        // is in place, in the middle of the swap; an automatic-start service could also be started by
        // anyone. So the service is disabled and its failure actions cleared first. What it was is saved
        // with the service before that, so an update killed half-way is finished by the next one.
        std::optional<Suspension> pending;
        if (!host.scm.LoadSuspension(layout.service_name, pending, error))
            return false;
        const Suspension saved = pending ? *pending : Suspension{ state.start_type, state.running };
        if (pending)
            log.push_back(std::string("finishing an interrupted HsmVector update (start type ") +
                          StartTypeName(saved.start_type) + (saved.running ? ", running)" : ", stopped)"));
        else if (!host.scm.SaveSuspension(layout.service_name, saved, error))
            return false;
        // An automatic service found stopped may be inside a failure-restart delay: it is to run. A
        // disabled one is never started, even if it was still running when it was disabled: the SCM
        // refuses it, and the administrator's choice stands.
        const bool start_after = saved.start_type != StartType::Disabled &&
                                 (saved.running || saved.start_type == StartType::Automatic);

        // Put back what the suspension changed; the record goes only when all of it worked.
        const auto restore = [&]() {
            std::string restore_error;
            bool restored = true;
            if (!host.scm.Reconfigure(spec, restore_error))
            {
                error += "; restoring the HsmVector settings failed too: " + restore_error;
                restored = false;
            }
            restore_error.clear();
            if (!host.scm.SetStartType(layout.service_name, saved.start_type, restore_error))
            {
                error += "; restoring the HsmVector start type (" + std::string(StartTypeName(saved.start_type)) +
                         ") failed too: " + restore_error;
                restored = false;
            }
            restore_error.clear();
            if (start_after && !host.scm.Start(layout.service_name, restore_error))
            {
                error += "; starting HsmVector again failed too: " + restore_error;
                restored = false;
            }
            restore_error.clear();
            if (restored && !host.scm.ClearSuspension(layout.service_name, restore_error))
                error += "; " + restore_error;
            return false;
        };

        if (!host.scm.SetStartType(layout.service_name, StartType::Disabled, error))
            return restore();
        if (!host.scm.ClearFailureActions(layout.service_name, error))
            return restore();
        if (state.running)
        {
            if (!host.scm.Stop(layout.service_name, host.stop_timeout, error))
                return restore();
            log.push_back("stopped HsmVector for the update");
        }

        // A state directory that must not be used: Vector is not started on it.
        if (!EnsureStateDirectories(host, layout, log, error))
        {
            error += "; HsmVector is left stopped and disabled: fix the state directory and run --install again";
            return false;
        }
        if (copy)
        {
            if (!ReplaceFolder(host, *source, layout.install_dir, log, error))
                return restore();
            log.push_back("Vector copied to " + Utf8(layout.install_dir));
        }
        if (!host.scm.Reconfigure(spec, error))
            return restore();
        if (!host.scm.SetStartType(layout.service_name, saved.start_type, error))
            return restore();
        log.push_back(std::string("service HsmVector updated (start type ") + StartTypeName(saved.start_type) + " kept)");
        if (start_after)
        {
            // The record stays on failure: the next --install starts it again.
            if (!host.scm.Start(layout.service_name, error))
                return false;
            log.push_back("HsmVector started");
        }
        std::string clear_error;
        if (!host.scm.ClearSuspension(layout.service_name, clear_error))
            log.push_back("the HsmVector update record could not be deleted (" + clear_error +
                          "); the next --install restores the same settings again");
        return true;
    }

    bool UninstallVector(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                         std::string& error)
    {
        ServiceState state;
        if (!host.scm.Query(layout.service_name, state, error))
            return false;
        std::optional<fs::path> installed;
        if (state.exists)
        {
            installed = VectorFolderFromCommandLine(state.command_line);
            // Without failure actions, so a Vector that exits non-zero on the stop is not restarted.
            if (state.running && (!host.scm.ClearFailureActions(layout.service_name, error) ||
                                  !host.scm.Stop(layout.service_name, host.stop_timeout, error)))
                return false;
            if (!host.scm.Delete(layout.service_name, error))
                return false;
            log.push_back("service HsmVector removed");
        }

        std::error_code ec;
        bool removed = false;
        // Everything but Vector's read positions and the local folder (#2118 part 8, the administrator's
        // own configuration): the logins (shared, and staging and handover, which hold copies of them) go
        // with the service.
        std::vector<fs::path> dirs{ layout.ConfigDir(), layout.IncomingDir(), layout.SharedDir(), layout.MetricsDir(),
                                    layout.StagingDir(), layout.HandoverDir(), layout.AppliedFile() };
        if (installed)
        {
            // The previous copy and the staging folder of an update killed half-way go with it.
            dirs.push_back(*installed);
            dirs.push_back(Sibling(*installed, L".old"));
            dirs.push_back(Sibling(*installed, L".new"));
        }
        for (const fs::path& dir : dirs)
        {
            removed = fs::remove_all(dir, ec) > 0 || removed;
            if (ec)
            {
                error = "cannot remove " + Utf8(dir) + ": " + ec.message();
                return false;
            }
        }
        if (removed)
            log.push_back("Vector removed; its data " + Utf8(layout.DataDir()) + " is kept");
        if (host.release_directory)
        {
            std::vector<std::string> notes;
            if (!host.release_directory(layout.state_dir, notes, error))
                return false;
            for (const auto& note : notes)
                log.push_back(note);
            log.push_back("HsmVector's access to " + Utf8(layout.state_dir) + " and " + Utf8(layout.ProductLogsRoot()) +
                          " taken back");
        }
        // The folder beside this exe is deleted only as the one the service ran from: run from an agent
        // bundle, it is the bundle's own copy.
        if (Exists(layout.install_dir) && !(installed && SameFolder(*installed, layout.install_dir)))
            log.push_back("left " + Utf8(layout.install_dir) + ": HsmVector did not run from it");
        return true;
    }
} // namespace hsm::agent::vector
