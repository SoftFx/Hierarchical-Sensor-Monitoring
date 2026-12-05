// The protected state directory of the agent's Vector (#2040): see vector_state_acl.hpp.

#include "agent/vector_state_acl.hpp"

#include <cstring>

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
            ~FileHandle() { Close(); }
            void Close()
            {
                if (h != INVALID_HANDLE_VALUE)
                    CloseHandle(h);
                h = INVALID_HANDLE_VALUE;
            }
        };

        struct Sid
        {
            BYTE bytes[SECURITY_MAX_SID_SIZE]{};
            bool Init(WELL_KNOWN_SID_TYPE type)
            {
                DWORD size = sizeof(bytes);
                return CreateWellKnownSid(type, nullptr, bytes, &size) != 0;
            }
            PSID Get() { return bytes; }
        };

        // An absolute security descriptor: the owner, a DACL of full control for every granted principal
        // with `ace_flags`, protected or not, marked auto-inherited. The mark matters: what is created in a
        // folder whose DACL is not marked gets the inheritable ACEs as explicit ones (no INHERITED_ACE),
        // as the elevated install showed on a fresh config folder. Apply sets it (see there).
        struct Descriptor
        {
            SECURITY_DESCRIPTOR sd{};
            std::vector<BYTE> acl;

            bool Build(PSID owner, const std::vector<PSID>& granted, BYTE ace_flags, SECURITY_DESCRIPTOR_CONTROL control,
                       std::string& error)
            {
                DWORD size = static_cast<DWORD>(sizeof(ACL));
                for (const PSID sid : granted)
                    size += static_cast<DWORD>(sizeof(ACCESS_ALLOWED_ACE) - sizeof(DWORD)) + GetLengthSid(sid);
                acl.assign(size, 0);
                auto* dacl = reinterpret_cast<PACL>(acl.data());
                bool ok = InitializeAcl(dacl, size, ACL_REVISION) != 0;
                for (const PSID sid : granted)
                    ok = ok && AddAccessAllowedAceEx(dacl, ACL_REVISION, ace_flags, FILE_ALL_ACCESS, sid) != 0;
                ok = ok && InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION) &&
                     SetSecurityDescriptorOwner(&sd, owner, FALSE) && SetSecurityDescriptorDacl(&sd, TRUE, dacl, FALSE) &&
                     SetSecurityDescriptorControl(&sd, SE_DACL_PROTECTED | SE_DACL_AUTO_INHERITED | SE_DACL_AUTO_INHERIT_REQ,
                                                  control | SE_DACL_AUTO_INHERITED);
                if (!ok)
                    error = "building a security descriptor failed (error " + std::to_string(GetLastError()) + ")";
                return ok;
            }
        };

        // What a DACL lets principals other than the granted ones do through a handle.
        enum class Exposure
        {
            None,
            // Add entries to a folder or write its attributes: rebuilt (the default %ProgramData% DACL
            // gives Users this on folders).
            AddOnly,
            // Delete, rename, change security, or write a file's content: refused.
            Change,
        };

        constexpr ACCESS_MASK kChangeRights = DELETE | FILE_DELETE_CHILD | WRITE_DAC | WRITE_OWNER | GENERIC_ALL |
                                              MAXIMUM_ALLOWED | ACCESS_SYSTEM_SECURITY;
        constexpr ACCESS_MASK kAddRights =
            FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_EA | FILE_WRITE_ATTRIBUTES | GENERIC_WRITE;

        struct Context
        {
            const StateHardening& how;
            Sid system;
            Sid admins;
            PSID owner = nullptr;
            std::vector<PSID> granted;
            Descriptor top;        // HSM and HSM\vector: protected, inheritable
            Descriptor child_dir;  // a folder inside vector: inherited, inheritable further
            Descriptor child_file; // a file inside vector: inherited

            explicit Context(const StateHardening& h) : how(h) {}

            bool Init(std::string& error)
            {
                // Well-known SIDs, never names: "BUILTIN\Administrators" is localized.
                if (!system.Init(WinLocalSystemSid) || !admins.Init(WinBuiltinAdministratorsSid))
                {
                    error = "CreateWellKnownSid failed (error " + std::to_string(GetLastError()) + ")";
                    return false;
                }
                owner = how.owner_sid != nullptr ? how.owner_sid : admins.Get();
                if (how.granted_sids.empty())
                    granted = { system.Get(), admins.Get() };
                else
                    granted.assign(how.granted_sids.begin(), how.granted_sids.end());
                constexpr BYTE kInheritable = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE;
                return top.Build(owner, granted, kInheritable, SE_DACL_PROTECTED, error) &&
                       child_dir.Build(owner, granted, kInheritable | INHERITED_ACE, 0, error) &&
                       child_file.Build(owner, granted, INHERITED_ACE, 0, error);
            }

            bool Granted(PSID sid) const
            {
                for (const PSID g : granted)
                    if (EqualSid(sid, g))
                        return true;
                return false;
            }

            bool Trusted(const fs::path& path, PSID owner_sid) const
            {
                return how.trusted_owner ? how.trusted_owner(path, owner_sid) : Granted(owner_sid);
            }
        };

        std::string SidText(PSID sid)
        {
            LPWSTR text = nullptr;
            if (!ConvertSidToStringSidW(sid, &text))
                return "an unknown account";
            const std::string out = Utf8(fs::path(text));
            LocalFree(text);
            return out;
        }

        // The entry itself, never what a reparse point names. READ_CONTROL and WRITE_DAC/WRITE_OWNER are
        // not data access: a file held open is opened all the same.
        HANDLE Open(const fs::path& path, DWORD access)
        {
            return CreateFileW(path.c_str(), access, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                               OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        }

        DWORD CheckAccess(bool apply) { return READ_CONTROL | FILE_READ_ATTRIBUTES | (apply ? (WRITE_DAC | WRITE_OWNER) : 0); }

        // The NTSTATUS behind the last failed call: STATUS_DELETE_PENDING (an entry being deleted) is
        // reported as ERROR_ACCESS_DENIED, like a real denial.
        LONG LastNtStatus()
        {
            using Fn = LONG(NTAPI*)();
            static const Fn fn = reinterpret_cast<Fn>(
                reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetLastNtStatus")));
            return fn != nullptr ? fn() : 0;
        }
        constexpr LONG kStatusDeletePending = static_cast<LONG>(0xC0000056L);

        enum class Opened
        {
            Yes,
            Gone, // deleted, renamed away or being deleted since it was listed
            Failed,
        };

        Opened OpenChild(Context& ctx, const fs::path& path, DWORD access, FileHandle& out, std::string& error)
        {
            if (ctx.how.before_open)
                ctx.how.before_open(path);
            out.h = Open(path, access);
            if (out.h != INVALID_HANDLE_VALUE)
                return Opened::Yes;
            const DWORD code = GetLastError();
            const LONG status = LastNtStatus();
            if (code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND ||
                (code == ERROR_ACCESS_DENIED && status == kStatusDeletePending))
                return Opened::Gone;
            error = Failed(path, "opening", code);
            return Opened::Failed;
        }

        struct EntryInfo
        {
            bool is_dir = false;
            ULONGLONG id = 0;
        };

        // Refuse a reparse point, a file with more than one name and an untrusted owner.
        bool CheckEntry(Context& ctx, const fs::path& path, HANDLE handle, EntryInfo& info, std::string& error)
        {
            BY_HANDLE_FILE_INFORMATION file{};
            if (!GetFileInformationByHandle(handle, &file))
            {
                error = Failed(path, "GetFileInformationByHandle", GetLastError());
                return false;
            }
            if ((file.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                error = "refusing " + Utf8(path) +
                        ": it is a junction, symbolic link or mount point; remove it and install again";
                return false;
            }
            info.is_dir = (file.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            info.id = (static_cast<ULONGLONG>(file.nFileIndexHigh) << 32) | file.nFileIndexLow;
            if (!info.is_dir && file.nNumberOfLinks > 1)
            {
                error = "refusing " + Utf8(path) + ": it has " + std::to_string(file.nNumberOfLinks) +
                        " names (hard links), and securing it would change the security of the others; remove it "
                        "and install again";
                return false;
            }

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

        // What the DACL lets principals other than the granted ones do through a handle; `who` names one.
        bool Judge(Context& ctx, const fs::path& path, HANDLE handle, bool is_dir, Exposure& exposure, std::string& who,
                   std::string& error)
        {
            exposure = Exposure::None;
            DWORD needed = 0;
            GetKernelObjectSecurity(handle, DACL_SECURITY_INFORMATION, nullptr, 0, &needed);
            std::vector<BYTE> buffer(needed > 0 ? needed : sizeof(SECURITY_DESCRIPTOR));
            BOOL present = FALSE;
            BOOL defaulted = FALSE;
            PACL dacl = nullptr;
            if (!GetKernelObjectSecurity(handle, DACL_SECURITY_INFORMATION, buffer.data(), static_cast<DWORD>(buffer.size()),
                    &needed) ||
                !GetSecurityDescriptorDacl(buffer.data(), &present, &dacl, &defaulted))
            {
                error = Failed(path, "reading the DACL", GetLastError());
                return false;
            }
            if (!present || dacl == nullptr)
            {
                exposure = Exposure::Change; // no DACL: everyone has every right
                who = "everyone (no DACL)";
                return true;
            }
            for (DWORD i = 0; i < dacl->AceCount; ++i)
            {
                void* raw = nullptr;
                if (!GetAce(dacl, i, &raw))
                    continue;
                const auto* header = static_cast<const ACE_HEADER*>(raw);
                if ((header->AceFlags & INHERIT_ONLY_ACE) != 0)
                    continue; // grants nothing on this entry
                Exposure here = Exposure::None;
                PSID sid = nullptr;
                switch (header->AceType)
                {
                case ACCESS_ALLOWED_ACE_TYPE:
                case ACCESS_ALLOWED_CALLBACK_ACE_TYPE:
                {
                    auto* ace = static_cast<ACCESS_ALLOWED_ACE*>(raw);
                    sid = &ace->SidStart;
                    if (ctx.Granted(sid))
                        continue;
                    if ((ace->Mask & kChangeRights) != 0 || (!is_dir && (ace->Mask & kAddRights) != 0))
                        here = Exposure::Change;
                    else if ((ace->Mask & kAddRights) != 0)
                        here = Exposure::AddOnly;
                    break;
                }
                case ACCESS_ALLOWED_OBJECT_ACE_TYPE:
                case ACCESS_ALLOWED_CALLBACK_OBJECT_ACE_TYPE:
                    here = Exposure::Change; // not expected on files; not trusted
                    break;
                default:
                    continue; // deny, audit, label and attribute ACEs grant nothing
                }
                if (here > exposure)
                {
                    exposure = here;
                    who = sid != nullptr ? SidText(sid) : "an object ACE";
                }
            }
            return true;
        }

        bool Apply(const fs::path& path, HANDLE handle, Descriptor& descriptor, std::string& error)
        {
            // SetKernelObjectSecurity sets this descriptor on this handle; unlike Set(Named)SecurityInfo it
            // walks no children. Twice: first exactly this owner and DACL (the call drops the
            // auto-inherited mark), then the same DACL with SE_DACL_AUTO_INHERIT_REQ, which keeps the
            // object's inherited ACEs (now these) and its explicit ones from the descriptor (none on an
            // entry inside; all on HSM and vector, which are protected) and marks the DACL auto-inherited.
            const auto set = [&](SECURITY_INFORMATION what, bool request) {
                SetSecurityDescriptorControl(&descriptor.sd, SE_DACL_AUTO_INHERIT_REQ, request ? SE_DACL_AUTO_INHERIT_REQ : 0);
                const bool ok = SetKernelObjectSecurity(handle, what, &descriptor.sd) != 0;
                const DWORD code = GetLastError();
                SetSecurityDescriptorControl(&descriptor.sd, SE_DACL_AUTO_INHERIT_REQ, 0);
                if (!ok)
                    error = Failed(path, "SetKernelObjectSecurity", code);
                return ok;
            };
            return set(OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, false) && set(DACL_SECURITY_INFORMATION, true);
        }

        bool List(const fs::path& dir, std::vector<std::wstring>& names, std::string& error)
        {
            names.clear();
            WIN32_FIND_DATAW found{};
            const HANDLE find = FindFirstFileExW((dir / L"*").c_str(), FindExInfoBasic, &found, FindExSearchNameMatch,
                                                 nullptr, FIND_FIRST_EX_LARGE_FETCH);
            if (find == INVALID_HANDLE_VALUE)
            {
                const DWORD code = GetLastError();
                if (code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND)
                    return true; // empty, or gone since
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
            return true;
        }

        // HSM or HSM\vector: created with its final security when missing (`created` set), else opened.
        bool OpenTopDirectory(Context& ctx, const fs::path& path, FileHandle& handle, bool& created, std::string& error)
        {
            created = false;
            handle.h = Open(path, CheckAccess(ctx.how.apply));
            if (handle.h != INVALID_HANDLE_VALUE)
                return true;
            const DWORD code = GetLastError();
            if (code != ERROR_FILE_NOT_FOUND && code != ERROR_PATH_NOT_FOUND)
            {
                error = Failed(path, "opening", code);
                return false;
            }
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), &ctx.top.sd, FALSE };
            if (CreateDirectoryW(path.c_str(), ctx.how.apply ? &attributes : nullptr))
                created = true;
            else if (GetLastError() != ERROR_ALREADY_EXISTS)
            {
                error = Failed(path, "CreateDirectoryW", GetLastError());
                return false;
            }
            handle.h = Open(path, CheckAccess(ctx.how.apply));
            if (handle.h == INVALID_HANDLE_VALUE)
            {
                error = Failed(path, "opening", GetLastError());
                return false;
            }
            return true;
        }

        bool CheckTopDirectory(Context& ctx, const fs::path& path, HANDLE handle, std::string& error)
        {
            EntryInfo info;
            if (!CheckEntry(ctx, path, handle, info, error))
                return false;
            if (!info.is_dir)
            {
                error = "refusing " + Utf8(path) + ": it is a file, not a folder";
                return false;
            }
            return true;
        }

        // Every entry inside `dir`: reparse points, extra names and owners refused; with `apply`, what
        // the DACLs expose collected into `exposure` (a `Change` one is refused at once).
        bool CheckTree(Context& ctx, const fs::path& dir, Exposure& exposure, std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(dir, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = dir / name;
                FileHandle handle;
                const Opened opened = OpenChild(ctx, path, READ_CONTROL | FILE_READ_ATTRIBUTES, handle, error);
                if (opened == Opened::Gone)
                    continue;
                if (opened == Opened::Failed)
                    return false;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, error))
                    return false;
                if (ctx.how.apply)
                {
                    Exposure here = Exposure::None;
                    std::string who;
                    if (!Judge(ctx, path, handle.h, info.is_dir, here, who, error))
                        return false;
                    if (here == Exposure::Change)
                    {
                        error = "refusing " + Utf8(path) + ": its DACL lets " + who +
                                (info.is_dir ? " delete, rename or change the security of what is in it"
                                             : " change its content or security") +
                                ", and a handle opened under it cannot be revoked; inspect it, delete it and install again";
                        return false;
                    }
                    if (here > exposure)
                        exposure = here;
                }
                handle.Close();
                if (info.is_dir && !CheckTree(ctx, path, exposure, error))
                    return false;
            }
            return true;
        }

        // Secure every entry inside `dir` in place, depth first. A folder is secured before it is
        // listed, so nothing can be added to it unseen.
        bool SecureChildren(Context& ctx, const fs::path& dir, std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(dir, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = dir / name;
                FileHandle handle;
                const Opened opened = OpenChild(ctx, path, CheckAccess(true), handle, error);
                if (opened == Opened::Gone)
                    continue;
                if (opened == Opened::Failed)
                    return false;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, error) ||
                    !Apply(path, handle.h, info.is_dir ? ctx.child_dir : ctx.child_file, error))
                    return false;
                handle.Close();
                if (info.is_dir && !SecureChildren(ctx, path, error))
                    return false;
            }
            return true;
        }

        // Move the trusted content of `from` into the new folder `to`: every folder created anew (so no
        // handle opened in an old one reaches it), every file moved by the handle it was checked through.
        // What fails the checks now (a user's entry added since the check) is left behind.
        bool MoveTree(Context& ctx, const fs::path& from, const fs::path& to, std::vector<fs::path>& emptied,
                      std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(from, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = from / name;
                const fs::path target = to / name;
                FileHandle handle;
                std::string skip;
                if (OpenChild(ctx, path, DELETE | READ_CONTROL | FILE_READ_ATTRIBUTES, handle, skip) != Opened::Yes)
                    continue;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, skip))
                    continue;
                if (info.is_dir)
                {
                    handle.Close();
                    if (!CreateDirectoryW(target.c_str(), nullptr))
                    {
                        error = Failed(target, "CreateDirectoryW", GetLastError());
                        return false;
                    }
                    if (!MoveTree(ctx, path, target, emptied, error))
                        return false;
                    emptied.push_back(path);
                    continue;
                }
                const std::wstring wide = target.wstring();
                std::vector<BYTE> buffer(sizeof(FILE_RENAME_INFO) + wide.size() * sizeof(wchar_t), 0);
                auto* rename = reinterpret_cast<FILE_RENAME_INFO*>(buffer.data());
                rename->RootDirectory = nullptr;
                rename->FileNameLength = static_cast<DWORD>(wide.size() * sizeof(wchar_t));
                std::memcpy(rename->FileName, wide.c_str(), rename->FileNameLength);
                if (!SetFileInformationByHandle(handle.h, FileRenameInfo, rename, static_cast<DWORD>(buffer.size())))
                {
                    error = Failed(path, "moving it into the rebuilt state directory", GetLastError());
                    return false;
                }
            }
            return true;
        }

        bool Missing(const fs::path& path)
        {
            if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES)
                return false;
            const DWORD code = GetLastError();
            return code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND;
        }

        // Replace `state` by a new folder with its final security holding its trusted content.
        bool Rebuild(Context& ctx, const fs::path& state, std::string& error)
        {
            fs::path aside = state;
            aside += L".untrusted";
            for (int n = 1; !Missing(aside) && n < 100; ++n)
            {
                aside = state;
                aside += L".untrusted." + std::to_wstring(n);
            }
            // NTFS refuses to rename a folder while anything inside it is open, so a handle a user opened
            // in it while the DACL let them add entries stops the rebuild here, before anything changes.
            if (!MoveFileExW(state.c_str(), aside.c_str(), 0))
            {
                const DWORD code = GetLastError();
                error = "refusing " + Utf8(state) + ": others could add entries to it, so it must be rebuilt, but it cannot "
                        "be moved aside (error " + std::to_string(code) + "), most likely because something holds a file "
                        "or folder in it open; a handle opened while others could add entries must not be carried over. "
                        "Close it (restart the machine if unsure) and install again";
                return false;
            }
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), &ctx.top.sd, FALSE };
            if (!CreateDirectoryW(state.c_str(), &attributes))
            {
                error = Failed(state, "creating it anew", GetLastError());
                if (!MoveFileExW(aside.c_str(), state.c_str(), 0))
                    error += "; the previous one is in " + Utf8(aside);
                return false;
            }
            // Creation does not keep the auto-inherited mark, without which what is created in it later
            // gets explicit ACEs; Apply sets it.
            {
                FileHandle created;
                created.h = Open(state, CheckAccess(true));
                if (created.h == INVALID_HANDLE_VALUE)
                {
                    error = Failed(state, "opening it anew", GetLastError()) + "; the previous one is in " + Utf8(aside);
                    return false;
                }
                if (!Apply(state, created.h, ctx.top, error))
                {
                    error += "; the previous one is in " + Utf8(aside);
                    return false;
                }
            }
            std::vector<fs::path> emptied;
            if (!MoveTree(ctx, aside, state, emptied, error))
            {
                error += "; what was not moved yet is in " + Utf8(aside);
                return false;
            }
            // Folders only, deepest first, and only if empty: whatever a user added since stays.
            emptied.push_back(aside);
            for (const auto& dir : emptied)
                RemoveDirectoryW(dir.c_str());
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

        // %ProgramData%\HSM: refused, not rebuilt, when others may change it.
        {
            FileHandle handle;
            bool created = false;
            if (!OpenTopDirectory(ctx, root, handle, created, error) || !CheckTopDirectory(ctx, root, handle.h, error))
                return false;
            if (how.apply && !created)
            {
                Exposure exposure = Exposure::None;
                std::string who;
                if (!Judge(ctx, root, handle.h, true, exposure, who, error))
                    return false;
                if (exposure != Exposure::None)
                {
                    error = "refusing " + Utf8(root) + ": its DACL lets " + who +
                            " add, change or delete what is in it, and a handle opened under it cannot be revoked; "
                            "delete it (keep a copy of vector\\data if the read positions matter) and install again";
                    return false;
                }
            }
            if (how.apply && !Apply(root, handle.h, ctx.top, error))
                return false;
        }

        // HSM\vector and everything in it: checked first, then secured in place or rebuilt.
        FileHandle state;
        bool created = false;
        if (!OpenTopDirectory(ctx, state_dir, state, created, error) || !CheckTopDirectory(ctx, state_dir, state.h, error))
            return false;
        Exposure exposure = Exposure::None;
        if (how.apply && !created)
        {
            std::string who;
            if (!Judge(ctx, state_dir, state.h, true, exposure, who, error))
                return false;
            if (exposure == Exposure::Change)
            {
                error = "refusing " + Utf8(state_dir) + ": its DACL lets " + who +
                        " delete, rename or change the security of what is in it, and a handle opened under it cannot "
                        "be revoked; inspect it, delete it and install again";
                return false;
            }
        }
        if (!CheckTree(ctx, state_dir, exposure, error))
            return false;
        if (!how.apply)
            return true;
        if (exposure == Exposure::AddOnly)
        {
            state.Close();
            return Rebuild(ctx, state_dir, error) && SecureChildren(ctx, state_dir, error);
        }
        return Apply(state_dir, state.h, ctx.top, error) && SecureChildren(ctx, state_dir, error);
    }
} // namespace hsm::agent::vector
