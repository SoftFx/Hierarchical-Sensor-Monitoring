// HSM Agent — entry point. Dispatches on argv:
//   (no args) / --service   run as an SCM service (StartServiceCtrlDispatcher); a bare run that the
//                           SCM did not start exits 2 and, when interactive, explains itself in a
//                           message box (#1559)
//   --console               run AgentRuntime in the foreground (Ctrl-C to stop) for debugging
//   --install / --uninstall register/remove the auto-start service (requires elevation); --install
//                           also creates the data dir with its admin-only DACL (#1279)
//   --check-update         print the installed version and the one the server offers; changes
//                           nothing (#2026)
//   --update [--allow-downgrade] [--allow-untrusted]
//                           install the version the server offers when it is newer (any version
//                           with the first flag, nothing below 0.6.8): stops the service, swaps the
//                           binary, starts it again and waits for the health gate (#2026). The
//                           binary must carry a release signature made with the key this agent was
//                           built with, whatever the server says (#2117). The server's certificate is
//                           verified; the second flag accepts one that is not trusted. Both update
//                           commands need elevation and an installed service, as --install does
//   --restart-service       detached helper: waits for service to stop, then restarts it (no swap) —
//                           applies a config change pushed by a server directive (#1198)
//   --config <path>         override the config.json location (default %ProgramData%\HSM Agent)
//   --version               print the version and the release key the agent trusts
//
// One mode per command: two different mode flags are refused (exit 1). The last one used to win,
// which let a mistyped --check-update --update update where an inventory was meant (#2033).
//
// The binary is identical across every product download; only the bundled config.json differs (epic
// #1167 signed-exe invariant). What makes it a release is the signature next to it (#2117).

namespace hsm { namespace agent { const char* BuildTimestamp(); } }

#include "agent/agent_runtime.hpp"
#include "agent/apply_update.hpp"
#include "agent/update_command.hpp"
#include "agent/config.hpp"
#include "agent/event_log.hpp"
#include "agent/file_logger.hpp"
#include "agent/logging.hpp"
#include "agent/paths.hpp"
#include "agent/release_signature.hpp"
#include "agent/service_install.hpp"
#include "agent/version.hpp"
#include "agent/windows_service.hpp"

#include <atomic>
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
                     "  --uninstall    remove the service (requires elevation)\n"
                     "  --check-update print the installed version and the one the server offers (changes nothing)\n"
                     "  --update       install the version the server offers when it is newer; with\n"
                     "                 --allow-downgrade also an older one, never one below " << hsm::agent::kOldestInstallableVersion << " (stops and\n"
                     "                 restarts the service); the server's certificate is verified unless\n"
                     "                 --allow-untrusted is given, and the binary must carry a release signature\n"
                     "  --restart-service  bounce the service to apply a config change (spawned automatically)\n"
                     "  --config <p>   use config file <p> (default: %ProgramData%\\HSM Agent\\config.json)\n"
                     "  --version      print the version and the release key the agent trusts, and exit\n";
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
    // The flags that say what the command does. One of them per command; the rest qualifies.
    bool IsModeFlag(const std::wstring& arg)
    {
        return arg == L"--install" || arg == L"--uninstall" || arg == L"--console" || arg == L"--service" || arg == L"--update" ||
               arg == L"--check-update" || arg == L"--restart-service";
    }
} // namespace

int wmain(int argc, wchar_t** argv)
{
    using namespace hsm::agent;

    std::wstring mode;
    std::wstring config_path = DefaultConfigPath();
    bool allow_downgrade = false; // qualifies --update only
    bool allow_untrusted = false; // qualifies --update only

    // Read before anything is reported. 2, the usage-error exit code below, is also the "rolled
    // back" outcome of --update (apply_update.hpp): a command that asks for an update must not
    // seem to report one because of a misspelt flag.
    bool update_asked = false;
    for (int i = 1; i < argc; ++i)
        update_asked = update_asked || std::wstring(argv[i]) == L"--update";

    for (int i = 1; i < argc; ++i)
    {
        const std::wstring arg = argv[i];
        if (IsModeFlag(arg))
        {
            // One mode per command. Two different ones are a mistyped command, and which one would
            // run was the last one's luck: --check-update --update updated where an inventory was
            // meant. The same mode twice is one.
            if (!mode.empty() && mode != arg)
            {
                std::wcerr << L"hsm-agent: two modes in one command: " << mode << L" and " << arg << L"\n";
                PrintUsage();
                return 1; // not 2 either: see update_asked above
            }
            mode = arg;
        }
        else if (arg == L"--allow-downgrade")
        {
            allow_downgrade = true;
        }
        else if (arg == L"--allow-untrusted")
        {
            allow_untrusted = true;
        }
        else if (arg == L"--config" && i + 1 < argc)
        {
            config_path = argv[++i];
        }
        else if (arg == L"--version" || arg == L"-v")
        {
            // The release key (#2117) is printed for what reads it: a release lane checks that the
            // agent it built trusts the key that signs the release, an operator tells a machine's
            // key from the repository's. It is the fingerprint of the key, never the key.
            std::cout << "hsm-agent " << HSM_AGENT_VERSION << " (built " << hsm::agent::BuildTimestamp() << "; release key "
                      << hsm::agent::ReleaseKeyFingerprint() << ")\n";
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
            return update_asked ? 1 : 2;
        }
    }

    // Both flags qualify --update: on their own they are a misspelt command, not an update.
    if ((allow_downgrade || allow_untrusted) && mode != L"--update")
    {
        if (allow_downgrade)
            std::wcerr << L"hsm-agent: --allow-downgrade qualifies --update.\n";
        if (allow_untrusted)
            std::wcerr << L"hsm-agent: --allow-untrusted qualifies --update.\n";
        PrintUsage();
        return 1; // not 2 either: see update_asked above
    }

    if (mode == L"--install")
    {
        // #1279: create + restrict the data dir at install time as well, so it is admin-only before
        // the first service start. Not fatal — the service re-applies the DACL on every start.
        std::vector<std::string> acl_errors;
        EnsureDirectories(&acl_errors);
        for (const auto& acl_error : acl_errors)
            std::cerr << "hsm-agent: warning: " << acl_error << '\n';
        return InstallService();
    }
    if (mode == L"--uninstall")
        return UninstallService();
    if (mode == L"--update")
        return RunUpdate(config_path, allow_downgrade, allow_untrusted);
    if (mode == L"--check-update")
        return RunCheckUpdate(config_path);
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
