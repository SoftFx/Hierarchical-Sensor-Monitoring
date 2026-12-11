// The security descriptors under %ProgramData%\HSM (product logs, #2040, part W2 step 4): see
// vector_acl.hpp.

#include "agent/vector_acl.hpp"

#include <nlohmann/json.hpp>

#include <cwctype>
#include <filesystem>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <sddl.h>
#include <winternl.h>

namespace hsm::agent::vector
{
    namespace
    {
        std::string Hex(std::uint32_t mask)
        {
            static const char digits[] = "0123456789abcdef";
            std::string out;
            for (int shift = 28; shift >= 0; shift -= 4)
            {
                const unsigned digit = (mask >> shift) & 0xFu;
                if (!out.empty() || digit != 0 || shift == 0)
                    out.push_back(digits[digit]);
            }
            return "0x" + out;
        }

        std::string Ace(const char* type, const char* flags, const std::string& rights, const std::string& sid)
        {
            return std::string("(") + type + ";" + flags + ";" + rights + ";;;" + sid + ")";
        }

        std::string Full(const AclPrincipals& who, const char* flags)
        {
            std::string out;
            for (const auto& sid : who.full)
                out += Ace("A", flags, "FA", sid);
            return out;
        }

        bool EqualsIgnoreCase(const std::wstring& a, const wchar_t* b)
        {
            const std::wstring other(b);
            if (a.size() != other.size())
                return false;
            for (std::size_t i = 0; i < a.size(); ++i)
                if (std::towlower(a[i]) != std::towlower(other[i]))
                    return false;
            return true;
        }

        // Vector's rights in a zone (none in a private one).
        const char* VectorRights(StateZone zone)
        {
            switch (zone)
            {
            case StateZone::Read: return "0x1200a9";
            case StateZone::Write: return "0x1301bf";
            case StateZone::Private:
            default: return nullptr;
            }
        }
    } // namespace

    StateZone ZoneOf(const std::wstring& name)
    {
        if (EqualsIgnoreCase(name, L"config") || EqualsIgnoreCase(name, L"local") || EqualsIgnoreCase(name, L"incoming") ||
            EqualsIgnoreCase(name, L"shared"))
            return StateZone::Read;
        if (EqualsIgnoreCase(name, L"data") || EqualsIgnoreCase(name, L"metrics"))
            return StateZone::Write;
        return StateZone::Private;
    }

    const std::vector<std::wstring>& StateFolders()
    {
        static const std::vector<std::wstring> folders{ L"config",  L"local",   L"incoming", L"shared",
                                                        L"data",    L"metrics", L"staging",  L"handover" };
        return folders;
    }

    std::string StateRootSddl(const AclPrincipals& who)
    {
        return "O:" + who.owner + "D:PAI" + Full(who, "OICI");
    }

    std::string StateDirSddl(const AclPrincipals& who)
    {
        std::string out = StateRootSddl(who);
        if (!who.vector.empty())
            out += Ace("A", "", Hex(rights::kReadExecute), who.vector);
        return out;
    }

    std::string ZoneFolderSddl(StateZone zone, const AclPrincipals& who)
    {
        const char* vector_rights = VectorRights(zone);
        if (vector_rights == nullptr || who.vector.empty())
            return ZoneEntrySddl(StateZone::Private, who, /*is_dir=*/true);
        return "O:" + who.owner + "D:PAI" + Full(who, "OICI") + Ace("A", "OICI", vector_rights, who.vector);
    }

    std::string ZoneEntrySddl(StateZone zone, const AclPrincipals& who, bool is_dir)
    {
        const char* flags = is_dir ? "OICIID" : "ID";
        std::string out = "O:" + who.owner + "D:AI" + Full(who, flags);
        const char* vector_rights = VectorRights(zone);
        if (vector_rights != nullptr && !who.vector.empty())
            out += Ace("A", flags, vector_rights, who.vector);
        return out;
    }

    std::string LogsRootSddl(const AclPrincipals& who)
    {
        std::string out = "O:" + who.owner + "D:PAI";
        if (!who.vector.empty())
            out += Ace("D", "", Hex(rights::kAddSubdirectory), who.vector);
        out += Full(who, "OICI");
        out += Ace("A", "", Hex(rights::kReadExecute | rights::kAddSubdirectory), who.users);
        out += Ace("A", "OICIIO", "FA", "CO");
        if (!who.vector.empty())
            out += Ace("A", "OICI", Hex(rights::kReadExecute), who.vector);
        return out;
    }

    std::string PolicyFileSddl(const AclPrincipals& who)
    {
        return "O:" + who.owner + "D:PAI" + Full(who, "") + Ace("A", "", "FR", who.users);
    }

    std::string ReadRootAce(const std::string& vector) { return Ace("A", "OICI", Hex(rights::kReadExecute), vector); }

    std::string ReadRootParentAce(const std::string& vector) { return Ace("A", "", Hex(rights::kPassThrough), vector); }

    std::string ServiceSidString(const std::wstring& service_name)
    {
        // RtlCreateServiceSid (ntifs.h) is what the SCM derives the virtual account's SID with.
        using Fn = LONG(NTAPI*)(PUNICODE_STRING, PSID, PULONG);
        static const Fn create = reinterpret_cast<Fn>(
            reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlCreateServiceSid")));
        if (create == nullptr || service_name.empty() || service_name.size() > 256)
            return {};
        std::wstring name = service_name;
        UNICODE_STRING text{};
        text.Buffer = name.data();
        text.Length = static_cast<USHORT>(name.size() * sizeof(wchar_t));
        text.MaximumLength = text.Length;
        BYTE sid[SECURITY_MAX_SID_SIZE]{};
        ULONG size = sizeof(sid);
        if (create(&text, sid, &size) < 0)
            return {};
        LPWSTR string_sid = nullptr;
        if (!ConvertSidToStringSidW(sid, &string_sid))
            return {};
        const std::string out = std::filesystem::path(string_sid).u8string();
        LocalFree(string_sid);
        return out;
    }

    std::string WindowsPolicyExample(const std::wstring& program_data)
    {
        const std::string root = (std::filesystem::path(program_data) / L"HSM" / L"logs").u8string();
        nlohmann::ordered_json policy;
        policy["sinkHosts"] = nlohmann::json::array();
        policy["readRoots"] = nlohmann::json::array({ root });
        policy["deletionRoots"] = nlohmann::json::array({ root });
        policy["minRetentionSecs"] = 3600;
        policy["deleteUndelivered"] = true;
        policy["eventLogChannels"] = nlohmann::json::array();
        return policy.dump(2) + "\n";
    }
} // namespace hsm::agent::vector
