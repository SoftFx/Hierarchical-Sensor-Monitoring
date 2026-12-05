// The agent's Vector lifecycle (product logs, #2040): install, update and removal. No Win32 call is
// made here; the SCM is behind ServiceManager (vector_service_win.cpp in production, a fake in the
// unit tests), so every branch of the lifecycle is tested without registering a service.

#include "agent/vector_service.hpp"

#include <system_error>

namespace hsm::agent::vector
{
    namespace fs = std::filesystem;

    namespace
    {
        std::string Utf8(const fs::path& path) { return path.u8string(); }

        // Copy `source` into a fresh sibling of `target`, then swap it in, so a failed copy leaves the
        // previous Vector in place rather than a half-written folder.
        bool ReplaceFolder(const fs::path& source, const fs::path& target, std::string& error)
        {
            std::error_code ec;
            fs::path staging = target;
            staging += L".new";
            fs::path previous = target;
            previous += L".old";

            fs::remove_all(staging, ec);
            fs::remove_all(previous, ec);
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

            const bool had_target = fs::exists(target, ec);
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
                std::error_code restore;
                if (had_target)
                    fs::rename(previous, target, restore);
                return false;
            }
            fs::remove_all(previous, ec); // best effort: a leftover .old folder is harmless
            return true;
        }

        bool EnsureStateDirectories(VectorHost& host, const VectorLayout& layout, std::vector<std::string>& log,
                                    std::string& error)
        {
            std::error_code ec;
            fs::create_directories(layout.state_dir, ec);
            if (ec)
            {
                error = "cannot create " + Utf8(layout.state_dir) + ": " + ec.message();
                return false;
            }
            // Protect before the subfolders exist, so they inherit the protected DACL.
            if (host.protect_directory && !host.protect_directory(layout.state_dir, error))
                return false;
            for (const fs::path& dir : { layout.ConfigDir(), layout.DataDir() })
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
    } // namespace

    std::wstring VectorCommandLine(const VectorLayout& layout)
    {
        return L"\"" + layout.Executable().wstring() + L"\" --config-dir \"" + layout.ConfigDir().wstring() +
               L"\" --watch-config --threads 2";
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

        const bool restart = copy && state.running;
        if (restart)
        {
            if (!host.scm.Stop(kServiceName, host.stop_timeout, error))
                return false;
            log.push_back("stopped HsmVector to replace its binary");
        }

        // A step that fails after the stop must not leave a shipping Vector stopped: start whatever
        // binary is in place again (the previous one when the swap failed) and report both.
        const auto fail_after_stop = [&]() {
            std::string start_error;
            if (restart && !host.scm.Start(kServiceName, start_error))
                error += "; starting HsmVector again failed too: " + start_error;
            return false;
        };

        if (copy)
        {
            if (!ReplaceFolder(*source, layout.install_dir, error))
                return fail_after_stop();
            log.push_back("Vector copied to " + Utf8(layout.install_dir));
        }

        if (!EnsureStateDirectories(host, layout, log, error))
            return fail_after_stop();

        const ServiceSpec spec = MakeVectorServiceSpec(layout);
        if (state.exists)
        {
            if (!host.scm.Reconfigure(spec, error))
                return fail_after_stop();
            log.push_back("service HsmVector updated (start type kept)");
        }
        else
        {
            if (!host.scm.Create(spec, error))
                return false;
            log.push_back("service HsmVector registered (manual start, not started)");
        }

        if (restart)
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
        if (state.exists)
        {
            if (state.running && !host.scm.Stop(kServiceName, host.stop_timeout, error))
                return false;
            if (!host.scm.Delete(kServiceName, error))
                return false;
            log.push_back("service HsmVector removed");
        }

        std::error_code ec;
        bool removed = false;
        for (const fs::path& dir : { layout.install_dir, layout.ConfigDir() })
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
        return true;
    }
} // namespace hsm::agent::vector
