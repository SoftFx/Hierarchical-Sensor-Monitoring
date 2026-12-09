// HSM Agent — entry point. Dispatches on argv:
//   (no args) / --service   run as an SCM service (StartServiceCtrlDispatcher); a bare run that the
//                           SCM did not start exits 2 and, when interactive, explains itself in a
//                           message box (#1559)
//   --console               run AgentRuntime in the foreground (Ctrl-C to stop) for debugging
//   --install / --uninstall register/remove the auto-start service (requires elevation); --install
//                           also creates the data dir with its admin-only DACL (#1279)
//   --vector-from <dir>     with --install: the bundle's vector folder; install or update the
//                           agent's Vector (service HsmVector, #2040) from it. --install registers
//                           HsmVector for a Vector already beside the exe; --uninstall removes it
//   --apply-update          detached helper: waits for service to stop, swaps binaries, restarts
//                           with health gate (epic #1174)
//   --restart-service       detached helper: waits for service to stop, then restarts it (no swap) —
//                           applies a config change pushed by a server directive (#1198)
//   --config <path>         override the config.json location (default %ProgramData%\HSM Agent)
//   --allow-logs-folder <folder>
//                           allow the agent's Vector to read <folder> (#2118 part 7, requires elevation):
//                           adds it to readRoots of %ProgramData%\HSM\logs-policy.json and grants
//                           NT SERVICE\HsmVector read of it, in one action
//
// The single signed binary is identical across every product download; only the bundled config.json
// differs (epic #1167 signed-exe invariant).

namespace hsm { namespace agent { const char* BuildTimestamp(); } }

#include "agent/agent_runtime.hpp"
#include "agent/allow_logs_folder.hpp"
#include "agent/apply_update.hpp"
#include "agent/config.hpp"
#include "agent/event_log.hpp"
#include "agent/exit_codes.hpp"
#include "agent/file_logger.hpp"
#include "agent/logging.hpp"
#include "agent/paths.hpp"
#include "agent/service_install.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_state_acl.hpp"
#include "agent/windows_service.hpp"

#include <atomic>
#include <filesystem>
#include <iostream>
#include <string>
#include <vector>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

namespace
{
    // Read from the console-control-handler thread; atomic so a Ctrl-C during teardown never reads a
    // dangling pointer.
    std::atomic<hsm::agent::AgentRuntime*> g_console_runtime{ nullptr };

    BOOL WINAPI ConsoleCtrlHandler(DWORD type)
    {
        switch (type)
        {
        case CTRL_C_EVENT:
        case CTRL_BREAK_EVENT:
        case CTRL_CLOSE_EVENT:
        case CTRL_LOGOFF_EVENT:
        case CTRL_SHUTDOWN_EVENT:
            if (hsm::agent::AgentRuntime* runtime = g_console_runtime.load())
                runtime->RequestStop();
            return TRUE;
        default:
            return FALSE;
        }
    }

    void PrintUsage()
    {
        std::cout << "HSM Agent " HSM_AGENT_VERSION " — streams this computer's metrics to an HSM server.\n\n"
                     "Usage: hsm-agent [mode] [--config <path>]\n"
                     "  (no mode)      run as a Windows service (used by the SCM)\n"
                     "  --console      run in the foreground for debugging (Ctrl-C to stop)\n"
                     "  --install      register the auto-start service (requires elevation)\n"
                     "  --uninstall    remove the service and the agent's Vector (requires elevation)\n"
                     "  --vector-from <dir>  with --install: install or update the agent's Vector from <dir>\n"
                     "  --apply-update apply a staged update (spawned automatically by the agent)\n"
                     "  --restart-service  bounce the service to apply a config change (spawned automatically)\n"
                     "  --config <p>   use config file <p> (default: %ProgramData%\\HSM Agent\\config.json)\n"
                     "  --allow-logs-folder <folder>  allow the agent's Vector to read <folder> (product logs;\n"
                     "                 requires elevation): adds it to readRoots of the host's policy file and\n"
                     "                 grants NT SERVICE\\HsmVector read of it\n"
                     "  --version      print version and exit\n";
    }

    // The agent's Vector (#2040), after the agent's own service step. A failure is reported and gives
    // the command its own exit code (exit_codes.hpp); the agent's service stays as installed.
    bool RunVectorStep(bool install, const std::wstring& vector_from)
    {
        namespace vec = hsm::agent::vector;
        const std::wstring exe = hsm::agent::CurrentExePath();
        if (exe.empty())
        {
            std::cerr << "hsm-agent: cannot resolve the executable path for Vector\n";
            return false;
        }
        const vec::VectorLayout layout = vec::DefaultVectorLayout(exe);
        auto scm = vec::MakeWindowsServiceManager();
        // %ProgramData%\HSM\vector holds the configuration Vector runs and the log store's write logins;
        // any user may create folders in %ProgramData%. PrepareVectorState creates or takes over
        // %ProgramData%\HSM and the state dir, refusing reparse points and anything a non-admin owns,
        // grants NT SERVICE\HsmVector its folders, and sets up HSM\logs and the policy file
        // (vector_state_acl.hpp, vector_acl.hpp). ReleaseVectorState takes the grants back.
        vec::VectorHost host{ *scm,
            [&layout](const std::filesystem::path& path, std::string& e) {
                return vec::PrepareVectorState(path, layout.service_name, e);
            },
            [&layout](const std::filesystem::path& path, std::vector<std::string>& notes, std::string& e) {
                return vec::ReleaseVectorState(path, layout.service_name, notes, e);
            } };
        std::vector<std::string> log;
        std::string error;
        const std::filesystem::path source(vector_from);
        const bool ok = install
            ? vec::InstallVector(host, layout, vector_from.empty() ? nullptr : &source, log, error)
            : vec::UninstallVector(host, layout, log, error);
        for (const auto& line : log)
            std::cout << "hsm-agent: " << line << '\n';
        if (!ok)
            std::cerr << "hsm-agent: Vector: " << error << '\n';
        return ok;
    }

    // --allow-logs-folder (#2118 part 7): the host's administrator allows a folder of product logs.
    int RunAllowLogsFolder(const std::wstring& folder)
    {
        using namespace hsm::agent;
        if (!IsElevated())
        {
            std::cerr << "hsm-agent: --allow-logs-folder changes %ProgramData%\\HSM\\logs-policy.json and the folder's "
                         "permissions: run it from an elevated prompt (Run as administrator); nothing was changed\n";
            return 1;
        }
        vector::AllowLogsFolderOptions options;
        options.program_data = ProgramDataDir();
        std::vector<std::string> out;
        std::string error;
        const bool ok = vector::AllowLogsFolder(folder, options, out, error);
        for (const auto& line : out)
            std::cout << "hsm-agent: " << line << '\n';
        if (!ok)
        {
            std::cerr << "hsm-agent: " << error << '\n';
            return 1;
        }
        return 0;
    }

    int RunConsole(const std::wstring& config_path)
    {
        using namespace hsm::agent;

        // #1279: hardening failures are reported but never stop the run. An unelevated console run hits
        // ACCESS_DENIED on an installed data dir — expected, that dir is already admin-only.
        std::vector<std::string> acl_errors;
        EnsureDirectories(&acl_errors);
        for (const auto& acl_error : acl_errors)
            std::cerr << "hsm-agent: warning: " << acl_error << '\n';

        std::string text;
        if (!ReadTextFileWide(config_path, text))
        {
            std::wcerr << L"hsm-agent: cannot read config file: " << config_path << L"\n";
            return 1;
        }

        AgentConfig config;
        std::string error;
        if (!ParseAgentConfig(text, config, error))
        {
            std::cerr << "hsm-agent: " << error << '\n';
            return 1;
        }

        FileLogger file(LogFilePath());
        EventLogSink event_log;
        for (const auto& acl_error : acl_errors)
            file.Write(hsm::collector::LogLevel::Error, acl_error); // already echoed to stderr above
        auto logger = MakeAgentLogger(&file, &event_log, /*also_stderr=*/true);

        AgentRuntime runtime(std::move(config), std::move(logger));
        g_console_runtime.store(&runtime);
        SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);

        std::cout << "hsm-agent: running in console mode (Ctrl-C to stop).\n";
        const int rc = runtime.Run();
        g_console_runtime.store(nullptr);
        return rc;
    }
} // namespace

int wmain(int argc, wchar_t** argv)
{
    using namespace hsm::agent;

    std::wstring mode;
    std::wstring config_path = DefaultConfigPath();
    std::wstring vector_from;
    std::wstring allow_folder;

    for (int i = 1; i < argc; ++i)
    {
        const std::wstring arg = argv[i];
        if (arg == L"--install" || arg == L"--uninstall" || arg == L"--console" || arg == L"--service" || arg == L"--apply-update" || arg == L"--restart-service")
        {
            mode = arg;
        }
        else if (arg == L"--config" && i + 1 < argc)
        {
            config_path = argv[++i];
        }
        else if (arg == L"--allow-logs-folder" && i + 1 < argc)
        {
            mode = arg;
            allow_folder = argv[++i];
        }
        else if (arg == L"--vector-from" && i + 1 < argc)
        {
            vector_from = argv[++i];
        }
        else if (arg == L"--version" || arg == L"-v")
        {
            std::cout << "hsm-agent " << HSM_AGENT_VERSION
                      << " (built " << hsm::agent::BuildTimestamp() << ")\n";
            return 0;
        }
        else if (arg == L"--help" || arg == L"-h" || arg == L"/?")
        {
            PrintUsage();
            return 0;
        }
        else
        {
            std::wcerr << L"hsm-agent: unknown argument: " << arg << L"\n";
            PrintUsage();
            return 2;
        }
    }

    if (mode == L"--install")
    {
        // #1279: create + restrict the data dir at install time as well, so it is admin-only before
        // the first service start. Not fatal — the service re-applies the DACL on every start.
        std::vector<std::string> acl_errors;
        EnsureDirectories(&acl_errors);
        for (const auto& acl_error : acl_errors)
            std::cerr << "hsm-agent: warning: " << acl_error << '\n';
        const int rc = InstallService();
        return AgentAndVectorExitCode(rc, rc != 0 || RunVectorStep(/*install=*/true, vector_from));
    }
    if (!vector_from.empty())
    {
        std::cerr << "hsm-agent: --vector-from is used only with --install\n";
        return 2;
    }
    if (mode == L"--uninstall")
    {
        // Vector first, so removing the agent leaves no Vector behind. The agent's own service is
        // removed even when that fails (the uninstall script deletes the exe afterwards); the error
        // and the exit code say what is left.
        const bool vector_ok = !IsElevated() || RunVectorStep(/*install=*/false, L"");
        const int rc = UninstallService();
        return AgentAndVectorExitCode(rc, vector_ok);
    }
    if (mode == L"--allow-logs-folder")
        return RunAllowLogsFolder(allow_folder);
    if (mode == L"--apply-update")
        return RunApplyUpdate();
    if (mode == L"--restart-service")
        return RunRestartService();

    // Console + service runs must be single-instance so they never double-send. A Global mutex may
    // fail for a non-elevated user (no SeCreateGlobalPrivilege); in that case skip the guard rather
    // than block a legitimate console debug run.
    HANDLE mutex = CreateMutexW(nullptr, FALSE, kSingleInstanceMutex);
    if (mutex != nullptr && GetLastError() == ERROR_ALREADY_EXISTS)
    {
        std::cerr << "hsm-agent: another instance is already running.\n";
        CloseHandle(mutex);
        return 3;
    }

    const int rc = (mode == L"--console") ? RunConsole(config_path) : RunService(config_path);

    // Single-instance relies on the named mutex's existence, not ownership (CreateMutexW was called
    // with bInitialOwner=FALSE), so just close the handle — the mutex goes away with the last handle.
    if (mutex != nullptr)
        CloseHandle(mutex);

    // #1559: a double-click on the exe otherwise only flashes a console window that closes at once,
    // which looks like a crash. Only a bare run explains itself (never an explicit --service), and only
    // after the mutex is gone; the stderr line and exit code stay the same for scripted callers.
    if (mode.empty() && rc == kNotStartedByScmExitCode)
        ShowLaunchHintIfInteractive();
    return rc;
}
