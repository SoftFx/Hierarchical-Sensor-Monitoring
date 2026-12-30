#include "agent/dir_acl.hpp"

#include "agent/vector_acl.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <aclapi.h>
#include <sddl.h>

namespace hsm::agent
{
    namespace
    {
        std::string Narrow(const std::wstring& wide)
        {
            if (wide.empty())
                return {};
            const int needed = WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), static_cast<int>(wide.size()), nullptr, 0, nullptr, nullptr);
            if (needed <= 0)
                return {};
            std::string utf8(static_cast<std::size_t>(needed), '\0');
            WideCharToMultiByte(CP_UTF8, 0, wide.c_str(), static_cast<int>(wide.size()), utf8.data(), needed, nullptr, nullptr);
            return utf8;
        }

        std::string Failure(const std::wstring& path, const char* step, DWORD code)
        {
            return "cannot restrict access to '" + Narrow(path) + "': " + step + " failed (Win32 error " + std::to_string(code) + ")";
        }

        // Full control for `sid`, inherited by sub-folders and files — icacls shows it as (OI)(CI)(F).
        void FullControl(EXPLICIT_ACCESS_W& entry, PSID sid)
        {
            entry.grfAccessPermissions = FILE_ALL_ACCESS;
            entry.grfAccessMode = SET_ACCESS;
            entry.grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT;
            entry.Trustee.TrusteeForm = TRUSTEE_IS_SID;
            entry.Trustee.TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP;
            entry.Trustee.ptstrName = static_cast<LPWSTR>(sid);
        }
    } // namespace

    bool ApplyAgentDirectoryDacl(const std::wstring& path, std::string& error, VectorAccess vector_access)
    {
        // Refuse a junction / symlink: before #1279 Users could create entries under the data dir (and
        // anyone can create folders in %ProgramData%), so a non-admin could have pre-created the data
        // dir or logs\ as a link to a directory of their choosing. This code runs as SYSTEM, so never
        // retarget an owner + DACL through such a link — leave it alone and report it.
        // GetFileAttributesW describes the link itself, not its target.
        const DWORD attributes = GetFileAttributesW(path.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            error = "refusing to change the security of '" + Narrow(path) + "': it is a reparse point (junction/symlink); remove it and reinstall";
            return false;
        }

        // Well-known SIDs, never names: "BUILTIN\Administrators" is localized on non-English Windows.
        BYTE system_sid[SECURITY_MAX_SID_SIZE];
        BYTE admins_sid[SECURITY_MAX_SID_SIZE];
        DWORD system_size = sizeof(system_sid);
        DWORD admins_size = sizeof(admins_sid);
        if (!CreateWellKnownSid(WinLocalSystemSid, nullptr, system_sid, &system_size))
        {
            error = Failure(path, "CreateWellKnownSid(SYSTEM)", GetLastError());
            return false;
        }
        if (!CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admins_sid, &admins_size))
        {
            error = Failure(path, "CreateWellKnownSid(Administrators)", GetLastError());
            return false;
        }

        EXPLICIT_ACCESS_W entries[3] = {};
        ULONG count = 2;
        FullControl(entries[0], system_sid);
        FullControl(entries[1], admins_sid);

        // A SID that cannot be made costs Vector its read, never the folder its protection.
        PSID vector_sid = nullptr;
        if (vector_access != VectorAccess::None)
        {
            const std::string text = vector::ServiceSidString(L"HsmVector");
            if (!text.empty() && ConvertStringSidToSidA(text.c_str(), &vector_sid))
            {
                const bool read = vector_access == VectorAccess::Read;
                EXPLICIT_ACCESS_W& entry = entries[count++];
                FullControl(entry, vector_sid);
                entry.grfAccessPermissions = read ? vector::rights::kReadExecute : vector::rights::kPassThrough;
                entry.grfInheritance = read ? SUB_CONTAINERS_AND_OBJECTS_INHERIT : NO_INHERITANCE;
                entry.Trustee.TrusteeType = TRUSTEE_IS_UNKNOWN;
            }
        }

        // No old ACL to merge: the new DACL holds exactly these ACEs.
        PACL dacl = nullptr;
        const DWORD built = SetEntriesInAclW(count, entries, nullptr, &dacl);
        LocalFree(vector_sid);
        if (built != ERROR_SUCCESS)
        {
            error = Failure(path, "SetEntriesInAclW", built);
            return false;
        }

        // PROTECTED_DACL_SECURITY_INFORMATION sets SE_DACL_PROTECTED, so the ACEs %ProgramData% hands
        // down (BUILTIN\Users read, CREATOR OWNER, ...) are no longer inherited. The call also
        // re-propagates the new inheritable ACEs to existing children (config.json, logs\), which is
        // what repairs an install made before #1279.
        //
        // The owner is reset to BUILTIN\Administrators in the same call: an owner keeps an implicit
        // WRITE_DAC whatever the DACL says, so a directory pre-created by a non-admin (Users may create
        // folders in %ProgramData%) could otherwise be re-opened by that user. LocalSystem and an
        // elevated admin both hold Administrators as an owner-eligible group.
        constexpr SECURITY_INFORMATION kDacl = DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION;
        LPWSTR native_path = const_cast<LPWSTR>(path.c_str());
        const DWORD with_owner = SetNamedSecurityInfoW(native_path, SE_FILE_OBJECT, kDacl | OWNER_SECURITY_INFORMATION,
                                                       admins_sid, nullptr, dacl, nullptr);
        if (with_owner == ERROR_SUCCESS)
        {
            LocalFree(dacl);
            return true;
        }

        // Owner change refused (e.g. an unelevated console run: Administrators is deny-only in its
        // token, ERROR_INVALID_OWNER). Still restrict the DACL — that is what keeps the key from local
        // users — and report the owner failure.
        const DWORD dacl_only = SetNamedSecurityInfoW(native_path, SE_FILE_OBJECT, kDacl, nullptr, nullptr, dacl, nullptr);
        LocalFree(dacl);
        if (dacl_only != ERROR_SUCCESS)
        {
            error = Failure(path, "SetNamedSecurityInfoW", dacl_only);
            return false;
        }
        error = "restricted access to '" + Narrow(path) + "' to SYSTEM + Administrators, but could not make BUILTIN\\Administrators its owner: SetNamedSecurityInfoW failed (Win32 error " + std::to_string(with_owner) + ")";
        return false;
    }
} // namespace hsm::agent
