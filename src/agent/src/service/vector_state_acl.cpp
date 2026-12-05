// The protected state directory of the agent's Vector (#2040): see vector_state_acl.hpp.

#include "agent/vector_state_acl.hpp"

#include <vector>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <sddl.h>

namespace hsm::agent::vector
{
    namespace fs = std::filesystem;

    namespace
    {
        std::string Utf8(const fs::path& path) { return path.u8string(); }

        std::string Failed(const fs::path& path, const char* step, DWORD code)
        {
            return "cannot secure " + Utf8(path) + ": " + step + " failed (error " + std::to_string(code) + ")";
        }

        struct FileHandle
        {
            HANDLE h = INVALID_HANDLE_VALUE;
            FileHandle() = default;
            FileHandle(const FileHandle&) = delete;
            FileHandle& operator=(const FileHandle&) = delete;
            ~FileHandle()
            {
                if (h != INVALID_HANDLE_VALUE)
                    CloseHandle(h);
            }
        };

        struct WellKnownSids
        {
            BYTE system[SECURITY_MAX_SID_SIZE]{};
            BYTE admins[SECURITY_MAX_SID_SIZE]{};

            bool Init(std::string& error)
            {
                DWORD system_size = sizeof(system);
                DWORD admins_size = sizeof(admins);
                // Well-known SIDs, never names: "BUILTIN\Administrators" is localized.
                if (!CreateWellKnownSid(WinLocalSystemSid, nullptr, system, &system_size) ||
                    !CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, admins, &admins_size))
                {
                    error = "CreateWellKnownSid failed (error " + std::to_string(GetLastError()) + ")";
                    return false;
                }
                return true;
            }
        };

        // An absolute security descriptor: owner Administrators, a DACL of SYSTEM + Administrators full
        // control with `ace_flags`, protected or not. (SetKernelObjectSecurity keeps SE_DACL_PROTECTED;
        // it drops SE_DACL_AUTO_INHERITED, which is why that bit is not set: the ACEs keep INHERITED_ACE.)
        struct Descriptor
        {
            SECURITY_DESCRIPTOR sd{};
            std::vector<BYTE> acl;

            bool Build(WellKnownSids& sids, BYTE ace_flags, SECURITY_DESCRIPTOR_CONTROL control, std::string& error)
            {
                const DWORD ace_size = static_cast<DWORD>(sizeof(ACCESS_ALLOWED_ACE) - sizeof(DWORD));
                const DWORD size = static_cast<DWORD>(sizeof(ACL)) + 2 * ace_size + GetLengthSid(sids.system) +
                                   GetLengthSid(sids.admins);
                acl.assign(size, 0);
                auto* dacl = reinterpret_cast<PACL>(acl.data());
                if (!InitializeAcl(dacl, size, ACL_REVISION) ||
                    !AddAccessAllowedAceEx(dacl, ACL_REVISION, ace_flags, FILE_ALL_ACCESS, sids.system) ||
                    !AddAccessAllowedAceEx(dacl, ACL_REVISION, ace_flags, FILE_ALL_ACCESS, sids.admins) ||
                    !InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION) ||
                    !SetSecurityDescriptorOwner(&sd, sids.admins, FALSE) ||
                    !SetSecurityDescriptorDacl(&sd, TRUE, dacl, FALSE) ||
                    !SetSecurityDescriptorControl(&sd, SE_DACL_PROTECTED, control))
                {
                    error = "building a security descriptor failed (error " + std::to_string(GetLastError()) + ")";
                    return false;
                }
                return true;
            }
        };

        struct Context
        {
            const StateHardening& how;
            WellKnownSids sids;
            Descriptor top;        // HSM and HSM\vector: protected, inheritable
            Descriptor child_dir;  // a folder inside vector: inherited, inheritable further
            Descriptor child_file; // a file inside vector: inherited

            explicit Context(const StateHardening& h) : how(h) {}

            bool Init(std::string& error)
            {
                constexpr BYTE kInheritable = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE;
                return sids.Init(error) &&
                       top.Build(sids, kInheritable, SE_DACL_PROTECTED, error) &&
                       child_dir.Build(sids, kInheritable | INHERITED_ACE, 0, error) &&
                       child_file.Build(sids, INHERITED_ACE, 0, error);
            }

            bool Trusted(const fs::path& path, PSID owner) const
            {
                if (how.trusted_owner)
                    return how.trusted_owner(path, owner);
                return EqualSid(owner, const_cast<BYTE*>(sids.system)) ||
                       EqualSid(owner, const_cast<BYTE*>(sids.admins));
            }
        };

        // The entry itself, never what a reparse point names. READ_CONTROL and WRITE_DAC/WRITE_OWNER are
        // not data access: a file Vector holds open is opened all the same.
        bool OpenEntry(const fs::path& path, bool apply, FileHandle& out, DWORD& code)
        {
            const DWORD access = READ_CONTROL | FILE_READ_ATTRIBUTES | (apply ? (WRITE_DAC | WRITE_OWNER) : 0);
            out.h = CreateFileW(path.c_str(), access, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                                OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            code = out.h == INVALID_HANDLE_VALUE ? GetLastError() : ERROR_SUCCESS;
            return out.h != INVALID_HANDLE_VALUE;
        }

        std::string SidText(PSID sid)
        {
            LPWSTR text = nullptr;
            if (!ConvertSidToStringSidW(sid, &text))
                return "an unknown account";
            const std::string out = Utf8(fs::path(text));
            LocalFree(text);
            return out;
        }

        // Refuse a reparse point and an untrusted owner; `is_dir` reports what the entry is.
        bool CheckEntry(Context& ctx, const fs::path& path, HANDLE handle, bool& is_dir, std::string& error)
        {
            BY_HANDLE_FILE_INFORMATION info{};
            if (!GetFileInformationByHandle(handle, &info))
            {
                error = Failed(path, "GetFileInformationByHandle", GetLastError());
                return false;
            }
            if ((info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                error = "refusing " + Utf8(path) +
                        ": it is a junction, symbolic link or mount point; remove it and install again";
                return false;
            }
            is_dir = (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;

            DWORD needed = 0;
            GetKernelObjectSecurity(handle, OWNER_SECURITY_INFORMATION, nullptr, 0, &needed);
            std::vector<BYTE> buffer(needed > 0 ? needed : sizeof(SECURITY_DESCRIPTOR));
            PSID owner = nullptr;
            BOOL defaulted = FALSE;
            if (!GetKernelObjectSecurity(handle, OWNER_SECURITY_INFORMATION, buffer.data(),
                    static_cast<DWORD>(buffer.size()), &needed) ||
                !GetSecurityDescriptorOwner(buffer.data(), &owner, &defaulted) || owner == nullptr)
            {
                error = Failed(path, "reading the owner", GetLastError());
                return false;
            }
            if (!ctx.Trusted(path, owner))
            {
                error = "refusing " + Utf8(path) + ": it is owned by " + SidText(owner) +
                        ", not by SYSTEM or Administrators, so something other than the agent or an administrator "
                        "created it; inspect it, delete it and install again";
                return false;
            }
            return true;
        }

        bool Apply(const fs::path& path, HANDLE handle, Descriptor& descriptor, std::string& error)
        {
            // SetKernelObjectSecurity sets exactly this descriptor on this handle; unlike
            // Set(Named)SecurityInfo it walks no children.
            if (!SetKernelObjectSecurity(handle, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, &descriptor.sd))
            {
                error = Failed(path, "SetKernelObjectSecurity", GetLastError());
                return false;
            }
            return true;
        }

        // HSM or HSM\vector: created with its final security when missing, else checked and secured.
        bool SecureTopDirectory(Context& ctx, const fs::path& path, std::string& error)
        {
            FileHandle handle;
            DWORD code = ERROR_SUCCESS;
            if (!OpenEntry(path, ctx.how.apply, handle, code))
            {
                if (code != ERROR_FILE_NOT_FOUND && code != ERROR_PATH_NOT_FOUND)
                {
                    error = Failed(path, "opening", code);
                    return false;
                }
                SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), &ctx.top.sd, FALSE };
                if (!CreateDirectoryW(path.c_str(), ctx.how.apply ? &attributes : nullptr) &&
                    GetLastError() != ERROR_ALREADY_EXISTS)
                {
                    error = Failed(path, "CreateDirectoryW", GetLastError());
                    return false;
                }
                if (!OpenEntry(path, ctx.how.apply, handle, code))
                {
                    error = Failed(path, "opening", code);
                    return false;
                }
            }
            bool is_dir = false;
            if (!CheckEntry(ctx, path, handle.h, is_dir, error))
                return false;
            if (!is_dir)
            {
                error = "refusing " + Utf8(path) + ": it is a file, not a folder";
                return false;
            }
            return !ctx.how.apply || Apply(path, handle.h, ctx.top, error);
        }

        // Every entry inside `dir`, depth first. A folder is secured before it is listed, so nothing
        // can be added to it unseen.
        bool SecureChildren(Context& ctx, const fs::path& dir, std::string& error)
        {
            std::vector<std::wstring> names;
            WIN32_FIND_DATAW found{};
            const HANDLE find = FindFirstFileExW((dir / L"*").c_str(), FindExInfoBasic, &found, FindExSearchNameMatch,
                                                 nullptr, FIND_FIRST_EX_LARGE_FETCH);
            if (find == INVALID_HANDLE_VALUE)
            {
                const DWORD code = GetLastError();
                if (code == ERROR_FILE_NOT_FOUND)
                    return true;
                error = Failed(dir, "listing", code);
                return false;
            }
            do
            {
                const std::wstring name = found.cFileName;
                if (name != L"." && name != L"..")
                    names.push_back(name);
            } while (FindNextFileW(find, &found));
            const DWORD end = GetLastError();
            FindClose(find);
            if (end != ERROR_NO_MORE_FILES)
            {
                error = Failed(dir, "listing", end);
                return false;
            }

            for (const auto& name : names)
            {
                const fs::path path = dir / name;
                FileHandle handle;
                DWORD code = ERROR_SUCCESS;
                if (!OpenEntry(path, ctx.how.apply, handle, code))
                {
                    error = Failed(path, "opening", code);
                    return false;
                }
                bool is_dir = false;
                if (!CheckEntry(ctx, path, handle.h, is_dir, error))
                    return false;
                if (ctx.how.apply && !Apply(path, handle.h, is_dir ? ctx.child_dir : ctx.child_file, error))
                    return false;
                if (is_dir && !SecureChildren(ctx, path, error))
                    return false;
            }
            return true;
        }
    } // namespace

    bool HardenVectorState(const fs::path& state_dir, std::string& error)
    {
        return HardenVectorState(state_dir, StateHardening{}, error);
    }

    bool HardenVectorState(const fs::path& state_dir, const StateHardening& how, std::string& error)
    {
        Context ctx(how);
        if (!ctx.Init(error))
            return false;
        const fs::path root = state_dir.parent_path();
        if (root.empty() || root == root.root_path())
        {
            error = "refusing " + Utf8(state_dir) + ": the Vector state directory must be inside a folder of its own";
            return false;
        }
        return SecureTopDirectory(ctx, root, error) && SecureTopDirectory(ctx, state_dir, error) &&
               SecureChildren(ctx, state_dir, error);
    }
} // namespace hsm::agent::vector
