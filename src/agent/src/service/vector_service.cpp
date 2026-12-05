// The agent's Vector lifecycle (product logs, #2040): install, update and removal. No Win32 call is
// made here; the SCM is behind ServiceManager (vector_service_win.cpp in production, a fake in the
// unit tests), so every branch of the lifecycle is tested without registering a service.

#include "agent/vector_service.hpp"

#include <algorithm>
#include <cwctype>
#include <system_error>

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

        // Copy `source` into a fresh sibling of `target`, then swap it in, so a failed copy leaves the
        // previous Vector in place rather than a half-written folder. `<target>.old` is the only copy
        // of the previous Vector while the swap runs: it is deleted only once `target` is in place,
        // and a swap interrupted earlier (target missing, `.old` present) is undone first.
        bool ReplaceFolder(const fs::path& source, const fs::path& target, std::string& error)
        {
            std::error_code ec;
            fs::path staging = target;
            staging += L".new";
            fs::path previous = target;
            previous += L".old";

            if (!Exists(target) && Exists(previous))
            {
                fs::rename(previous, target, ec);
                if (ec)
                {
                    error = "the previous Vector is in " + Utf8(previous) + " and cannot be moved back to " +
                            Utf8(target) + ": " + ec.message();
                    return false;
                }
            }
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
                fs::rename(target, previous, ec);
                if (ec)
                {
                    error = "cannot move the installed " + Utf8(target) + " aside: " + ec.message();
                    fs::remove_all(staging, ec);
                    return false;
                }
            }
            fs::rename(staging, target, ec);
            if (ec)
            {
                error = "cannot move " + Utf8(staging) + " to " + Utf8(target) + ": " + ec.message();
                if (had_target)
                {
                    std::error_code restore;
                    fs::rename(previous, target, restore);
                    if (restore)
                        error += "; moving the previous Vector back failed too (" + restore.message() +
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
            for (const fs::path& dir : { layout.state_dir, layout.ConfigDir(), layout.DataDir() })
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
               L"\" --watch-config --threads 2";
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
        spec.name = kServiceName;
        spec.display_name = kServiceDisplayName;
        spec.description = kServiceDescription;
        spec.command_line = VectorCommandLine(layout);
        spec.start_type = StartType::Manual;
        spec.restart_delays = { milliseconds(5000), milliseconds(5000), milliseconds(60000) };
        spec.reset_period = std::chrono::hours(24);
        return spec;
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
        const bool copy = source != nullptr && !SameFolder(*source, layout.install_dir);
        if (!copy && !fs::is_regular_file(layout.Executable(), ec))
        {
            log.push_back("no Vector in this agent bundle: the log shipper is not installed");
            return true;
        }

        ServiceState state;
        if (!host.scm.Query(kServiceName, state, error))
            return false;
        const ServiceSpec spec = MakeVectorServiceSpec(layout);

        if (!state.exists)
        {
            if (copy)
            {
                if (!ReplaceFolder(*source, layout.install_dir, error))
                    return false;
                log.push_back("Vector copied to " + Utf8(layout.install_dir));
            }
            if (!EnsureStateDirectories(host, layout, log, error))
                return false;
            if (!host.scm.Create(spec, error))
                return false;
            log.push_back("service HsmVector registered (manual start, not started)");
            return true;
        }

        // An update of the binary. A Vector stopping after its drain may exit non-zero, which the SCM
        // counts as a failure and answers with a restart of whatever binary is in place, in the middle
        // of the swap; an automatic-start service could also be started by anyone. So the service is
        // disabled and its failure actions cleared first, and both are put back at the end.
        const bool suspend = copy;
        const bool was_running = state.running;
        const StartType saved_start = state.start_type;
        bool suspended = false;

        // A step that fails after the suspension must not leave Vector disabled or, if it was shipping,
        // stopped: restore the failure actions, the start type and the running state (the previous
        // binary is still in place when the swap failed) and report every failure.
        const auto fail = [&]() {
            if (!suspended)
                return false;
            std::string restore_error;
            if (!host.scm.Reconfigure(spec, restore_error))
                error += "; restoring the HsmVector settings failed too: " + restore_error;
            restore_error.clear();
            if (!host.scm.SetStartType(kServiceName, saved_start, restore_error))
                error += "; restoring the HsmVector start type (" + std::string(StartTypeName(saved_start)) +
                         ") failed too: " + restore_error;
            restore_error.clear();
            if (was_running && !host.scm.Start(kServiceName, restore_error))
                error += "; starting HsmVector again failed too: " + restore_error;
            return false;
        };

        if (suspend)
        {
            if (!host.scm.SetStartType(kServiceName, StartType::Disabled, error))
                return false;
            suspended = true;
            if (!host.scm.ClearFailureActions(kServiceName, error))
                return fail();
            if (was_running)
            {
                if (!host.scm.Stop(kServiceName, host.stop_timeout, error))
                    return fail();
                log.push_back("stopped HsmVector to replace its binary");
            }
            if (!ReplaceFolder(*source, layout.install_dir, error))
                return fail();
            log.push_back("Vector copied to " + Utf8(layout.install_dir));
        }

        if (!EnsureStateDirectories(host, layout, log, error))
            return fail();
        if (!host.scm.Reconfigure(spec, error))
            return fail();
        if (suspend)
        {
            if (!host.scm.SetStartType(kServiceName, saved_start, error))
                return fail();
            suspended = false;
        }
        log.push_back(std::string("service HsmVector updated (start type ") + StartTypeName(saved_start) + " kept)");

        if (suspend && was_running)
        {
            if (!host.scm.Start(kServiceName, error))
                return false;
            log.push_back("HsmVector started again");
        }
        return true;
    }

    bool UninstallVector(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                         std::string& error)
    {
        ServiceState state;
        if (!host.scm.Query(kServiceName, state, error))
            return false;
        std::optional<fs::path> installed;
        if (state.exists)
        {
            installed = VectorFolderFromCommandLine(state.command_line);
            if (state.running && !host.scm.Stop(kServiceName, host.stop_timeout, error))
                return false;
            if (!host.scm.Delete(kServiceName, error))
                return false;
            log.push_back("service HsmVector removed");
        }

        std::error_code ec;
        bool removed = false;
        std::vector<fs::path> dirs{ layout.ConfigDir() };
        if (installed)
            dirs.push_back(*installed);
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
        // The folder beside this exe is deleted only as the one the service ran from: run from an agent
        // bundle, it is the bundle's own copy.
        if (Exists(layout.install_dir) && !(installed && SameFolder(*installed, layout.install_dir)))
            log.push_back("left " + Utf8(layout.install_dir) + ": HsmVector did not run from it");
        return true;
    }
} // namespace hsm::agent::vector
