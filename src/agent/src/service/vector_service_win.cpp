// The real SCM behind hsm::agent::vector::ServiceManager, and the default layout of the agent's
// Vector (product logs, #2040). The lifecycle logic is in vector_service.cpp.

#include "agent/vector_service.hpp"

#include "agent/paths.hpp"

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
    static_assert(service_state::kStopped == SERVICE_STOPPED);
    static_assert(service_state::kStartPending == SERVICE_START_PENDING);
    static_assert(service_state::kStopPending == SERVICE_STOP_PENDING);
    static_assert(service_state::kRunning == SERVICE_RUNNING);
    static_assert(service_state::kContinuePending == SERVICE_CONTINUE_PENDING);
    static_assert(service_state::kPausePending == SERVICE_PAUSE_PENDING);
    static_assert(service_state::kPaused == SERVICE_PAUSED);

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

        class WindowsStopPort final : public StopPort
        {
        public:
            explicit WindowsStopPort(SC_HANDLE service) : service_(service) {}

            bool QueryStatus(std::uint32_t& state, std::uint32_t& process_id, std::string& error) override
            {
                SERVICE_STATUS_PROCESS status{};
                DWORD needed = 0;
                if (!QueryServiceStatusEx(service_, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status),
                        sizeof(status), &needed))
                {
                    error = Win32Error("querying the HsmVector service", GetLastError());
                    return false;
                }
                state = status.dwCurrentState;
                process_id = status.dwProcessId;
                return true;
            }
            bool SendStop(std::uint32_t& code) override
            {
                SERVICE_STATUS ignored{};
                if (ControlService(service_, SERVICE_CONTROL_STOP, &ignored))
                    return true;
                code = GetLastError();
                return false;
            }
            bool OpenProcess(std::uint32_t process_id, std::uint32_t& code) override
            {
                process_.Reset(::OpenProcess(SYNCHRONIZE, FALSE, process_id));
                code = process_.h == nullptr ? GetLastError() : ERROR_SUCCESS;
                return process_.h != nullptr;
            }
            bool WaitProcess(std::chrono::milliseconds timeout) override
            {
                return process_.h != nullptr &&
                       WaitForSingleObject(process_.h, static_cast<DWORD>(timeout.count())) == WAIT_OBJECT_0;
            }
            bool ProcessExists(std::uint32_t process_id) override
            {
                KernelHandle probe;
                probe.Reset(::OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, process_id));
                if (probe.h == nullptr)
                    return GetLastError() != ERROR_INVALID_PARAMETER; // no such process
                DWORD exit_code = 0;
                return !GetExitCodeProcess(probe.h, &exit_code) || exit_code == STILL_ACTIVE;
            }
            std::chrono::steady_clock::time_point Now() override { return std::chrono::steady_clock::now(); }
            void Sleep(std::chrono::milliseconds duration) override { std::this_thread::sleep_for(duration); }

        private:
            SC_HANDLE service_;
            KernelHandle process_;
        };

        // The suspension record: a REG_DWORD under the service's own key (deleted with the service),
        // the Win32 start type in the low byte and 0x100 when Vector was to run.
        constexpr const wchar_t* kSuspensionValue = L"HsmAgentUpdateSuspension";

        std::wstring ServiceKey(const std::wstring& name) { return L"SYSTEM\\CurrentControlSet\\Services\\" + name; }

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
                state.current_state = status.dwCurrentState;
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
                // Registered as LocalSystem first and moved to its account once the SID type and the
                // privileges are set, the same steps as converting an earlier LocalSystem HsmVector.
                // It is not started in between.
                ScHandle service(CreateServiceW(scm.handle, spec.name.c_str(), spec.display_name.c_str(),
                    SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, ToWin32(spec.start_type), SERVICE_ERROR_NORMAL,
                    spec.command_line.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
                if (service.handle == nullptr)
                {
                    error = Win32Error("creating the HsmVector service", GetLastError());
                    return false;
                }
                return ApplyExtras(service.handle, spec, error) && SetAccount(service.handle, spec, error);
            }

            bool Reconfigure(const ServiceSpec& spec, std::string& error) override
            {
                // SERVICE_START as well as SERVICE_CHANGE_CONFIG: failure actions that restart the
                // service need it (ChangeServiceConfig2W fails with ERROR_ACCESS_DENIED otherwise).
                ScHandle scm;
                ScHandle service;
                if (!OpenVectorService(spec.name, operation_access::kReconfigure, scm, service, error))
                    return false;
                // The SID type and the privileges before the account (a LocalSystem HsmVector of an
                // earlier agent is converted here), then the account and command line. SERVICE_NO_CHANGE
                // keeps the start type the later parts of #2040 set.
                return ApplyExtras(service.handle, spec, error) && SetAccount(service.handle, spec, error);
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
                // exiting and its image still mapped; the caller replaces or deletes that file next.
                WindowsStopPort port(service.handle);
                return StopAndWait(port, timeout, error);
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

            bool SaveSuspension(const std::wstring& name, const Suspension& suspension, std::string& error) override
            {
                const DWORD value = ToWin32(suspension.start_type) | (suspension.running ? 0x100u : 0u);
                const LSTATUS status = RegSetKeyValueW(HKEY_LOCAL_MACHINE, ServiceKey(name).c_str(), kSuspensionValue,
                                                       REG_DWORD, &value, sizeof(value));
                if (status != ERROR_SUCCESS)
                {
                    error = Win32Error("saving the HsmVector update record", static_cast<DWORD>(status));
                    return false;
                }
                return true;
            }

            bool LoadSuspension(const std::wstring& name, std::optional<Suspension>& out, std::string& error) override
            {
                out.reset();
                DWORD value = 0;
                DWORD size = sizeof(value);
                const LSTATUS status = RegGetValueW(HKEY_LOCAL_MACHINE, ServiceKey(name).c_str(), kSuspensionValue,
                                                    RRF_RT_REG_DWORD, nullptr, &value, &size);
                if (status == ERROR_FILE_NOT_FOUND)
                    return true;
                if (status != ERROR_SUCCESS)
                {
                    error = Win32Error("reading the HsmVector update record", static_cast<DWORD>(status));
                    return false;
                }
                out = Suspension{ FromWin32(value & 0xFFu), (value & 0x100u) != 0 };
                return true;
            }

            bool ClearSuspension(const std::wstring& name, std::string& error) override
            {
                const LSTATUS status = RegDeleteKeyValueW(HKEY_LOCAL_MACHINE, ServiceKey(name).c_str(), kSuspensionValue);
                if (status != ERROR_SUCCESS && status != ERROR_FILE_NOT_FOUND)
                {
                    error = Win32Error("deleting the HsmVector update record", static_cast<DWORD>(status));
                    return false;
                }
                return true;
            }

        private:
            // The command line, display name and account. A virtual account (`NT SERVICE\<name>`) has
            // no password: lpPassword is null.
            static bool SetAccount(SC_HANDLE service, const ServiceSpec& spec, std::string& error)
            {
                if (!ChangeServiceConfigW(service, SERVICE_WIN32_OWN_PROCESS, SERVICE_NO_CHANGE, SERVICE_ERROR_NORMAL,
                        spec.command_line.c_str(), nullptr, nullptr, nullptr, spec.account.c_str(), nullptr,
                        spec.display_name.c_str()))
                {
                    error = Win32Error("setting the account and command line of the HsmVector service", GetLastError());
                    return false;
                }
                return true;
            }

            // SID type, required privileges, description and failure actions: restart on every failure,
            // a non-zero exit included.
            static bool ApplyExtras(SC_HANDLE service, const ServiceSpec& spec, std::string& error)
            {
                SERVICE_SID_INFO sid{};
                sid.dwServiceSidType = spec.sid_type == ServiceSidType::Restricted ? SERVICE_SID_TYPE_RESTRICTED
                                                                                    : SERVICE_SID_TYPE_UNRESTRICTED;
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_SERVICE_SID_INFO, &sid))
                {
                    error = Win32Error("setting the SID type of the HsmVector service", GetLastError());
                    return false;
                }
                // A double-NUL-terminated list; an empty one would mean "every privilege of the account".
                std::wstring privileges;
                for (const auto& privilege : spec.required_privileges)
                    privileges += privilege + L'\0';
                privileges += L'\0';
                SERVICE_REQUIRED_PRIVILEGES_INFOW required{};
                required.pmszRequiredPrivileges = privileges.data();
                if (!spec.required_privileges.empty() &&
                    !ChangeServiceConfig2W(service, SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, &required))
                {
                    error = Win32Error("setting the required privileges of the HsmVector service", GetLastError());
                    return false;
                }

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
        // The known folder, not the ProgramData variable an elevated caller's environment may redirect.
        const std::filesystem::path base = hsm::agent::ProgramDataDir();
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
