// The real SCM behind hsm::agent::vector::ServiceManager, and the default layout of the agent's
// Vector (product logs, #2040). The lifecycle logic is in vector_service.cpp.

// _wgetenv is the simplest way to read %ProgramData% (paths.cpp does the same).
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#include "agent/vector_service.hpp"

#include <cstdlib>
#include <thread>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace hsm::agent::vector
{
    static_assert(access::kQueryConfig == SERVICE_QUERY_CONFIG);
    static_assert(access::kChangeConfig == SERVICE_CHANGE_CONFIG);
    static_assert(access::kQueryStatus == SERVICE_QUERY_STATUS);
    static_assert(access::kStart == SERVICE_START);
    static_assert(access::kStop == SERVICE_STOP);
    static_assert(access::kDelete == DELETE);

    namespace
    {
        std::string Win32Error(const char* context, DWORD code)
        {
            return std::string(context) + " failed (error " + std::to_string(code) + ")";
        }

        struct ScHandle
        {
            SC_HANDLE handle = nullptr;
            ScHandle() = default;
            explicit ScHandle(SC_HANDLE h) : handle(h) {}
            ScHandle(const ScHandle&) = delete;
            ScHandle& operator=(const ScHandle&) = delete;
            ~ScHandle()
            {
                if (handle != nullptr)
                    CloseServiceHandle(handle);
            }
        };

        struct KernelHandle
        {
            HANDLE h = nullptr;
            KernelHandle() = default;
            KernelHandle(const KernelHandle&) = delete;
            KernelHandle& operator=(const KernelHandle&) = delete;
            ~KernelHandle() { Reset(nullptr); }
            void Reset(HANDLE next)
            {
                if (h != nullptr)
                    CloseHandle(h);
                h = next;
            }
        };

        DWORD ToWin32(StartType type)
        {
            switch (type)
            {
            case StartType::Automatic: return SERVICE_AUTO_START;
            case StartType::Disabled: return SERVICE_DISABLED;
            case StartType::Manual:
            default: return SERVICE_DEMAND_START;
            }
        }

        StartType FromWin32(DWORD type)
        {
            switch (type)
            {
            case SERVICE_AUTO_START:
            case SERVICE_BOOT_START:
            case SERVICE_SYSTEM_START: return StartType::Automatic;
            case SERVICE_DISABLED: return StartType::Disabled;
            default: return StartType::Manual;
            }
        }

        // Open `name` with `rights`; `missing_ok` turns ERROR_SERVICE_DOES_NOT_EXIST into an empty
        // handle and success.
        bool OpenVectorService(const std::wstring& name, DWORD rights, ScHandle& scm, ScHandle& service,
                               std::string& error, bool missing_ok = false)
        {
            scm.handle = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
            if (scm.handle == nullptr)
            {
                error = Win32Error("opening the service control manager", GetLastError());
                return false;
            }
            service.handle = OpenServiceW(scm.handle, name.c_str(), rights);
            if (service.handle == nullptr)
            {
                const DWORD code = GetLastError();
                if (missing_ok && code == ERROR_SERVICE_DOES_NOT_EXIST)
                    return true;
                error = Win32Error("opening the HsmVector service", code);
                return false;
            }
            return true;
        }

        class WindowsServiceManager final : public ServiceManager
        {
        public:
            bool Query(const std::wstring& name, ServiceState& state, std::string& error) override
            {
                state = {};
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kQuery, scm, service, error, /*missing_ok=*/true))
                    return false;
                if (service.handle == nullptr)
                    return true;
                SERVICE_STATUS status{};
                if (!QueryServiceStatus(service.handle, &status))
                {
                    error = Win32Error("querying the HsmVector service", GetLastError());
                    return false;
                }
                DWORD needed = 0;
                QueryServiceConfigW(service.handle, nullptr, 0, &needed);
                std::vector<unsigned char> buffer(needed > 0 ? needed : sizeof(QUERY_SERVICE_CONFIGW));
                auto* config = reinterpret_cast<QUERY_SERVICE_CONFIGW*>(buffer.data());
                if (!QueryServiceConfigW(service.handle, config, static_cast<DWORD>(buffer.size()), &needed))
                {
                    error = Win32Error("reading the configuration of the HsmVector service", GetLastError());
                    return false;
                }
                state.exists = true;
                state.running = status.dwCurrentState != SERVICE_STOPPED;
                state.start_type = FromWin32(config->dwStartType);
                state.command_line = config->lpBinaryPathName != nullptr ? config->lpBinaryPathName : L"";
                return true;
            }

            bool Create(const ServiceSpec& spec, std::string& error) override
            {
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CREATE_SERVICE));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                // lpServiceStartName = nullptr: LocalSystem, as the agent itself.
                ScHandle service(CreateServiceW(scm.handle, spec.name.c_str(), spec.display_name.c_str(),
                    SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, ToWin32(spec.start_type), SERVICE_ERROR_NORMAL,
                    spec.command_line.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
                if (service.handle == nullptr)
                {
                    error = Win32Error("creating the HsmVector service", GetLastError());
                    return false;
                }
                return ApplyExtras(service.handle, spec, error);
            }

            bool Reconfigure(const ServiceSpec& spec, std::string& error) override
            {
                // SERVICE_START as well as SERVICE_CHANGE_CONFIG: failure actions that restart the
                // service need it (ChangeServiceConfig2W fails with ERROR_ACCESS_DENIED otherwise).
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(spec.name, operation_access::kReconfigure, scm, service, error))
                    return false;
                // SERVICE_NO_CHANGE keeps the start type the later parts of #2040 set. The account
                // goes back to LocalSystem (".\LocalSystem" with no password).
                if (!ChangeServiceConfigW(service.handle, SERVICE_WIN32_OWN_PROCESS, SERVICE_NO_CHANGE,
                        SERVICE_ERROR_NORMAL, spec.command_line.c_str(), nullptr, nullptr, nullptr,
                        L"LocalSystem", L"", spec.display_name.c_str()))
                {
                    error = Win32Error("reconfiguring the HsmVector service", GetLastError());
                    return false;
                }
                return ApplyExtras(service.handle, spec, error);
            }

            bool SetStartType(const std::wstring& name, StartType type, std::string& error) override
            {
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kSetStartType, scm, service, error))
                    return false;
                if (!ChangeServiceConfigW(service.handle, SERVICE_NO_CHANGE, ToWin32(type), SERVICE_NO_CHANGE,
                        nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr))
                {
                    error = Win32Error("setting the start type of the HsmVector service", GetLastError());
                    return false;
                }
                return true;
            }

            bool ClearFailureActions(const std::wstring& name, std::string& error) override
            {
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kClearFailureActions, scm, service, error))
                    return false;
                // cActions = 0 with a non-null lpsaActions deletes the actions (a null one would keep
                // them); no restart action, so SERVICE_CHANGE_CONFIG suffices.
                SC_ACTION none{ SC_ACTION_NONE, 0 };
                SERVICE_FAILURE_ACTIONSW failure{};
                failure.dwResetPeriod = 0;
                failure.cActions = 0;
                failure.lpsaActions = &none;
                if (!ChangeServiceConfig2W(service.handle, SERVICE_CONFIG_FAILURE_ACTIONS, &failure))
                {
                    error = Win32Error("clearing the failure actions of the HsmVector service", GetLastError());
                    return false;
                }
                return true;
            }

            bool Stop(const std::wstring& name, std::chrono::milliseconds timeout, std::string& error) override
            {
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kStop, scm, service, error))
                    return false;
                // The SCM reports STOPPED as soon as the service says so, while vector.exe may still be
                // exiting and its image still mapped; the caller replaces or deletes that file next. So
                // every process the service runs in is opened while it runs and awaited after the stop.
                // A pending state (a start or stop in progress, a restart by the failure actions) is
                // waited for; a stop request is sent only to a service that can take it.
                const auto deadline = std::chrono::steady_clock::now() + timeout;
                const auto seconds = std::to_string(timeout.count() / 1000);
                KernelHandle process;
                DWORD process_id = 0;
                for (;;)
                {
                    SERVICE_STATUS_PROCESS status{};
                    DWORD needed = 0;
                    if (!QueryServiceStatusEx(service.handle, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status),
                            sizeof(status), &needed))
                    {
                        error = Win32Error("querying the HsmVector service", GetLastError());
                        return false;
                    }
                    if (status.dwProcessId != 0 && status.dwProcessId != process_id)
                    {
                        process_id = status.dwProcessId;
                        process.Reset(OpenProcess(SYNCHRONIZE, FALSE, process_id));
                    }
                    if (status.dwCurrentState == SERVICE_STOPPED)
                    {
                        if (process.h == nullptr)
                            return true;
                        const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(
                            deadline - std::chrono::steady_clock::now());
                        const DWORD wait = left.count() > 0 ? static_cast<DWORD>(left.count()) : 0;
                        if (WaitForSingleObject(process.h, wait) == WAIT_OBJECT_0)
                            return true;
                        error = "the HsmVector process did not exit within " + seconds + " s";
                        return false;
                    }
                    if (status.dwCurrentState == SERVICE_RUNNING || status.dwCurrentState == SERVICE_PAUSED)
                    {
                        SERVICE_STATUS ignored{};
                        if (!ControlService(service.handle, SERVICE_CONTROL_STOP, &ignored))
                        {
                            const DWORD code = GetLastError();
                            // Not accepting controls yet (still starting) or already stopping: wait.
                            if (code != ERROR_SERVICE_NOT_ACTIVE && code != ERROR_SERVICE_CANNOT_ACCEPT_CTRL &&
                                code != ERROR_SERVICE_REQUEST_TIMEOUT)
                            {
                                error = Win32Error("stopping the HsmVector service", code);
                                return false;
                            }
                        }
                    }
                    if (std::chrono::steady_clock::now() >= deadline)
                    {
                        error = "the HsmVector service did not stop within " + seconds + " s";
                        return false;
                    }
                    std::this_thread::sleep_for(std::chrono::milliseconds(250));
                }
            }

            bool Start(const std::wstring& name, std::string& error) override
            {
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kStart, scm, service, error))
                    return false;
                if (!StartServiceW(service.handle, 0, nullptr))
                {
                    const DWORD code = GetLastError();
                    if (code != ERROR_SERVICE_ALREADY_RUNNING)
                    {
                        error = Win32Error("starting the HsmVector service", code);
                        return false;
                    }
                }
                return true;
            }

            bool Delete(const std::wstring& name, std::string& error) override
            {
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(name, operation_access::kDelete, scm, service, error, /*missing_ok=*/true))
                    return false;
                if (service.handle == nullptr)
                    return true;
                if (!DeleteService(service.handle))
                {
                    const DWORD code = GetLastError();
                    if (code != ERROR_SERVICE_MARKED_FOR_DELETE)
                    {
                        error = Win32Error("deleting the HsmVector service", code);
                        return false;
                    }
                }
                return true;
            }

        private:
            // Description and failure actions: restart on every failure, a non-zero exit included.
            static bool ApplyExtras(SC_HANDLE service, const ServiceSpec& spec, std::string& error)
            {
                std::wstring description = spec.description;
                SERVICE_DESCRIPTIONW desc{};
                desc.lpDescription = description.data();
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, &desc))
                {
                    error = Win32Error("describing the HsmVector service", GetLastError());
                    return false;
                }

                std::vector<SC_ACTION> actions;
                for (const auto delay : spec.restart_delays)
                    actions.push_back({ SC_ACTION_RESTART, static_cast<DWORD>(delay.count()) });
                SERVICE_FAILURE_ACTIONSW failure{};
                failure.dwResetPeriod = static_cast<DWORD>(spec.reset_period.count());
                failure.cActions = static_cast<DWORD>(actions.size());
                failure.lpsaActions = actions.empty() ? nullptr : actions.data();
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, &failure))
                {
                    error = Win32Error("setting the failure actions of the HsmVector service", GetLastError());
                    return false;
                }
                SERVICE_FAILURE_ACTIONS_FLAG flag{};
                flag.fFailureActionsOnNonCrashFailures = TRUE;
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, &flag))
                {
                    error = Win32Error("setting the failure-actions flag of the HsmVector service", GetLastError());
                    return false;
                }
                return true;
            }
        };
    } // namespace

    VectorLayout DefaultVectorLayout(const std::filesystem::path& agent_exe)
    {
        const wchar_t* program_data = _wgetenv(L"ProgramData");
        const std::filesystem::path base =
            (program_data != nullptr && program_data[0] != L'\0') ? program_data : L"C:\\ProgramData";
        VectorLayout layout;
        layout.install_dir = agent_exe.parent_path() / L"vector";
        layout.state_dir = base / L"HSM" / L"vector";
        return layout;
    }

    std::unique_ptr<ServiceManager> MakeWindowsServiceManager()
    {
        return std::make_unique<WindowsServiceManager>();
    }
} // namespace hsm::agent::vector
