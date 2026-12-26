// Product logs (#2040, part W2 step 4): Vector's service account and the security under
// %ProgramData%\HSM. Name-dispatched like hsm_agent_vector_tests: `hsm_agent_vector_acl_tests <name>`
// exits 0 on pass, 77 on skip, any other non-zero on failure.
//
//   vector_acl_*       the SDDL builders (vector_acl.hpp), compared as text, and what Windows' own access
//                      check makes of them
//   vector_zones_*     the state directory's folders with their grants, unelevated: this process's
//                      account stands in for Administrators, a made-up service SID for HsmVector
//   vector_logs_root_* HSM\logs
//   vector_policy_*    HSM\logs-policy.json
//   vector_logs_host_* the hsm_logs_host_t callbacks against a fake SCM

#include "agent/vector_acl.hpp"
#include "agent/vector_logs_host.hpp"
#include "agent/vector_service.hpp"
#include "agent/vector_state_acl.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <aclapi.h>
#include <sddl.h>

#include <chrono>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <functional>
#include <iostream>
#include <map>
#include <optional>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace
{
    namespace fs = std::filesystem;
    namespace vec = hsm::agent::vector;

    int g_failures = 0;
    bool g_skipped = false;

    void Check(bool condition, const std::string& message)
    {
        if (!condition)
        {
            ++g_failures;
            std::cerr << "  FAIL: " << message << '\n';
        }
    }

    bool Contains(const std::string& text, const std::string& part) { return text.find(part) != std::string::npos; }

    fs::path ScratchDir(const std::string& tag)
    {
        const fs::path dir = fs::temp_directory_path() / ("hsm-vector-acl-" + tag + "-" + std::to_string(GetCurrentProcessId()));
        std::error_code ec;
        fs::remove_all(dir, ec);
        fs::create_directories(dir);
        return dir;
    }

    void WriteFile(const fs::path& path, const std::string& content)
    {
        fs::create_directories(path.parent_path());
        std::ofstream out(path, std::ios::binary | std::ios::trunc);
        out << content;
    }

    std::string ReadFile(const fs::path& path)
    {
        std::ifstream in(path, std::ios::binary);
        std::ostringstream text;
        text << in.rdbuf();
        return text.str();
    }

    std::string Narrow(const std::wstring& text) { return fs::path(text).u8string(); }

    // SDDL as Windows prints it back (aliases for well-known SIDs and file rights).
    std::string Normalize(const std::string& sddl)
    {
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(fs::path(sddl).c_str(), SDDL_REVISION_1, &sd, nullptr))
            return "bad SDDL " + sddl;
        LPWSTR text = nullptr;
        std::string out = "?";
        if (ConvertSecurityDescriptorToStringSecurityDescriptorW(sd, SDDL_REVISION_1,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &text, nullptr))
        {
            out = Narrow(text);
            LocalFree(text);
        }
        LocalFree(sd);
        return out;
    }

    // Owner and DACL of `path` (the entry itself) as SDDL.
    std::string Sddl(const fs::path& path)
    {
        const HANDLE handle = CreateFileW(path.c_str(), READ_CONTROL, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                          nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return "cannot open (" + std::to_string(GetLastError()) + ")";
        PSECURITY_DESCRIPTOR sd = nullptr;
        const DWORD got = GetSecurityInfo(handle, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                                          nullptr, nullptr, nullptr, nullptr, &sd);
        CloseHandle(handle);
        if (got != ERROR_SUCCESS)
            return "cannot read (" + std::to_string(got) + ")";
        LPWSTR text = nullptr;
        std::string out = "?";
        if (ConvertSecurityDescriptorToStringSecurityDescriptorW(sd, SDDL_REVISION_1,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &text, nullptr))
        {
            out = Narrow(text);
            LocalFree(text);
        }
        LocalFree(sd);
        return out;
    }

    std::string SidString(PSID sid)
    {
        LPWSTR text = nullptr;
        if (!ConvertSidToStringSidW(sid, &text))
            return {};
        const std::string out = Narrow(text);
        LocalFree(text);
        return out;
    }

    std::vector<BYTE> TokenSid(TOKEN_INFORMATION_CLASS what)
    {
        HANDLE token = nullptr;
        std::vector<BYTE> sid;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return sid;
        DWORD size = 0;
        GetTokenInformation(token, what, nullptr, 0, &size);
        std::vector<BYTE> buffer(size);
        if (GetTokenInformation(token, what, buffer.data(), size, &size))
        {
            const PSID found = what == TokenOwner ? reinterpret_cast<TOKEN_OWNER*>(buffer.data())->Owner
                                                  : reinterpret_cast<TOKEN_USER*>(buffer.data())->User.Sid;
            sid.resize(GetLengthSid(found));
            CopySid(static_cast<DWORD>(sid.size()), sid.data(), found);
        }
        CloseHandle(token);
        return sid;
    }

    std::vector<BYTE> ParseSid(const std::string& text)
    {
        PSID sid = nullptr;
        std::vector<BYTE> out;
        if (ConvertStringSidToSidW(fs::path(text).c_str(), &sid))
        {
            out.assign(static_cast<BYTE*>(sid), static_cast<BYTE*>(sid) + GetLengthSid(sid));
            LocalFree(sid);
        }
        return out;
    }

    bool GrantSid(const fs::path& path, const std::string& sid, DWORD mask, ACCESS_MODE mode = GRANT_ACCESS);

    // The SIDs `sc showsid` printed on 2026-12-05 for these names (the derivation is fixed by Windows).
    const std::string kHsmVectorSid = "S-1-5-80-2248615491-3012399216-2707963910-2726264947-1420143837";
    const std::string kHsmVectorSmokeSid = "S-1-5-80-718432771-3830210171-1472546434-2503050517-3538208896";

    // Everything done as for real, with the owner this process gives new objects standing in for
    // Administrators (unelevated the owner can only be set to it) and the smoke's service SID standing
    // in for HsmVector (any SID can be named in a DACL; only an account can use it).
    struct AsThisUser
    {
        std::vector<BYTE> user = TokenSid(TokenOwner);
        std::vector<BYTE> vector = ParseSid(kHsmVectorSmokeSid);
        BYTE system[SECURITY_MAX_SID_SIZE]{};
        vec::StateHardening how;
        vec::AclPrincipals who;

        AsThisUser()
        {
            DWORD size = sizeof(system);
            CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &size);
            Check(!user.empty() && !vector.empty(), "setup: the SIDs");
            how.owner_sid = user.data();
            how.granted_sids = { system, user.data() };
            how.vector_sid = vector.data();
            who.owner = SidString(user.data());
            who.full = { "SY", SidString(user.data()) };
            who.vector = kHsmVectorSmokeSid;
        }
    };

    // --- The builders ----------------------------------------------------------------------------

    vec::AclPrincipals Production()
    {
        vec::AclPrincipals who;
        who.vector = "S-1-5-80-1-2-3-4-5";
        return who;
    }

    // Each descriptor is exactly the ACEs aicontext/features/agent/feature.md documents.
    void SddlIsExactlyTheDocumentedAces()
    {
        const vec::AclPrincipals who = Production();
        const std::string v = who.vector;
        Check(vec::StateRootSddl(who) == "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", "HSM: " + vec::StateRootSddl(who));
        // Vector reads HSM\vector itself, nothing below it inherits that (it expands --config-dir as a glob).
        Check(vec::StateDirSddl(who) == "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200a9;;;" + v + ")",
              "HSM\\vector: " + vec::StateDirSddl(who));
        Check(vec::ZoneFolderSddl(vec::StateZone::Read, who) ==
                  "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;" + v + ")",
              "config and shared: Vector reads: " + vec::ZoneFolderSddl(vec::StateZone::Read, who));
        Check(vec::ZoneFolderSddl(vec::StateZone::Write, who) ==
                  "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1301bf;;;" + v + ")",
              "data and metrics: Vector modifies: " + vec::ZoneFolderSddl(vec::StateZone::Write, who));
        Check(vec::ZoneFolderSddl(vec::StateZone::Private, who) == "O:BAD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)",
              "staging and handover: inherited, nothing for Vector: " + vec::ZoneFolderSddl(vec::StateZone::Private, who));
        Check(vec::ZoneEntrySddl(vec::StateZone::Read, who, false) ==
                  "O:BAD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)(A;ID;0x1200a9;;;" + v + ")",
              "a file in config: " + vec::ZoneEntrySddl(vec::StateZone::Read, who, false));
        Check(vec::ZoneEntrySddl(vec::StateZone::Write, who, true) ==
                  "O:BAD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;0x1301bf;;;" + v + ")",
              "a folder in data: " + vec::ZoneEntrySddl(vec::StateZone::Write, who, true));
        Check(vec::ZoneEntrySddl(vec::StateZone::Private, who, false) == "O:BAD:AI(A;ID;FA;;;SY)(A;ID;FA;;;BA)",
              "applied.json: " + vec::ZoneEntrySddl(vec::StateZone::Private, who, false));
        Check(vec::LogsRootSddl(who) == "O:BAD:PAI(D;;0x4;;;" + v + ")(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200ad;;;AU)"
                                        "(A;OICIIO;FA;;;CO)(A;OICI;0x1200a9;;;" + v + ")",
              "HSM\\logs: " + vec::LogsRootSddl(who));
        Check(vec::PolicyFileSddl(who) == "O:BAD:PAI(A;;FA;;;SY)(A;;FA;;;BA)(A;;FR;;;AU)", "the policy file: " + vec::PolicyFileSddl(who));

        // Without a Vector SID (the uninstall) nothing names it.
        vec::AclPrincipals none = who;
        none.vector.clear();
        Check(vec::ZoneFolderSddl(vec::StateZone::Write, none) == vec::ZoneFolderSddl(vec::StateZone::Private, none),
              "the uninstall's data: inherited like staging");
        Check(vec::LogsRootSddl(none) == "O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200ad;;;AU)(A;OICIIO;FA;;;CO)",
              "the uninstall's HSM\\logs: " + vec::LogsRootSddl(none));
        // Every one is SDDL Windows takes.
        for (const auto& sddl : { vec::StateRootSddl(who), vec::StateDirSddl(who), vec::ZoneFolderSddl(vec::StateZone::Read, who),
                 vec::ZoneEntrySddl(vec::StateZone::Write, who, false), vec::LogsRootSddl(who), vec::PolicyFileSddl(who) })
            Check(!Contains(Normalize(sddl), "bad SDDL"), "Windows parses " + sddl);
        Check(vec::rights::kReadExecute == (FILE_GENERIC_READ | FILE_GENERIC_EXECUTE), "RX is FILE_GENERIC_READ | FILE_GENERIC_EXECUTE");
        Check(vec::rights::kModify == (FILE_GENERIC_READ | FILE_GENERIC_WRITE | FILE_GENERIC_EXECUTE | DELETE), "M");
        Check(vec::rights::kAddSubdirectory == FILE_ADD_SUBDIRECTORY, "AD");
    }

    void ZoneOfNamesTheFolders()
    {
        Check(vec::ZoneOf(L"config") == vec::StateZone::Read && vec::ZoneOf(L"SHARED") == vec::StateZone::Read, "read");
        // Where the configuration is written before it is moved into config (#2113): a moved file keeps
        // its ACL, so it gets config's.
        Check(vec::ZoneOf(L"incoming") == vec::StateZone::Read, "incoming: as config");
        // The administrator's own Vector configuration (#2118 part 8): Vector reads it as config.
        Check(vec::ZoneOf(L"local") == vec::StateZone::Read, "local: as config");
        Check(vec::ZoneOf(L"data") == vec::StateZone::Write && vec::ZoneOf(L"Metrics") == vec::StateZone::Write, "write");
        for (const wchar_t* name : { L"staging", L"handover", L"applied.json", L"data.old", L"configs", L"" })
            Check(vec::ZoneOf(name) == vec::StateZone::Private, Narrow(name) + ": nothing for Vector");
        Check(vec::StateFolders().size() == 8, "eight folders");
    }

    // RtlCreateServiceSid gives what `sc showsid` prints.
    void ServiceSidIsTheVirtualAccounts()
    {
        Check(vec::ServiceSidString(L"HsmVector") == kHsmVectorSid, "HsmVector: " + vec::ServiceSidString(L"HsmVector"));
        Check(vec::ServiceSidString(L"hsmvector") == kHsmVectorSid, "names compare without case");
        Check(vec::ServiceSidString(L"HsmVectorSmoke") == kHsmVectorSmokeSid, "HsmVectorSmoke");
        Check(vec::ServiceSidString(L"").empty(), "no name, no SID");
    }

    // The example is the Windows defaults of policy.rs written out: Rust parses it to
    // Policy::defaults_for (tests/windows_agent_state.rs, run by the smoke).
    void PolicyExampleIsTheWindowsDefaults()
    {
        const std::string text = vec::WindowsPolicyExample(L"C:\\ProgramData");
        Check(text ==
                  "{\n"
                  "  \"sinkHosts\": [],\n"
                  "  \"readRoots\": [\n"
                  "    \"C:\\\\ProgramData\\\\HSM\\\\logs\"\n"
                  "  ],\n"
                  "  \"deletionRoots\": [\n"
                  "    \"C:\\\\ProgramData\\\\HSM\\\\logs\"\n"
                  "  ],\n"
                  "  \"minRetentionSecs\": 3600,\n"
                  "  \"deleteUndelivered\": true,\n"
                  "  \"eventLogChannels\": []\n"
                  "}\n",
              "the example:\n" + text);
    }

    // --- What Windows' access check makes of HSM\logs ---------------------------------------------

    // This process's token with Administrators deny-only, as any local account's (the CI runner is
    // elevated), for impersonation.
    struct Token
    {
        HANDLE h = nullptr;
        Token()
        {
            HANDLE process = nullptr;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY, &process))
                return;
            BYTE admins[SECURITY_MAX_SID_SIZE]{};
            DWORD size = sizeof(admins);
            CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admins, &size);
            SID_AND_ATTRIBUTES disable{ admins, 0 };
            HANDLE restricted = nullptr;
            if (CreateRestrictedToken(process, 0, 1, &disable, 0, nullptr, 0, nullptr, &restricted))
            {
                DuplicateToken(restricted, SecurityImpersonation, &h);
                CloseHandle(restricted);
            }
            CloseHandle(process);
        }
        ~Token()
        {
            if (h != nullptr)
                CloseHandle(h);
        }
    };

    struct Sd
    {
        PSECURITY_DESCRIPTOR p = nullptr;
        bool private_object = false;
        // AccessCheck needs a group as well; any will do.
        explicit Sd(const std::string& sddl)
        {
            std::string text = sddl;
            const std::size_t dacl = text.find("D:");
            if (dacl != std::string::npos && text.find("G:") == std::string::npos)
                text.insert(dacl, "G:SY");
            ConvertStringSecurityDescriptorToSecurityDescriptorW(fs::path(text).c_str(), SDDL_REVISION_1, &p, nullptr);
        }
        Sd() = default;
        Sd(const Sd&) = delete;
        Sd& operator=(const Sd&) = delete;
        ~Sd()
        {
            if (p == nullptr)
                return;
            if (private_object)
                DestroyPrivateObjectSecurity(&p);
            else
                LocalFree(p);
        }
    };

    GENERIC_MAPPING FileMapping()
    {
        return { FILE_GENERIC_READ, FILE_GENERIC_WRITE, FILE_GENERIC_EXECUTE, FILE_ALL_ACCESS };
    }

    // Whether this process's own token gets `desired` under `sd`.
    bool Allowed(const Token& token, PSECURITY_DESCRIPTOR sd, DWORD desired)
    {
        GENERIC_MAPPING mapping = FileMapping();
        PRIVILEGE_SET privileges{};
        DWORD privileges_size = sizeof(privileges);
        DWORD granted = 0;
        BOOL status = FALSE;
        if (!AccessCheck(sd, token.h, desired, &mapping, &privileges, &privileges_size, &granted, &status))
            return false;
        return status != FALSE;
    }

    // What an object created below `parent` gets, as Windows computes it; `creator` names its owner.
    void Child(const Token& token, PSECURITY_DESCRIPTOR parent, bool is_dir, const std::string& creator, Sd& out)
    {
        Sd creator_sd(creator.empty() ? std::string() : "O:" + creator);
        GENERIC_MAPPING mapping = FileMapping();
        CreatePrivateObjectSecurityEx(parent, creator.empty() ? nullptr : creator_sd.p, &out.p, nullptr, is_dir ? TRUE : FALSE,
            SEF_DACL_AUTO_INHERIT | SEF_AVOID_OWNER_CHECK | SEF_AVOID_PRIVILEGE_CHECK, token.h, &mapping);
        out.private_object = true;
    }

    std::string Text(PSECURITY_DESCRIPTOR sd)
    {
        LPWSTR text = nullptr;
        std::string out = "?";
        if (sd != nullptr &&
            ConvertSecurityDescriptorToStringSecurityDescriptorW(sd, SDDL_REVISION_1,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &text, nullptr))
        {
            out = Narrow(text);
            LocalFree(text);
        }
        return out;
    }

    // This process's account is an Authenticated User and, unelevated, not an administrator: it may
    // create its application folder in HSM\logs and write there, and gets nothing in another account's.
    void LogsRootLetsAccountsCreateOnlyTheirOwnFolders()
    {
        Token token;
        Check(token.h != nullptr, "setup: an impersonation token");
        Sd root(vec::LogsRootSddl(Production()));
        Check(root.p != nullptr, "setup: the descriptor");
        Check(Allowed(token, root.p, FILE_ADD_SUBDIRECTORY), "a local account creates a folder in HSM\\logs");
        Check(Allowed(token, root.p, FILE_LIST_DIRECTORY | FILE_TRAVERSE), "and lists it");
        Check(!Allowed(token, root.p, FILE_ADD_FILE), "but puts no file directly in it");
        Check(!Allowed(token, root.p, DELETE) && !Allowed(token, root.p, FILE_DELETE_CHILD) && !Allowed(token, root.p, WRITE_DAC),
              "nor deletes, renames or re-secures it");

        // Its own folder and what it writes there: full control (CREATOR OWNER).
        const std::string me = SidString(TokenSid(TokenUser).data());
        Sd mine;
        Child(token, root.p, true, me, mine);
        Check(Allowed(token, mine.p, FILE_ALL_ACCESS), "full control of its own folder: " + Text(mine.p));
        Sd mine_file;
        Child(token, mine.p, false, me, mine_file);
        Check(Allowed(token, mine_file.p, FILE_ALL_ACCESS), "and of its files: " + Text(mine_file.p));
        Check(Contains(Text(mine_file.p), "0x1200a9;;;S-1-5-80-1-2-3-4-5)"), "Vector reads them: " + Text(mine_file.p));
        Check(Contains(Text(mine_file.p), "FA;;;SY)") && Contains(Text(mine_file.p), "FA;;;BA)"),
              "SYSTEM (the agent's deletion) and Administrators keep full control: " + Text(mine_file.p));

        // Another account's folder and files: nothing, not even read.
        const std::string other = "S-1-5-21-1000000001-1000000002-1000000003-1001";
        Sd theirs;
        Child(token, root.p, true, other, theirs);
        Check(Contains(Text(theirs.p), "O:" + other), "setup: owned by the other account: " + Text(theirs.p));
        Check(!Allowed(token, theirs.p, FILE_ADD_FILE) && !Allowed(token, theirs.p, FILE_ADD_SUBDIRECTORY) &&
                  !Allowed(token, theirs.p, DELETE) && !Allowed(token, theirs.p, FILE_LIST_DIRECTORY),
              "no write, add, delete or list in another account's folder: " + Text(theirs.p));
        Sd their_file;
        Child(token, theirs.p, false, other, their_file);
        Check(!Allowed(token, their_file.p, FILE_WRITE_DATA) && !Allowed(token, their_file.p, FILE_APPEND_DATA) &&
                  !Allowed(token, their_file.p, FILE_READ_DATA) && !Allowed(token, their_file.p, DELETE),
              "no write, append, read or delete of another account's file: " + Text(their_file.p));
        Check(Contains(Text(their_file.p), "0x1200a9;;;S-1-5-80-1-2-3-4-5)"), "Vector reads that one too: " + Text(their_file.p));

        // Fail first: the same root with the Authenticated Users ACE inheritable would let this account
        // write into another account's folder; the documented one does not.
        std::string loose = vec::LogsRootSddl(Production());
        loose.replace(loose.find("(A;;0x1200ad;;;AU)"), std::strlen("(A;;0x1200ad;;;AU)"), "(A;OICI;0x1301bf;;;AU)");
        Sd loose_root(loose);
        Sd loose_theirs;
        Child(token, loose_root.p, true, other, loose_theirs);
        Check(Allowed(token, loose_theirs.p, FILE_ADD_FILE), "the check sees an inheritable write when there is one");
    }

    // --- The state directory's folders, for real, unelevated --------------------------------------

    // Each folder gets its documented DACL, and what is created in it later inherits Vector's grant
    // (or no grant) from it.
    void ZonesGetTheirOwnGrants()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("zones");
        const fs::path state = base / "HSM" / "vector";
        std::string error;
        Check(vec::HardenVectorState(state, as.how, error), "fresh: " + error);
        for (const auto& name : vec::StateFolders())
            Check(Sddl(state / name) == Normalize(vec::ZoneFolderSddl(vec::ZoneOf(name), as.who)),
                  "fresh " + Narrow(name) + ": " + Sddl(state / name) + " expected " +
                      Normalize(vec::ZoneFolderSddl(vec::ZoneOf(name), as.who)));
        Check(Sddl(state) == Normalize(vec::StateDirSddl(as.who)), "vector: " + Sddl(state));
        Check(Sddl(state.parent_path()) == Normalize(vec::StateRootSddl(as.who)), "HSM: " + Sddl(state.parent_path()));
        Check(!Contains(Sddl(state / "staging"), kHsmVectorSmokeSid), "the folder's grant is not inherited: " + Sddl(state / "staging"));

        // The agent's files: the logins readable by Vector, the staged copy and applied.json not.
        WriteFile(state / "shared" / "secrets.json", "{}");
        WriteFile(state / "staging" / "secrets.json", "{}");
        WriteFile(state / "applied.json", "{}");
        WriteFile(state / "handover" / "host-configuration.json", "{}");
        WriteFile(state / "data" / "files_a" / "checkpoints.json", "{}");
        WriteFile(state / "metrics" / "metrics-2026120500.json", "{}");
        const auto file = [&](vec::StateZone zone) { return Normalize(vec::ZoneEntrySddl(zone, as.who, false)); };
        Check(Sddl(state / "shared" / "secrets.json") == file(vec::StateZone::Read), "shared\\secrets.json: " + Sddl(state / "shared" / "secrets.json"));
        Check(Sddl(state / "staging" / "secrets.json") == file(vec::StateZone::Private), "staging\\secrets.json: " + Sddl(state / "staging" / "secrets.json"));
        Check(Sddl(state / "applied.json") == file(vec::StateZone::Private), "applied.json: " + Sddl(state / "applied.json"));
        Check(Sddl(state / "handover" / "host-configuration.json") == file(vec::StateZone::Private), "the handover file");
        Check(Sddl(state / "data" / "files_a" / "checkpoints.json") == file(vec::StateZone::Write), "data: " + Sddl(state / "data" / "files_a" / "checkpoints.json"));
        Check(Sddl(state / "metrics" / "metrics-2026120500.json") == file(vec::StateZone::Write), "metrics");
        for (const auto& path : { state / "staging", state / "handover", state / "applied.json", state / "staging" / "secrets.json" })
            Check(!Contains(Sddl(path), kHsmVectorSmokeSid), Narrow(path.wstring()) + ": nothing for Vector");

        // A configuration file is written in incoming and moved into config, where it keeps the ACL it
        // got in incoming (#2113): the same as a file written in config itself.
        Check(Sddl(state / "incoming") == Sddl(state / "config"), "incoming as config: " + Sddl(state / "incoming"));
        WriteFile(state / "config" / "written.json", "{}");
        WriteFile(state / "incoming" / "moved.json", "{}");
        Check(MoveFileExW((state / "incoming" / "moved.json").c_str(), (state / "config" / "moved.json").c_str(),
                          MOVEFILE_REPLACE_EXISTING) != 0,
              "setup: moved into config");
        Check(Sddl(state / "config" / "written.json") == file(vec::StateZone::Read), "config\\written.json: " + Sddl(state / "config" / "written.json"));
        Check(Sddl(state / "config" / "moved.json") == Sddl(state / "config" / "written.json"),
              "a file moved from incoming reads as one written in config: " + Sddl(state / "config" / "moved.json"));

        // In place: the grants stay, an explicit ACE on a file in config goes.
        Check(_wsystem((L"icacls \"" + (state / "shared" / "secrets.json").wstring() + L"\" /grant *S-1-1-0:R >nul").c_str()) == 0,
              "setup: an explicit Everyone read ACE");
        // The local folder (#2118 part 8) is set again on every pass, not only when it is created.
        Check(_wsystem((L"icacls \"" + (state / "local").wstring() + L"\" /grant *S-1-1-0:R >nul").c_str()) == 0,
              "setup: an explicit Everyone read ACE on local");
        Check(Sddl(state / "local") != Normalize(vec::ZoneFolderSddl(vec::StateZone::Read, as.who)), "setup: local changed");
        Check(vec::HardenVectorState(state, as.how, error), "in place: " + error);
        Check(Sddl(state / "shared" / "secrets.json") == file(vec::StateZone::Read), "the explicit ACE is gone: " + Sddl(state / "shared" / "secrets.json"));
        Check(Sddl(state / "local") == Normalize(vec::ZoneFolderSddl(vec::StateZone::Read, as.who)),
              "local has its DACL again: " + Sddl(state / "local"));
        Check(Sddl(state / "data") == Normalize(vec::ZoneFolderSddl(vec::StateZone::Write, as.who)), "data keeps Vector's grant");

        // Vector's write grant is accepted in data only: the same ACE on staging is refused.
        Check(GrantSid(state / "staging" / "secrets.json", kHsmVectorSmokeSid, vec::rights::kModify),
              "setup: Vector may modify a staged file");
        Check(!vec::HardenVectorState(state, as.how, error) && Contains(error, "secrets.json"),
              "Vector's write outside data and metrics is refused: " + error);
        Check(GrantSid(state / "staging" / "secrets.json", kHsmVectorSmokeSid, 0, REVOKE_ACCESS), "setup: removed again");

        // A file where a folder belongs.
        fs::remove_all(state / "metrics");
        WriteFile(state / "metrics", "not a folder");
        Check(!vec::HardenVectorState(state, as.how, error) && Contains(error, "metrics") && Contains(error, "file"),
              "a file in a folder's place is refused: " + error);
        fs::remove(state / "metrics");
        Check(vec::HardenVectorState(state, as.how, error), "the folder is created again: " + error);
        Check(Sddl(state / "metrics") == Normalize(vec::ZoneFolderSddl(vec::StateZone::Write, as.who)), "with its grant");

        // The uninstall's mode: every grant taken back, files kept.
        vec::StateHardening release = as.how;
        release.grant_vector = false;
        Check(vec::HardenVectorState(state, release, error), "released: " + error);
        for (const auto& name : vec::StateFolders())
            Check(!Contains(Sddl(state / name), kHsmVectorSmokeSid), "released " + Narrow(name) + ": " + Sddl(state / name));
        Check(!Contains(Sddl(state / "data" / "files_a" / "checkpoints.json"), kHsmVectorSmokeSid), "released data file");
        Check(!Contains(Sddl(state), kHsmVectorSmokeSid), "released vector: " + Sddl(state));
        Check(ReadFile(state / "data" / "files_a" / "checkpoints.json") == "{}", "kept");
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // An explicit ACE for `sid` on `path` (icacls refuses a service SID that resolves to no account).
    bool GrantSid(const fs::path& path, const std::string& sid, DWORD mask, ACCESS_MODE mode)
    {
        std::vector<BYTE> bytes = ParseSid(sid);
        PACL old_dacl = nullptr;
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (bytes.empty() || GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr,
                                 &old_dacl, nullptr, &sd) != ERROR_SUCCESS)
            return false;
        EXPLICIT_ACCESSW access{};
        access.grfAccessPermissions = mask;
        access.grfAccessMode = mode;
        access.grfInheritance = NO_INHERITANCE;
        access.Trustee.TrusteeForm = TRUSTEE_IS_SID;
        access.Trustee.ptstrName = reinterpret_cast<LPWSTR>(bytes.data());
        PACL new_dacl = nullptr;
        const bool ok = SetEntriesInAclW(1, &access, old_dacl, &new_dacl) == ERROR_SUCCESS &&
                        SetNamedSecurityInfoW(const_cast<LPWSTR>(path.c_str()), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION,
                            nullptr, nullptr, new_dacl, nullptr) == ERROR_SUCCESS;
        LocalFree(new_dacl);
        LocalFree(sd);
        return ok;
    }

    bool MakeJunction(const fs::path& link, const fs::path& target)
    {
        return _wsystem((L"mklink /J \"" + link.wstring() + L"\" \"" + target.wstring() + L"\" >nul").c_str()) == 0;
    }

    // HSM\logs: created with its DACL; an existing one gets it again; a link is refused; the
    // uninstall removes Vector's ACEs from it and their inherited copies below.
    void LogsRootIsSecuredAndReleased()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("logs");
        const fs::path logs = base / "HSM" / "logs";
        fs::create_directories(logs.parent_path());
        std::vector<std::string> notes;
        std::string error;
        std::error_code ec_unused;
        Check(vec::SecureProductLogsRoot(logs, as.how, notes, error), "fresh: " + error);
        const std::string expected = Normalize(vec::LogsRootSddl(as.who));
        Check(Sddl(logs) == expected, "fresh: " + Sddl(logs) + " expected " + expected);
        WriteFile(logs / "app" / "app.log", "a line");
        Check(Contains(Sddl(logs / "app" / "app.log"), "0x1200a9;;;" + kHsmVectorSmokeSid + ")"),
              "an application's file is readable by Vector: " + Sddl(logs / "app" / "app.log"));

        Check(_wsystem((L"icacls \"" + logs.wstring() + L"\" /grant *S-1-1-0:(OI)(CI)M >nul").c_str()) == 0, "setup: a loose ACE");
        Check(vec::SecureProductLogsRoot(logs, as.how, notes, error), "again: " + error);
        Check(Sddl(logs) == expected, "the DACL is set again: " + Sddl(logs));

        // The uninstall touches the root only: nothing below it is walked (a walk by name could be sent
        // through a junction swapped in between two steps), so what is below keeps its descriptor, the
        // inherited copies of Vector's ACE included (inert once the service is deleted).
        Check(_wsystem((L"icacls \"" + (logs / "app" / "app.log").wstring() + L"\" /grant *S-1-5-32-545:R >nul").c_str()) == 0,
              "setup: an application's own explicit ACE");
        const fs::path outside = base / "outside";
        fs::create_directories(outside);
        Check(MakeJunction(logs / "app" / "link", outside), "setup: a junction below the root");
        const std::string app_before = Sddl(logs / "app");
        const std::string file_before = Sddl(logs / "app" / "app.log");
        const std::string outside_before = Sddl(outside);
        vec::StateHardening release = as.how;
        release.grant_vector = false;
        notes.clear();
        Check(vec::SecureProductLogsRoot(logs, release, notes, error), "released: " + error);
        Check(!Contains(Sddl(logs), kHsmVectorSmokeSid), "the root names Vector no more: " + Sddl(logs));
        Check(Sddl(logs) == Normalize(vec::LogsRootSddl(vec::AclPrincipals{ as.who.owner, as.who.full, "", as.who.users })),
              "the root is the release descriptor: " + Sddl(logs));
        Check(Sddl(logs / "app") == app_before, "the folder below is untouched: " + Sddl(logs / "app") + " was " + app_before);
        Check(Sddl(logs / "app" / "app.log") == file_before, "the file below is untouched: " + Sddl(logs / "app" / "app.log"));
        Check(Sddl(outside) == outside_before, "the junction's target is untouched");
        Check(ReadFile(logs / "app" / "app.log") == "a line", "the logs stay");
        Check(notes.size() == 1 && Contains(notes.front(), "inert"), "one note on the inherited copies left");
        fs::remove(logs / "app" / "link", ec_unused);

        // A release with no HSM\logs creates nothing.
        const fs::path none = base / "none" / "HSM" / "logs";
        Check(vec::SecureProductLogsRoot(none, release, notes, error) && !fs::exists(none), "nothing created: " + error);

        // A junction at HSM\logs is refused and its target untouched.
        const fs::path target = base / "elsewhere";
        fs::create_directories(target);
        const std::string before = Sddl(target);
        const fs::path linked = base / "linked" / "HSM" / "logs";
        fs::create_directories(linked.parent_path());
        Check(MakeJunction(linked, target), "setup: a junction");
        Check(!vec::SecureProductLogsRoot(linked, as.how, notes, error) && Contains(error, "junction"), "refused: " + error);
        Check(Sddl(target) == before, "the target is untouched");
        std::error_code ec;
        fs::remove(linked, ec);
        fs::remove_all(base, ec);
    }

    // HSM\logs-policy.json: written once with its security, its content kept afterwards.
    void PolicyFileIsWrittenOnceWithItsSecurity()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("policy");
        const fs::path path = base / "HSM" / "logs-policy.json";
        fs::create_directories(path.parent_path());
        std::string error;
        const std::string example = vec::WindowsPolicyExample(base.wstring());
        Check(vec::WritePolicyFile(path, example, as.how, error), "written: " + error);
        Check(ReadFile(path) == example, "the example's text");
        const std::string expected = Normalize(vec::PolicyFileSddl(as.who));
        Check(Sddl(path) == expected, "its security: " + Sddl(path) + " expected " + expected);

        WriteFile(path, "{\"sinkHosts\": [\"logs.example.com\"]}"); // an administrator's edit
        Check(_wsystem((L"icacls \"" + path.wstring() + L"\" /grant *S-1-5-32-545:M >nul").c_str()) == 0, "setup: Users may write it");
        Check(vec::WritePolicyFile(path, example, as.how, error), "again: " + error);
        Check(ReadFile(path) == "{\"sinkHosts\": [\"logs.example.com\"]}", "an existing policy keeps its content");
        Check(Sddl(path) == expected, "and gets its security again: " + Sddl(path));

        const fs::path link = base / "HSM" / "other-name.json";
        Check(CreateHardLinkW(link.c_str(), path.c_str(), nullptr) != 0, "setup: a second name");
        Check(!vec::WritePolicyFile(path, example, as.how, error) && Contains(error, "hard link"), "a hard link is refused: " + error);
        fs::remove(link);

        const fs::path folder = base / "HSM" / "folder.json";
        fs::create_directories(folder);
        Check(!vec::WritePolicyFile(folder, example, as.how, error) && Contains(error, "folder"), "a folder is refused: " + error);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // PrepareVectorState under a made-up %ProgramData% fails only where an unelevated process must: it
    // cannot make Administrators the owner. The full run is the elevated smoke's.
    void PrepareNeedsElevation()
    {
        HANDLE token = nullptr;
        TOKEN_ELEVATION elevation{};
        DWORD size = 0;
        const bool elevated = OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token) &&
                              GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &size) &&
                              elevation.TokenIsElevated != 0;
        if (token != nullptr)
            CloseHandle(token);
        const fs::path base = ScratchDir("prepare");
        std::string error;
        const bool ok = vec::PrepareVectorState(base / "HSM" / "vector", L"HsmVectorSmoke", error);
        if (elevated)
        {
            Check(ok, "elevated: " + error);
            Check(Sddl(base / "HSM" / "logs") == Normalize(vec::LogsRootSddl([] {
                      vec::AclPrincipals who;
                      who.vector = kHsmVectorSmokeSid;
                      return who;
                  }())),
                  "HSM\\logs: " + Sddl(base / "HSM" / "logs"));
            Check(ReadFile(base / "HSM" / "logs-policy.json") == vec::WindowsPolicyExample(base.wstring()), "the policy");
        }
        else
            Check(!ok && Contains(error, "error 1307"), "unelevated: the owner cannot be Administrators (ERROR_INVALID_OWNER): " + error);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // --- A read root outside HSM\logs (--allow-logs-folder, #2118 part 7) --------------------------

    // The ACEs of an SDDL string, "(...)" each.
    std::vector<std::string> Aces(const std::string& sddl)
    {
        std::vector<std::string> out;
        for (std::size_t at = sddl.find('('); at != std::string::npos; at = sddl.find('(', at + 1))
            out.push_back(sddl.substr(at, sddl.find(')', at) - at + 1));
        return out;
    }

    bool HasEveryAce(const std::string& sddl, const std::string& of)
    {
        for (const auto& ace : Aces(of))
            if (!Contains(sddl, ace))
                return false;
        return true;
    }

    // Vector's ACEs are added to the DACLs the folders have (nothing of theirs lost): inheritable read on the
    // folder, so a file already there and one created later get it; on each folder above it, below the stop,
    // pass-through of that folder alone (read attributes, not list: HsmVector sees no sibling's name); again,
    // nothing changes. Unelevated: this account owns the scratch folders.
    void ReadRootGrantIsAddedToTheFoldersDacls()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("read-root");
        const fs::path folder = base / "Logs" / "Billing";
        WriteFile(folder / "api" / "before.log", "a line\n");
        fs::create_directories(base / "Logs" / "Sibling");
        const std::string base_before = Sddl(base);
        const std::string logs_before = Sddl(base / "Logs");
        const std::string folder_before = Sddl(folder);
        std::vector<std::string> log;
        std::string error;
        Check(vec::GrantVectorRead(folder, base, as.how, log, error), "grant: " + error);
        const std::string ace = Normalize("D:" + vec::ReadRootAce(kHsmVectorSmokeSid));
        const std::string parent_ace = Normalize("D:" + vec::ReadRootParentAce(kHsmVectorSmokeSid));
        Check(Contains(vec::ReadRootAce("S-1-5-80-1"), "(A;OICI;0x1200a9;;;S-1-5-80-1)") &&
                  vec::ReadRootParentAce("S-1-5-80-1") == "(A;;0x1000a0;;;S-1-5-80-1)",
              "the documented ACEs");
        Check(vec::rights::kPassThrough == (FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE) &&
                  (vec::rights::kPassThrough & FILE_LIST_DIRECTORY) == 0,
              "pass-through does not list");
        Check(HasEveryAce(Sddl(folder), ace) && HasEveryAce(Sddl(folder), folder_before), "the folder: " + Sddl(folder));
        Check(HasEveryAce(Sddl(base / "Logs"), parent_ace) && HasEveryAce(Sddl(base / "Logs"), logs_before),
              "the folder above it: " + Sddl(base / "Logs"));
        Check(Sddl(base) == base_before, "the stop is not changed: " + Sddl(base));
        Check(!Contains(Sddl(base / "Logs" / "Sibling"), kHsmVectorSmokeSid), "nor a sibling: " + Sddl(base / "Logs" / "Sibling"));
        const std::string inherited = "(A;ID;0x1200a9;;;" + kHsmVectorSmokeSid + ")";
        Check(Contains(Sddl(folder / "api"), "(A;OICIID;0x1200a9;;;" + kHsmVectorSmokeSid + ")"),
              "a folder already below: " + Sddl(folder / "api"));
        Check(Contains(Sddl(folder / "api" / "before.log"), inherited), "a file already there: " + Sddl(folder / "api" / "before.log"));
        WriteFile(folder / "api" / "after.log", "a line\n");
        Check(Contains(Sddl(folder / "api" / "after.log"), inherited), "a file created later: " + Sddl(folder / "api" / "after.log"));
        Check(log.size() == 2, "two lines: " + std::to_string(log.size()));

        const std::string folder_now = Sddl(folder);
        const std::string logs_now = Sddl(base / "Logs");
        log.clear();
        Check(vec::GrantVectorRead(folder, base, as.how, log, error), "again: " + error);
        Check(Sddl(folder) == folder_now && Sddl(base / "Logs") == logs_now, "again: nothing changes");
        Check(log.size() == 2 && Contains(log[0], "already") && Contains(log[1], "already"), "again: says so");

        // Refused before anything changes: a missing folder, a file, a junction on the way or in its place.
        log.clear();
        Check(!vec::GrantVectorRead(base / "Logs" / "missing", base, as.how, log, error) && Contains(error, "does not exist") &&
                  log.empty(),
              "missing: " + error);
        Check(!vec::GrantVectorRead(folder / "api" / "before.log", base, as.how, log, error) && Contains(error, "not a folder"),
              "a file: " + error);
        const fs::path outside = ScratchDir("read-root-target");
        fs::create_directories(outside / "inner");
        const std::string outside_before = Sddl(outside / "inner");
        const std::string outside_root_before = Sddl(outside);
        Check(MakeJunction(base / "Linked", outside), "setup: a junction");
        Check(!vec::GrantVectorRead(base / "Linked" / "inner", base, as.how, log, error) && Contains(error, "junction"),
              "a junction above it: " + error);
        Check(!vec::GrantVectorRead(base / "Linked", base, as.how, log, error) && Contains(error, "junction"),
              "a junction itself: " + error);
        Check(Sddl(outside / "inner") == outside_before && Sddl(outside) == outside_root_before,
              "what a junction names is not changed");

        // A junction put in after the path was given, just before a folder is opened (the race of a user who can
        // replace a folder): in the folder's place, on the way to it, or in place of a folder above it opened
        // after the folder itself; no junction's target gets an ACE, and nothing else changes either.
        fs::create_directories(base / "Swapped" / "inner");
        fs::create_directories(base / "Way" / "inner");
        fs::create_directories(base / "Up" / "inner");
        bool up_renamed = false;
        vec::StateHardening racing = as.how;
        racing.before_open = [&](const fs::path& path) {
            std::error_code e;
            if (path == base / "Swapped" / "inner")
            {
                fs::rename(base / "Swapped" / "inner", base / "Swapped" / "moved", e);
                MakeJunction(base / "Swapped" / "inner", outside / "inner");
            }
            else if (path == base / "Way" / "inner")
            {
                fs::rename(base / "Way", base / "WayMoved", e);
                MakeJunction(base / "Way", outside);
            }
            else if (path == base / "Up")
            {
                fs::rename(base / "Up", base / "UpMoved", e);
                up_renamed = !e;
                if (up_renamed)
                    MakeJunction(base / "Up", outside);
            }
        };
        Check(!vec::GrantVectorRead(base / "Swapped" / "inner", base, racing, log, error) && Contains(error, "junction"),
              "a junction in its place: " + error);
        Check(!vec::GrantVectorRead(base / "Way" / "inner", base, racing, log, error) && Contains(error, "junction"),
              "a junction on the way: " + error);
        // A folder above one this holds open: Windows refuses to rename it (as it does here), and the grant lands on
        // the real folders; were it renamed, the junction in its place would be refused.
        error.clear();
        const bool up_granted = vec::GrantVectorRead(base / "Up" / "inner", base, racing, log, error);
        Check(up_renamed ? !up_granted && Contains(error, "junction") : up_granted,
              "a folder above it replaced: renamed=" + std::to_string(up_renamed) + " " + error);
        Check(up_renamed || Contains(Sddl(base / "Up"), "(A;;0x1000a0;;;" + kHsmVectorSmokeSid + ")"),
              "the real folder above it: " + Sddl(base / "Up"));
        Check(Sddl(outside / "inner") == outside_before && Sddl(outside) == outside_root_before,
              "what a junction put in names is not changed: " + Sddl(outside / "inner"));
        std::error_code ec;
        fs::remove(base / "Linked", ec);
        fs::remove(base / "Swapped" / "inner", ec);
        fs::remove(base / "Way", ec);
        fs::remove(base / "Up", ec);
        fs::remove_all(base, ec);
        fs::remove_all(outside, ec);
    }

    // The policy file replaced: the new text, its security, no temp file left; a hard link or a folder in its
    // place refused.
    void PolicyFileIsReplacedWithItsSecurity()
    {
        AsThisUser as;
        const fs::path base = ScratchDir("policy-replace");
        const fs::path path = base / "HSM" / "logs-policy.json";
        fs::create_directories(path.parent_path());
        std::string error;
        Check(vec::ReplacePolicyFile(path, "{\"readRoots\": []}\n", as.how, error), "a missing file is created: " + error);
        WriteFile(path, "{}"); // an administrator's edit, with whatever ACL the write gave it
        Check(_wsystem((L"icacls \"" + path.wstring() + L"\" /grant *S-1-5-32-545:M >nul").c_str()) == 0, "setup: Users may write it");
        Check(vec::ReplacePolicyFile(path, "{\"sinkHosts\": []}\n", as.how, error), "replaced: " + error);
        Check(ReadFile(path) == "{\"sinkHosts\": []}\n", "the new text: " + ReadFile(path));
        const std::string expected = Normalize(vec::PolicyFileSddl(as.who));
        Check(Sddl(path) == expected, "its security: " + Sddl(path) + " expected " + expected);
        Check(!fs::exists(base / "HSM" / "logs-policy.json.allow.tmp"), "no temp file left");

        const fs::path link = base / "HSM" / "other-name.json";
        Check(CreateHardLinkW(link.c_str(), path.c_str(), nullptr) != 0, "setup: a second name");
        Check(!vec::ReplacePolicyFile(path, "{}", as.how, error) && Contains(error, "hard link"), "a hard link is refused: " + error);
        fs::remove(link);
        const fs::path folder = base / "HSM" / "folder.json";
        fs::create_directories(folder);
        Check(!vec::ReplacePolicyFile(folder, "{}", as.how, error) && Contains(error, "folder"), "a folder is refused: " + error);
        std::error_code ec;
        fs::remove_all(base, ec);
    }

    // --- The hsm_logs_host_t callbacks ------------------------------------------------------------

    class FakeScm final : public vec::ServiceManager
    {
    public:
        bool exists = true;
        std::uint32_t state = vec::service_state::kStopped;
        vec::StartType start_type = vec::StartType::Manual;
        int pending_queries = 0;   // after a start, queries that still report START_PENDING
        bool dies_on_start = false; // started, then stopped again
        std::string fail_on;
        std::vector<std::string> calls;

        bool Query(const std::wstring&, vec::ServiceState& out, std::string& error) override
        {
            calls.push_back("query");
            if (fail_on == "query")
                return Fail(error);
            out = {};
            out.exists = exists;
            if (state == vec::service_state::kStartPending && pending_queries-- <= 0)
                state = dies_on_start ? vec::service_state::kStopped : vec::service_state::kRunning;
            out.current_state = exists ? state : 0;
            out.running = exists && state != vec::service_state::kStopped;
            out.start_type = start_type;
            return true;
        }
        bool Create(const vec::ServiceSpec&, std::string&) override { return true; }
        bool Reconfigure(const vec::ServiceSpec&, std::string&) override { return true; }
        bool SetStartType(const std::wstring&, vec::StartType type, std::string& error) override
        {
            calls.push_back(type == vec::StartType::Automatic ? "start-type=automatic" : "start-type=manual");
            if (fail_on == "start-type")
                return Fail(error);
            start_type = type;
            return true;
        }
        bool ClearFailureActions(const std::wstring&, std::string&) override { return true; }
        bool Stop(const std::wstring&, std::chrono::milliseconds, std::string& error) override
        {
            calls.push_back("stop");
            if (fail_on == "stop")
                return Fail(error);
            state = vec::service_state::kStopped;
            return true;
        }
        bool Start(const std::wstring&, std::string& error) override
        {
            calls.push_back("start");
            if (fail_on == "start")
                return Fail(error);
            state = vec::service_state::kStartPending;
            return true;
        }
        bool Delete(const std::wstring&, std::string&) override { return true; }
        bool SaveSuspension(const std::wstring&, const vec::Suspension&, std::string&) override { return true; }
        bool LoadSuspension(const std::wstring&, std::optional<vec::Suspension>&, std::string&) override { return true; }
        bool ClearSuspension(const std::wstring&, std::string&) override { return true; }

    private:
        bool Fail(std::string& error)
        {
            error = fail_on + " failed: access is denied (5)";
            return false;
        }
    };

    std::string Joined(const std::vector<std::string>& calls)
    {
        std::string out;
        for (const auto& c : calls)
            out += (out.empty() ? "" : ",") + c;
        return out;
    }

    struct HostRig
    {
        FakeScm scm;
        std::chrono::steady_clock::time_point clock{};
        vec::LogsHostContext context{ scm };
        hsm_logs_host_t host{};
        char error[HSM_LOGS_ERROR_SIZE]{};

        HostRig()
        {
            context.now = [this] { return clock; };
            context.sleep = [this](std::chrono::milliseconds d) { clock += d; };
            host = vec::MakeLogsHost(context);
        }
        std::string Error() const { return error; }
    };

    void LogsHostQueriesTheService()
    {
        HostRig rig;
        Check(rig.host.context == &rig.context, "the context is the agent's");
        hsm_logs_service_state_t state{};
        rig.scm.start_type = vec::StartType::Disabled;
        rig.scm.state = vec::service_state::kStopPending;
        Check(rig.host.query_state(rig.host.context, &state, rig.error, sizeof(rig.error)) == 0, "query: " + rig.Error());
        Check(state.exists == 1 && state.running == 1 && state.start_type == HSM_LOGS_START_DISABLED,
              "registered, a pending state counts as running, disabled");
        rig.scm.exists = false;
        Check(rig.host.query_state(rig.host.context, &state, rig.error, sizeof(rig.error)) == 0 && state.exists == 0 &&
                  state.running == 0,
              "a missing service is an answer, not a failure");
        rig.scm.fail_on = "query";
        Check(rig.host.query_state(rig.host.context, &state, rig.error, sizeof(rig.error)) != 0 &&
                  rig.Error() == "query failed: access is denied (5)",
              "a failure with its reason: " + rig.Error());
        Check(rig.host.query_state(rig.host.context, nullptr, rig.error, sizeof(rig.error)) != 0, "no state pointer");
    }

    void LogsHostStartsAndWaitsUntilItRuns()
    {
        HostRig rig;
        rig.scm.pending_queries = 3;
        Check(rig.host.start(rig.host.context, rig.error, sizeof(rig.error)) == 0, "start: " + rig.Error());
        Check(rig.scm.state == vec::service_state::kRunning, "running when it returns");
        Check(Joined(rig.scm.calls) == "query,start,query,query,query,query", "waited out START_PENDING: " + Joined(rig.scm.calls));

        HostRig dies;
        dies.scm.dies_on_start = true;
        Check(dies.host.start(dies.host.context, dies.error, sizeof(dies.error)) != 0 && Contains(dies.Error(), "stopped again"),
              "a Vector that exits at once is a failed start: " + dies.Error());

        HostRig slow;
        slow.scm.pending_queries = 1000000;
        slow.context.start_timeout = std::chrono::seconds(5);
        Check(slow.host.start(slow.host.context, slow.error, sizeof(slow.error)) != 0 && Contains(slow.Error(), "within 5 s"),
              "a start that never completes times out: " + slow.Error());

        HostRig disabled;
        disabled.scm.start_type = vec::StartType::Disabled;
        Check(disabled.host.start(disabled.host.context, disabled.error, sizeof(disabled.error)) != 0 &&
                  Contains(disabled.Error(), "disabled") && Joined(disabled.scm.calls) == "query",
              "a disabled service is not started: " + disabled.Error());

        HostRig refused;
        refused.scm.fail_on = "start";
        Check(refused.host.start(refused.host.context, refused.error, sizeof(refused.error)) != 0 &&
                  refused.Error() == "start failed: access is denied (5)",
              "the SCM's refusal: " + refused.Error());
    }

    void LogsHostStopsRestartsAndSetsTheStartType()
    {
        HostRig rig;
        rig.scm.state = vec::service_state::kRunning;
        Check(rig.host.stop(rig.host.context, rig.error, sizeof(rig.error)) == 0 && rig.scm.state == vec::service_state::kStopped,
              "stop: " + rig.Error());
        rig.scm.state = vec::service_state::kRunning;
        rig.scm.calls.clear();
        Check(rig.host.restart(rig.host.context, rig.error, sizeof(rig.error)) == 0, "restart: " + rig.Error());
        Check(Joined(rig.scm.calls) == "stop,query,start,query", "stop, then start and wait: " + Joined(rig.scm.calls));
        rig.scm.fail_on = "stop";
        rig.scm.calls.clear();
        Check(rig.host.restart(rig.host.context, rig.error, sizeof(rig.error)) != 0 && Joined(rig.scm.calls) == "stop",
              "a failed stop starts nothing: " + Joined(rig.scm.calls));
        rig.scm.fail_on.clear();

        Check(rig.host.set_start_type(rig.host.context, HSM_LOGS_START_AUTOMATIC, rig.error, sizeof(rig.error)) == 0 &&
                  rig.scm.start_type == vec::StartType::Automatic,
              "automatic");
        Check(rig.host.set_start_type(rig.host.context, HSM_LOGS_START_MANUAL, rig.error, sizeof(rig.error)) == 0 &&
                  rig.scm.start_type == vec::StartType::Manual,
              "manual");
        rig.scm.calls.clear();
        Check(rig.host.set_start_type(rig.host.context, HSM_LOGS_START_DISABLED, rig.error, sizeof(rig.error)) != 0 &&
                  rig.scm.calls.empty() && rig.scm.start_type == vec::StartType::Manual,
              "the agent never disables Vector: " + rig.Error());
        Check(rig.host.set_start_type(rig.host.context, 7, rig.error, sizeof(rig.error)) != 0, "an unknown start type");
    }

    // The reason is cut to the buffer and always terminated; a throwing SCM is a failure, not a crash.
    void LogsHostNeverOverrunsOrThrows()
    {
        class Throwing final : public vec::ServiceManager
        {
        public:
            bool Query(const std::wstring&, vec::ServiceState&, std::string&) override { throw std::runtime_error("boom"); }
            bool Create(const vec::ServiceSpec&, std::string&) override { return true; }
            bool Reconfigure(const vec::ServiceSpec&, std::string&) override { return true; }
            bool SetStartType(const std::wstring&, vec::StartType, std::string&) override { throw 42; }
            bool ClearFailureActions(const std::wstring&, std::string&) override { return true; }
            bool Stop(const std::wstring&, std::chrono::milliseconds, std::string& error) override
            {
                error.assign(2000, 'x');
                return false;
            }
            bool Start(const std::wstring&, std::string&) override { return true; }
            bool Delete(const std::wstring&, std::string&) override { return true; }
            bool SaveSuspension(const std::wstring&, const vec::Suspension&, std::string&) override { return true; }
            bool LoadSuspension(const std::wstring&, std::optional<vec::Suspension>&, std::string&) override { return true; }
            bool ClearSuspension(const std::wstring&, std::string&) override { return true; }
        } scm;
        vec::LogsHostContext context{ scm };
        const hsm_logs_host_t host = vec::MakeLogsHost(context);
        char buffer[16];
        std::memset(buffer, '#', sizeof(buffer));
        Check(host.stop(host.context, buffer, 8) != 0 && std::string(buffer) == "xxxxxxx" && buffer[8] == '#',
              "cut to 7 characters and a NUL, nothing written past it");
        hsm_logs_service_state_t state{};
        char error[HSM_LOGS_ERROR_SIZE]{};
        Check(host.query_state(host.context, &state, error, sizeof(error)) != 0 && Contains(error, "boom"), "an exception: " + std::string(error));
        Check(host.set_start_type(host.context, HSM_LOGS_START_MANUAL, error, sizeof(error)) != 0 &&
                  std::string(error) == "unexpected error",
              "anything thrown");
        Check(host.stop(host.context, nullptr, 0) != 0, "no buffer at all");
    }

    const std::map<std::string, std::function<void()>>& Tests()
    {
        static const std::map<std::string, std::function<void()>> tests = {
            { "vector_acl_sddl_is_exactly_the_documented_aces", SddlIsExactlyTheDocumentedAces },
            { "vector_acl_zone_of_names_the_folders", ZoneOfNamesTheFolders },
            { "vector_acl_service_sid_is_the_virtual_accounts", ServiceSidIsTheVirtualAccounts },
            { "vector_acl_policy_example_is_the_windows_defaults", PolicyExampleIsTheWindowsDefaults },
            { "vector_acl_logs_root_lets_accounts_create_only_their_own_folders", LogsRootLetsAccountsCreateOnlyTheirOwnFolders },
            { "vector_zones_get_their_own_grants", ZonesGetTheirOwnGrants },
            { "vector_logs_root_is_secured_and_released", LogsRootIsSecuredAndReleased },
            { "vector_policy_file_is_written_once_with_its_security", PolicyFileIsWrittenOnceWithItsSecurity },
            { "vector_policy_prepare_needs_elevation", PrepareNeedsElevation },
            { "vector_read_root_grant_is_added_to_the_folders_dacls", ReadRootGrantIsAddedToTheFoldersDacls },
            { "vector_policy_file_is_replaced_with_its_security", PolicyFileIsReplacedWithItsSecurity },
            { "vector_logs_host_queries_the_service", LogsHostQueriesTheService },
            { "vector_logs_host_starts_and_waits_until_it_runs", LogsHostStartsAndWaitsUntilItRuns },
            { "vector_logs_host_stops_restarts_and_sets_the_start_type", LogsHostStopsRestartsAndSetsTheStartType },
            { "vector_logs_host_never_overruns_or_throws", LogsHostNeverOverrunsOrThrows },
        };
        return tests;
    }
} // namespace

int main(int argc, char** argv)
{
    if (argc < 2)
    {
        std::cerr << "usage: hsm_agent_vector_acl_tests <test_name>\n";
        for (const auto& test : Tests())
            std::cerr << "  " << test.first << '\n';
        return 2;
    }
    const auto it = Tests().find(argv[1]);
    if (it == Tests().end())
    {
        std::cerr << "unknown test: " << argv[1] << '\n';
        return 2;
    }
    it->second();
    if (g_failures != 0)
    {
        std::cerr << argv[1] << ": " << g_failures << " check(s) failed\n";
        return 1;
    }
    if (g_skipped)
    {
        std::cout << argv[1] << ": skipped\n";
        return 77;
    }
    std::cout << argv[1] << ": ok\n";
    return 0;
}
