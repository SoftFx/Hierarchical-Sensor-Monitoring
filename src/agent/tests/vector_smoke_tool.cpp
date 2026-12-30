// The driver of tests/product_logs_smoke.ps1 (product logs, #2040, part W2 step 4): the agent's own
// code for Vector's service and the security under %ProgramData%\HSM, pointed at a scratch folder and
// a service name of the smoke's choice, so a machine with a real HsmVector (or a running HSMAgent) is
// never touched. Not shipped.
//
//   hsm_agent_vector_smoke_tool prepare-as-user <program data> <service>
//       What PrepareVectorState does, unelevated: this process's account stands in for Administrators
//       (owner and full control), NT SERVICE\<service> gets its grants. Needs no service.
//   hsm_agent_vector_smoke_tool install <program data> <install dir> <service> <vector folder> [restricted]
//   hsm_agent_vector_smoke_tool uninstall <program data> <install dir> <service>
//       InstallVector / UninstallVector with the real SCM, the state directory <program data>\HSM\vector.
//       Elevated.
//   hsm_agent_vector_smoke_tool sddl <policy|logs|state-dir|zone-read|zone-write|zone-private> <service>
//       The production descriptor for NT SERVICE\<service>.
//
// Exit codes: 0 done, 1 failed (the reason on stderr), 2 usage.

#include "agent/vector_acl.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_state_acl.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <sddl.h>

#include <filesystem>
#include <iostream>
#include <string>
#include <vector>

namespace
{
    namespace fs = std::filesystem;
    namespace vec = hsm::agent::vector;

    int Usage()
    {
        std::cerr << "usage: hsm_agent_vector_smoke_tool prepare-as-user <program data> <service>\n"
                     "       hsm_agent_vector_smoke_tool install <program data> <install dir> <service> <vector folder> [restricted]\n"
                     "       hsm_agent_vector_smoke_tool uninstall <program data> <install dir> <service>\n"
                     "       hsm_agent_vector_smoke_tool sddl <policy|logs|state-dir|zone-read|zone-write|zone-private> <service>\n";
        return 2;
    }

    int Done(bool ok, const std::string& error)
    {
        if (ok)
            return 0;
        std::cerr << "hsm_agent_vector_smoke_tool: " << error << '\n';
        return 1;
    }

    std::vector<BYTE> UserSid()
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return {};
        std::vector<BYTE> buffer(256);
        DWORD size = 0;
        const BOOL ok = GetTokenInformation(token, TokenUser, buffer.data(), static_cast<DWORD>(buffer.size()), &size);
        CloseHandle(token);
        if (!ok)
            return {};
        const PSID sid = reinterpret_cast<TOKEN_USER*>(buffer.data())->User.Sid;
        std::vector<BYTE> out(GetLengthSid(sid));
        CopySid(static_cast<DWORD>(out.size()), out.data(), sid);
        return out;
    }

    int PrepareAsUser(const fs::path& program_data, const std::wstring& service)
    {
        std::vector<BYTE> user = UserSid();
        BYTE system[SECURITY_MAX_SID_SIZE]{};
        DWORD size = sizeof(system);
        if (user.empty() || !CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &size))
            return Done(false, "cannot read this process's SID");
        vec::StateHardening how;
        how.owner_sid = user.data();
        how.granted_sids = { system, user.data() };
        how.vector_service = service;
        const fs::path root = program_data / L"HSM";
        std::string error;
        std::vector<std::string> log;
        const bool ok = vec::HardenVectorState(root / L"vector", how, error) &&
                        vec::SecureProductLogsRoot(root / L"logs", how, log, error) &&
                        vec::WritePolicyFile(root / L"logs-policy.json", vec::WindowsPolicyExample(program_data.wstring()), how, error);
        for (const auto& line : log)
            std::cout << line << '\n';
        return Done(ok, error);
    }

    int Service(bool install, const fs::path& program_data, const fs::path& install_dir, const std::wstring& service,
                const fs::path* source, bool restricted)
    {
        vec::VectorLayout layout;
        layout.install_dir = install_dir;
        layout.state_dir = program_data / L"HSM" / L"vector";
        layout.service_name = service;
        layout.sid_type = restricted ? vec::ServiceSidType::Restricted : vec::ServiceSidType::Unrestricted;
        auto scm = vec::MakeWindowsServiceManager();
        vec::VectorHost host{ *scm,
            [&](const fs::path& path, std::string& e) { return vec::PrepareVectorState(path, service, e); },
            [&](const fs::path& path, std::vector<std::string>& notes, std::string& e) {
                return vec::ReleaseVectorState(path, service, notes, e);
            } };
        std::vector<std::string> log;
        std::string error;
        const bool ok = install ? vec::InstallVector(host, layout, source, log, error)
                                : vec::UninstallVector(host, layout, log, error);
        for (const auto& line : log)
            std::cout << line << '\n';
        return Done(ok, error);
    }

    int Sddl(const std::string& which, const std::wstring& service)
    {
        vec::AclPrincipals who;
        who.vector = vec::ServiceSidString(service);
        if (which == "policy")
            std::cout << vec::PolicyFileSddl(who) << '\n';
        else if (which == "logs")
            std::cout << vec::LogsRootSddl(who) << '\n';
        else if (which == "state-dir")
            std::cout << vec::StateDirSddl(who) << '\n';
        else if (which == "zone-read")
            std::cout << vec::ZoneFolderSddl(vec::StateZone::Read, who) << '\n';
        else if (which == "zone-write")
            std::cout << vec::ZoneFolderSddl(vec::StateZone::Write, who) << '\n';
        else if (which == "zone-private")
            std::cout << vec::ZoneFolderSddl(vec::StateZone::Private, who) << '\n';
        else
            return Usage();
        return 0;
    }
} // namespace

int wmain(int argc, wchar_t** argv)
{
    std::vector<std::wstring> args(argv + 1, argv + argc);
    if (args.empty())
        return Usage();
    const std::wstring& command = args[0];
    if (command == L"prepare-as-user" && args.size() == 3)
        return PrepareAsUser(args[1], args[2]);
    if (command == L"install" && (args.size() == 5 || (args.size() == 6 && args[5] == L"restricted")))
    {
        const fs::path source(args[4]);
        return Service(true, args[1], args[2], args[3], &source, args.size() == 6);
    }
    if (command == L"uninstall" && args.size() == 4)
        return Service(false, args[1], args[2], args[3], nullptr, false);
    if (command == L"sddl" && args.size() == 3)
        return Sddl(fs::path(args[1]).string(), args[2]);
    return Usage();
}
