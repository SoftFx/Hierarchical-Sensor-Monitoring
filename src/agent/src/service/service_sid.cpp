// The SID of a service's virtual account: see vector_acl.hpp. Apart from the rest of it, so the agent's
// own folders (dir_acl.cpp) can name the account too.

#include "agent/vector_acl.hpp"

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
} // namespace hsm::agent::vector
