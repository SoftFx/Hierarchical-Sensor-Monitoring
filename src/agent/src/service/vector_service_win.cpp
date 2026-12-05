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

        class WindowsServiceManager final : public ServiceManager
        {
        public:
            bool Query(const std::wstring& name, ServiceState& state, std::string& error) override
            {
                state = {};
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                ScHandle service(OpenServiceW(scm.handle, name.c_str(), SERVICE_QUERY_STATUS));
                if (service.handle == nullptr)
                {
                    const DWORD code = GetLastError();
                    if (code == ERROR_SERVICE_DOES_NOT_EXIST)
                        return true;
                    error = Win32Error("opening the HsmVector service", code);
                    return false;
                }
                SERVICE_STATUS status{};
                if (!QueryServiceStatus(service.handle, &status))
                {
                    error = Win32Error("querying the HsmVector service", GetLastError());
                    return false;
                }
                state.exists = true;
                state.running = status.dwCurrentState != SERVICE_STOPPED;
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
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                ScHandle service(OpenServiceW(scm.handle, spec.name.c_str(), SERVICE_CHANGE_CONFIG));
                if (service.handle == nullptr)
                {
                    error = Win32Error("opening the HsmVector service", GetLastError());
                    return false;
                }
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

            bool Stop(const std::wstring& name, std::chrono::milliseconds timeout, std::string& error) override
            {
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                ScHandle service(OpenServiceW(scm.handle, name.c_str(), SERVICE_STOP | SERVICE_QUERY_STATUS));
                if (service.handle == nullptr)
                {
                    error = Win32Error("opening the HsmVector service", GetLastError());
                    return false;
                }
                // The SCM reports STOPPED as soon as the service says so, while vector.exe may still be
                // exiting and its image still mapped; the caller replaces or deletes that file next. So
                // the process is opened before the stop and awaited after it.
                SERVICE_STATUS_PROCESS before{};
                DWORD needed = 0;
                HANDLE process = nullptr;
                if (QueryServiceStatusEx(service.handle, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&before),
                        sizeof(before), &needed) && before.dwProcessId != 0)
                    process = OpenProcess(SYNCHRONIZE, FALSE, before.dwProcessId);
                struct ProcessHandle
                {
                    HANDLE h;
                    ~ProcessHandle()
                    {
                        if (h != nullptr)
                            CloseHandle(h);
                    }
                } process_guard{ process };

                SERVICE_STATUS status{};
                if (!ControlService(service.handle, SERVICE_CONTROL_STOP, &status))
                {
                    const DWORD code = GetLastError();
                    if (code != ERROR_SERVICE_NOT_ACTIVE)
                    {
                        error = Win32Error("stopping the HsmVector service", code);
                        return false;
                    }
                }
                const auto deadline = std::chrono::steady_clock::now() + timeout;
                for (;;)
                {
                    if (!QueryServiceStatus(service.handle, &status))
                    {
                        error = Win32Error("querying the HsmVector service", GetLastError());
                        return false;
                    }
                    if (status.dwCurrentState == SERVICE_STOPPED)
                    {
                        if (process == nullptr)
                            return true;
                        const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(
                            deadline - std::chrono::steady_clock::now());
                        const DWORD wait = left.count() > 0 ? static_cast<DWORD>(left.count()) : 0;
                        if (WaitForSingleObject(process, wait) == WAIT_OBJECT_0)
                            return true;
                        error = "the HsmVector process did not exit within " + std::to_string(timeout.count() / 1000) + " s";
                        return false;
                    }
                    if (std::chrono::steady_clock::now() >= deadline)
                    {
                        error = "the HsmVector service did not stop within " +
                                std::to_string(timeout.count() / 1000) + " s";
                        return false;
                    }
                    std::this_thread::sleep_for(std::chrono::milliseconds(250));
                }
            }

            bool Start(const std::wstring& name, std::string& error) override
            {
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                ScHandle service(OpenServiceW(scm.handle, name.c_str(), SERVICE_START));
                if (service.handle == nullptr)
                {
                    error = Win32Error("opening the HsmVector service", GetLastError());
                    return false;
                }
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
                ScHandle scm(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
                if (scm.handle == nullptr)
                {
                    error = Win32Error("opening the service control manager", GetLastError());
                    return false;
                }
                ScHandle service(OpenServiceW(scm.handle, name.c_str(), DELETE));
                if (service.handle == nullptr)
                {
                    const DWORD code = GetLastError();
                    if (code == ERROR_SERVICE_DOES_NOT_EXIST)
                        return true;
                    error = Win32Error("opening the HsmVector service", code);
                    return false;
                }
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
