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
//   --check-update         print the installed version and the one the server offers; changes
//                           nothing (#2026)
//   --update [--allow-downgrade] [--allow-untrusted]
//                           install the version the server offers when it is newer (any version
//                           with the first flag): stops the service, swaps the binary, starts it
//                           again and waits for the health gate (#2026). The server's certificate
//                           is verified; the second flag accepts one that is not trusted. Both
//                           update commands need elevation and an installed service, as --install does
//   --restart-service       detached helper: waits for service to stop, then restarts it (no swap) —
//                           applies a config change pushed by a server directive (#1198)
//   --config <path>         override the config.json location (default %ProgramData%\HSM Agent)
//   --allow-logs-folder <folder>
//   --allow-system-log
//                           allow the agent's Vector to read <folder> (#2118 part 7, requires elevation):
//                           adds it to readRoots of %ProgramData%\HSM\logs-policy.json and grants
//                           NT SERVICE\HsmVector read of it, in one action
//   --add-product-key       add the access key of another product this agent may serve (#2118 part 6a,
//                           requires elevation) to %ProgramData%\HSM Agent\product-keys.txt; the key is
//                           read from stdin (typed without echo on a console), never from the command line
//
// One mode per command: two different mode flags are refused (exit 1). The last one used to win,
// which let a mistyped --check-update --update update where an inventory was meant (#2033).
//
// The single signed binary is identical across every product download; only the bundled config.json
// differs (epic #1167 signed-exe invariant).

namespace hsm { namespace agent { const char* BuildTimestamp(); } }

#include "agent/agent_runtime.hpp"
#include "agent/allow_logs_folder.hpp"
#include "agent/apply_update.hpp"
#include "agent/update_command.hpp"
#include "agent/config.hpp"
#include "agent/event_log.hpp"
#include "agent/exit_codes.hpp"
#include "agent/file_logger.hpp"
#include "agent/logging.hpp"
#include "agent/paths.hpp"
#include "agent/product_keys.hpp"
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
                     "  --check-update print the installed version and the one the server offers (changes nothing)\n"
                     "  --update       install the version the server offers when it is newer; with\n"
                     "                 --allow-downgrade also an older one (stops and restarts the service);\n"
                     "                 the server's certificate is verified unless --allow-untrusted is given\n"
                     "  --restart-service  bounce the service to apply a config change (spawned automatically)\n"
                     "  --config <p>   use config file <p> (default: %ProgramData%\\HSM Agent\\config.json)\n"
                     "  --allow-logs-folder <folder>  allow the agent's Vector to read <folder> (product logs;\n"
                     "                 requires elevation): adds it to readRoots of the host's policy file and\n"
                     "                 grants NT SERVICE\\HsmVector read of it\n"
                     "  --allow-system-log  allow the agent's Vector to read the computer's own log, the Event Log\n"
                     "                 channels System and Application (requires elevation): adds them to\n"
                     "                 eventLogChannels of the host's policy file\n"
                     "  --add-product-key  add the access key of another product this agent may serve\n"
                     "                 (requires elevation) to %ProgramData%\\HSM Agent\\product-keys.txt;\n"
                     "                 the key is read from stdin, never from the command line\n"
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

    // --allow-logs-folder (#2118 part 7) and --allow-system-log (no folder): the host's administrator allows a
    // folder of product logs, or the computer's own log.
    int RunAllowLogs(const std::wstring* folder)
    {
        using namespace hsm::agent;
        if (!IsElevated())
        {
            std::cerr << "hsm-agent: "
                      << (folder != nullptr
                              ? "--allow-logs-folder changes %ProgramData%\\HSM\\logs-policy.json and the folder's permissions"
                              : "--allow-system-log changes %ProgramData%\\HSM\\logs-policy.json")
                      << ": run it from an elevated prompt (Run as administrator); nothing was changed\n";
            return 1;
        }
        vector::AllowLogsFolderOptions options;
        options.program_data = ProgramDataDir();
        std::vector<std::string> out;
        std::string error;
        const bool ok = folder != nullptr ? vector::AllowLogsFolder(*folder, options, out, error)
                                          : vector::AllowSystemLog(options, out, error);
        for (const auto& line : out)
            std::cout << "hsm-agent: " << line << '\n';
        if (!ok)
        {
            std::cerr << "hsm-agent: " << error << '\n';
            return 1;
        }
        return 0;
    }

    // The key of --add-product-key: one line of stdin, typed without echo on a console. Never argv: a
    // command line is seen by every process on the host and kept in shell histories.
    bool ReadKeyFromStdin(std::string& key)
    {
        HANDLE in = GetStdHandle(STD_INPUT_HANDLE);
        DWORD mode = 0;
        const bool console = in != nullptr && in != INVALID_HANDLE_VALUE && GetConsoleMode(in, &mode) != 0;
        if (console)
        {
            std::cerr << "Access key of the other product (not shown): " << std::flush;
            SetConsoleMode(in, mode & ~static_cast<DWORD>(ENABLE_ECHO_INPUT));
        }
        const bool read = static_cast<bool>(std::getline(std::cin, key));
        if (console)
        {
            SetConsoleMode(in, mode);
            std::cerr << '\n';
        }
        if (!read)
            return false;
        while (!key.empty() && (key.back() == '\r' || key.back() == ' ' || key.back() == '\t'))
            key.pop_back();
        const auto first = key.find_first_not_of(" \t");
        key.erase(0, first == std::string::npos ? key.size() : first);
        return true;
    }

    // --add-product-key (#2118 part 6a): the host's administrator adds the key of another product.
    int RunAddProductKey(const std::wstring& config_path)
    {
        using namespace hsm::agent;
        if (!IsElevated())
        {
            std::cerr << "hsm-agent: --add-product-key writes %ProgramData%\\HSM Agent\\product-keys.txt, which only "
                         "the Administrators may open: run it from an elevated prompt (Run as administrator); "
                         "nothing was changed\n";
            return 1;
        }
        // The file is protected by its folder: the folder's DACL is applied first, and a folder whose DACL
        // cannot be applied gets no key.
        std::vector<std::string> acl_errors;
        EnsureDirectories(&acl_errors);
        if (!acl_errors.empty())
        {
            for (const auto& acl_error : acl_errors)
                std::cerr << "hsm-agent: " << acl_error << '\n';
            std::cerr << "hsm-agent: the agent's folder is not protected; nothing was changed\n";
            return 1;
        }
        // The agent's own key, which the file must not hold. Without a config the key is still added.
        std::string own_key;
        bool product_logs_on = false;
        {
            std::string text;
            AgentConfig config;
            std::string error;
            if (ReadTextFileWide(config_path, text) && ParseAgentConfig(text, config, error))
            {
                own_key = config.access_key;
                product_logs_on = config.product_logs_enabled;
                logs::WipeSecret(config.access_key);
            }
            else
                std::wcerr << L"hsm-agent: warning: cannot read " << config_path
                           << L"; the key is not compared with the agent's own\n";
            logs::WipeSecret(text);
        }
        std::string key;
        if (!ReadKeyFromStdin(key) || key.empty())
        {
            logs::WipeSecret(own_key);
            std::cerr << "hsm-agent: no key was given on stdin; nothing was changed\n";
            return 1;
        }
        std::vector<std::string> out;
        std::string error;
        const bool ok = logs::AddProductKeyToFile(logs::ProductKeysFile(), key, own_key, out, error);
        logs::WipeSecret(key);
        logs::WipeSecret(own_key);
        for (const auto& line : out)
            std::cout << "hsm-agent: " << line << '\n';
        if (!ok)
        {
            std::cerr << "hsm-agent: " << error << '\n';
            return 1;
        }
        if (!product_logs_on)
            std::cout << "hsm-agent: productLogs.enabled is false in the config: the keys are checked once product "
                         "logs are on\n";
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
    // The flags that say what the command does. One of them per command; the rest qualifies.
    bool IsModeFlag(const std::wstring& arg)
    {
        return arg == L"--install" || arg == L"--uninstall" || arg == L"--console" || arg == L"--service" || arg == L"--update" ||
               arg == L"--check-update" || arg == L"--restart-service" || arg == L"--add-product-key" ||
               arg == L"--allow-system-log";
    }
} // namespace

int wmain(int argc, wchar_t** argv)
{
    using namespace hsm::agent;

    std::wstring mode;
    std::wstring config_path = DefaultConfigPath();
    std::wstring vector_from;
    std::wstring allow_folder;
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
        else if (arg == L"--allow-logs-folder" && i + 1 < argc)
        {
            // A mode with an argument: the same one-mode rule as above.
            if (!mode.empty() && mode != arg)
            {
                std::wcerr << L"hsm-agent: two modes in one command: " << mode << L" and " << arg << L"\n";
                PrintUsage();
                return 1;
            }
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
        const int rc = InstallService();
        return AgentAndVectorExitCode(rc, rc != 0 || RunVectorStep(/*install=*/true, vector_from));
    }
    if (!vector_from.empty())
    {
        std::cerr << "hsm-agent: --vector-from is used only with --install\n";
        return update_asked ? 1 : 2; // see update_asked above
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
        return RunAllowLogs(&allow_folder);
    if (mode == L"--allow-system-log")
        return RunAllowLogs(nullptr);
    if (mode == L"--add-product-key")
        return RunAddProductKey(config_path);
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
