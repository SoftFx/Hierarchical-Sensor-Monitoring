// The protected state directory of the agent's Vector (#2040): see vector_state_acl.hpp.

#include "agent/vector_state_acl.hpp"

#include "agent/vector_acl.hpp"

#include <cstring>
#include <memory>
#include <optional>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <aclapi.h>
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

        // A self-relative security descriptor made from SDDL (vector_acl.hpp). Inherited ACEs (ID) and the
        // auto-inherited mark matter: what is created in a folder whose DACL is not marked gets the
        // inheritable ACEs as explicit ones (no INHERITED_ACE), as the elevated install showed on a fresh
        // config folder. Apply sets the mark (see there).
        struct Descriptor
        {
            PSECURITY_DESCRIPTOR sd = nullptr;
            std::string text;
            Descriptor() = default;
            Descriptor(const Descriptor&) = delete;
            Descriptor& operator=(const Descriptor&) = delete;
            ~Descriptor()
            {
                if (sd != nullptr)
                    LocalFree(sd);
            }

            bool Build(const std::string& sddl, std::string& error)
            {
                text = sddl;
                const std::wstring wide = fs::path(sddl).wstring();
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(wide.c_str(), SDDL_REVISION_1, &sd, nullptr))
                {
                    error = "building the security descriptor " + sddl + " failed (error " + std::to_string(GetLastError()) + ")";
                    return false;
                }
                return true;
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

        std::string SidString(PSID sid)
        {
            LPWSTR text = nullptr;
            if (!ConvertSidToStringSidW(sid, &text))
                return {};
            const std::string out = Utf8(fs::path(text));
            LocalFree(text);
            return out;
        }

        constexpr int kZones = 3;
        int Index(StateZone zone) { return static_cast<int>(zone); }

        struct Context
        {
            const StateHardening& how;
            Sid system;
            Sid admins;
            PSID owner = nullptr;
            std::vector<PSID> granted;
            std::vector<BYTE> vector_bytes; // the Vector service's SID, when computed here
            PSID vector = nullptr;
            AclPrincipals principals;
            Descriptor top;                // HSM: protected, inheritable
            Descriptor state;              // HSM\vector: the same, plus Vector's read of the folder itself
            Descriptor folder[kZones];     // a folder directly in vector, by its zone
            Descriptor entry_dir[kZones];  // a folder further down
            Descriptor entry_file[kZones]; // a file in vector or further down
            Descriptor logs;               // HSM\logs
            Descriptor policy;             // HSM\logs-policy.json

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

                std::string vector_text;
                if (how.vector_sid != nullptr)
                {
                    vector = how.vector_sid;
                    vector_text = SidString(vector);
                }
                else
                {
                    vector_text = ServiceSidString(how.vector_service);
                    PSID parsed = nullptr;
                    if (!vector_text.empty() && ConvertStringSidToSidW(fs::path(vector_text).c_str(), &parsed))
                    {
                        vector_bytes.assign(static_cast<BYTE*>(parsed), static_cast<BYTE*>(parsed) + GetLengthSid(parsed));
                        LocalFree(parsed);
                        vector = vector_bytes.data();
                    }
                }
                if (vector == nullptr || vector_text.empty())
                {
                    error = "cannot find the SID of NT SERVICE\\" + Utf8(fs::path(how.vector_service));
                    return false;
                }

                principals.owner = SidString(owner);
                principals.full.clear();
                for (const PSID sid : granted)
                    principals.full.push_back(SidString(sid));
                principals.vector = how.grant_vector ? vector_text : std::string();
                if (principals.owner.empty() || principals.full.empty())
                {
                    error = "ConvertSidToStringSid failed (error " + std::to_string(GetLastError()) + ")";
                    return false;
                }
                if (!top.Build(StateRootSddl(principals), error) || !state.Build(StateDirSddl(principals), error) || !logs.Build(LogsRootSddl(principals), error) ||
                    !policy.Build(PolicyFileSddl(principals), error))
                    return false;
                for (const StateZone zone : { StateZone::Private, StateZone::Read, StateZone::Write })
                {
                    const int i = Index(zone);
                    if (!folder[i].Build(ZoneFolderSddl(zone, principals), error) ||
                        !entry_dir[i].Build(ZoneEntrySddl(zone, principals, true), error) ||
                        !entry_file[i].Build(ZoneEntrySddl(zone, principals, false), error))
                        return false;
                }
                return true;
            }

            bool Granted(PSID sid) const
            {
                for (const PSID g : granted)
                    if (EqualSid(sid, g))
                        return true;
                return false;
            }

            // Vector's own principal where it writes: its files there and its ACE are expected.
            bool VectorsOwn(PSID sid, StateZone zone) const
            {
                return zone == StateZone::Write && vector != nullptr && EqualSid(sid, vector);
            }

            bool Trusted(const fs::path& path, PSID owner_sid, StateZone zone) const
            {
                return (how.trusted_owner ? how.trusted_owner(path, owner_sid) : Granted(owner_sid)) ||
                       VectorsOwn(owner_sid, zone);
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
        bool CheckEntry(Context& ctx, const fs::path& path, HANDLE handle, EntryInfo& info, std::string& error,
                        StateZone zone = StateZone::Private)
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
            if (!ctx.Trusted(path, owner, zone))
            {
                error = "refusing " + Utf8(path) + ": it is owned by " + SidText(owner) +
                        ", not by SYSTEM or Administrators" + (zone == StateZone::Write ? " or HsmVector" : "") +
                        ", so something other than the agent or an administrator created it; inspect it, delete it and "
                        "install again";
                return false;
            }
            return true;
        }

        // What the DACL lets principals other than the granted ones do through a handle; `who` names one.
        bool Judge(Context& ctx, const fs::path& path, HANDLE handle, bool is_dir, Exposure& exposure, std::string& who,
                   std::string& error, StateZone zone = StateZone::Private)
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
                    if (ctx.Granted(sid) || ctx.VectorsOwn(sid, zone))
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
                SetSecurityDescriptorControl(descriptor.sd, SE_DACL_AUTO_INHERIT_REQ, request ? SE_DACL_AUTO_INHERIT_REQ : 0);
                const bool ok = SetKernelObjectSecurity(handle, what, descriptor.sd) != 0;
                const DWORD code = GetLastError();
                SetSecurityDescriptorControl(descriptor.sd, SE_DACL_AUTO_INHERIT_REQ, 0);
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
        bool OpenTopDirectory(Context& ctx, const fs::path& path, const Descriptor& descriptor, FileHandle& handle, bool& created,
                              std::string& error)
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
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), descriptor.sd, FALSE };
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

        // The zone of an entry: `zone` below the state directory's own children; there, its name's (nullopt).
        StateZone ZoneHere(const std::optional<StateZone>& zone, const std::wstring& name)
        {
            return zone ? *zone : ZoneOf(name);
        }

        bool IsStateFolder(const std::wstring& name)
        {
            for (const auto& folder : StateFolders())
                if (_wcsicmp(folder.c_str(), name.c_str()) == 0)
                    return true;
            return false;
        }

        // The `local` folder (#2118 part 8) holds the administrator's own Vector files: the install
        // secures and judges the folder itself (read zone) and never walks into it, rewrites what is in
        // it or carries its content file by file. A junction, a hard link, another owner or a loosened
        // DACL inside is the administrator's to fix; the agent's apply judges each file before Vector
        // gets it and holds HSM's changes while one is not trusted.
        bool IsLeaf(const std::optional<StateZone>& zone, const std::wstring& name)
        {
            return !zone && _wcsicmp(name.c_str(), L"local") == 0;
        }

        // A file where one of the state folders belongs: refused, Vector or the agent would write
        // elsewhere than the install secured.
        bool CheckStateFolderKind(const std::optional<StateZone>& zone, const fs::path& path, const EntryInfo& info,
                                  std::string& error)
        {
            if (zone || info.is_dir || !IsStateFolder(path.filename().wstring()))
                return true;
            error = "refusing " + Utf8(path) + ": it is a file where the install keeps a folder; delete it and install again";
            return false;
        }

        // Every entry inside `dir`: reparse points, extra names and owners refused; with `apply`, what
        // the DACLs expose collected into `exposure` (a `Change` one is refused at once). `zone`: nullopt
        // for the state directory itself, whose children each have the zone of their name.
        bool CheckTree(Context& ctx, const fs::path& dir, const std::optional<StateZone>& zone, Exposure& exposure,
                       std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(dir, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = dir / name;
                const StateZone here_zone = ZoneHere(zone, name);
                FileHandle handle;
                const Opened opened = OpenChild(ctx, path, READ_CONTROL | FILE_READ_ATTRIBUTES, handle, error);
                if (opened == Opened::Gone)
                    continue;
                if (opened == Opened::Failed)
                    return false;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, error, here_zone) || !CheckStateFolderKind(zone, path, info, error))
                    return false;
                if (ctx.how.apply)
                {
                    Exposure here = Exposure::None;
                    std::string who;
                    if (!Judge(ctx, path, handle.h, info.is_dir, here, who, error, here_zone))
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
                if (info.is_dir && !IsLeaf(zone, name) && !CheckTree(ctx, path, here_zone, exposure, error))
                    return false;
            }
            return true;
        }

        // The descriptor of an entry: a folder directly in the state directory gets its zone's folder
        // descriptor, anything else its zone's inherited one.
        Descriptor& DescriptorOf(Context& ctx, const std::optional<StateZone>& zone, StateZone here_zone, bool is_dir)
        {
            const int i = Index(here_zone);
            if (!zone && is_dir)
                return ctx.folder[i];
            return is_dir ? ctx.entry_dir[i] : ctx.entry_file[i];
        }

        // Secure every entry inside `dir` in place, depth first. A folder is secured before it is
        // listed, so nothing can be added to it unseen.
        bool SecureChildren(Context& ctx, const fs::path& dir, const std::optional<StateZone>& zone, std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(dir, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = dir / name;
                const StateZone here_zone = ZoneHere(zone, name);
                FileHandle handle;
                const Opened opened = OpenChild(ctx, path, CheckAccess(true), handle, error);
                if (opened == Opened::Gone)
                    continue;
                if (opened == Opened::Failed)
                    return false;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, error, here_zone) || !CheckStateFolderKind(zone, path, info, error) ||
                    !Apply(path, handle.h, DescriptorOf(ctx, zone, here_zone, info.is_dir), error))
                    return false;
                handle.Close();
                if (info.is_dir && !IsLeaf(zone, name) && !SecureChildren(ctx, path, here_zone, error))
                    return false;
            }
            return true;
        }

        // Move the trusted content of `from` into the new folder `to`: every folder created anew (so no
        // handle opened in an old one reaches it), every file moved by the handle it was checked through.
        // What fails the checks now (a user's entry added since the check) is left behind. The `local`
        // folder is moved whole, by its handle as a file is: its content is not the install's to judge.
        bool MoveTree(Context& ctx, const fs::path& from, const fs::path& to, const std::optional<StateZone>& zone,
                      std::vector<fs::path>& emptied, std::string& error)
        {
            std::vector<std::wstring> names;
            if (!List(from, names, error))
                return false;
            for (const auto& name : names)
            {
                const fs::path path = from / name;
                const fs::path target = to / name;
                const StateZone here_zone = ZoneHere(zone, name);
                FileHandle handle;
                std::string skip;
                if (OpenChild(ctx, path, DELETE | READ_CONTROL | FILE_READ_ATTRIBUTES, handle, skip) != Opened::Yes)
                    continue;
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, skip, here_zone))
                    continue;
                if (info.is_dir && !IsLeaf(zone, name))
                {
                    handle.Close();
                    if (!CreateDirectoryW(target.c_str(), nullptr))
                    {
                        error = Failed(target, "CreateDirectoryW", GetLastError());
                        return false;
                    }
                    if (!MoveTree(ctx, path, target, here_zone, emptied, error))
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
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), ctx.state.sd, FALSE };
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
                if (!Apply(state, created.h, ctx.state, error))
                {
                    error += "; the previous one is in " + Utf8(aside);
                    return false;
                }
            }
            std::vector<fs::path> emptied;
            if (!MoveTree(ctx, aside, state, std::nullopt, emptied, error))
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

        // Create `path` with `descriptor` and mark its DACL auto-inherited (creation drops the mark).
        bool CreateSecured(const fs::path& path, Descriptor& descriptor, std::string& error)
        {
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), descriptor.sd, FALSE };
            if (!CreateDirectoryW(path.c_str(), &attributes))
            {
                error = Failed(path, "CreateDirectoryW", GetLastError());
                return false;
            }
            FileHandle created;
            created.h = Open(path, CheckAccess(true));
            if (created.h == INVALID_HANDLE_VALUE)
            {
                error = Failed(path, "opening it after creating it", GetLastError());
                return false;
            }
            return Apply(path, created.h, descriptor, error);
        }

        // The state folders that are missing, each created with its final security.
        bool CreateStateFolders(Context& ctx, const fs::path& state_dir, std::string& error)
        {
            for (const auto& name : StateFolders())
            {
                const fs::path path = state_dir / name;
                if (Missing(path) && !CreateSecured(path, ctx.folder[Index(ZoneOf(name))], error))
                    return false;
            }
            return true;
        }

        bool SecureLogsRoot(Context& ctx, const fs::path& logs_dir, std::vector<std::string>& log, std::string& error)
        {
            FileHandle handle;
            handle.h = Open(logs_dir, CheckAccess(true));
            if (handle.h == INVALID_HANDLE_VALUE)
            {
                const DWORD code = GetLastError();
                if (code != ERROR_FILE_NOT_FOUND && code != ERROR_PATH_NOT_FOUND)
                {
                    error = Failed(logs_dir, "opening", code);
                    return false;
                }
                if (!ctx.how.grant_vector)
                    return true;
                return CreateSecured(logs_dir, ctx.logs, error);
            }
            // Only the root, through a handle that follows no link: what is below belongs to the accounts
            // that created it, and any walk by name there could be redirected by a junction swapped in
            // between two steps. The uninstall leaves the inherited copies of Vector's ACE below: they
            // name the SID of a deleted service, which no process holds any more (only a service of that
            // name, which an administrator would have to register, runs with it).
            if (!CheckTopDirectory(ctx, logs_dir, handle.h, error) || !Apply(logs_dir, handle.h, ctx.logs, error))
                return false;
            if (!ctx.how.grant_vector)
                log.push_back("HsmVector's ACEs taken off " + Utf8(logs_dir) +
                              "; the copies the folders below inherited are left (inert once the service is deleted)");
            return true;
        }

        bool SecurePolicyFile(Context& ctx, const fs::path& path, const std::string& content, std::string& error)
        {
            FileHandle handle;
            handle.h = Open(path, CheckAccess(true));
            if (handle.h != INVALID_HANDLE_VALUE)
            {
                EntryInfo info;
                if (!CheckEntry(ctx, path, handle.h, info, error))
                    return false;
                if (info.is_dir)
                {
                    error = "refusing " + Utf8(path) + ": it is a folder, not the policy file";
                    return false;
                }
                return Apply(path, handle.h, ctx.policy, error);
            }
            const DWORD code = GetLastError();
            if (code != ERROR_FILE_NOT_FOUND)
            {
                error = Failed(path, "opening", code);
                return false;
            }
            // A new file with its final security, so there is no moment in which another account may
            // open it for writing.
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), ctx.policy.sd, FALSE };
            handle.h = CreateFileW(path.c_str(), GENERIC_WRITE | CheckAccess(true), 0, &attributes, CREATE_NEW,
                                   FILE_ATTRIBUTE_NORMAL, nullptr);
            if (handle.h == INVALID_HANDLE_VALUE)
            {
                error = Failed(path, "creating", GetLastError());
                return false;
            }
            DWORD written = 0;
            if (!WriteFile(handle.h, content.data(), static_cast<DWORD>(content.size()), &written, nullptr) ||
                written != content.size() || !FlushFileBuffers(handle.h))
            {
                error = Failed(path, "writing", GetLastError());
                handle.Close();
                DeleteFileW(path.c_str());
                return false;
            }
            // Creation drops the auto-inherited mark; set as on every other install.
            return Apply(path, handle.h, ctx.policy, error);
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
            if (!OpenTopDirectory(ctx, root, ctx.top, handle, created, error) || !CheckTopDirectory(ctx, root, handle.h, error))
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
        if (!OpenTopDirectory(ctx, state_dir, ctx.state, state, created, error) || !CheckTopDirectory(ctx, state_dir, state.h, error))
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
        if (!CheckTree(ctx, state_dir, std::nullopt, exposure, error))
            return false;
        if (!how.apply)
            return true;
        if (exposure == Exposure::AddOnly)
        {
            state.Close();
            if (!Rebuild(ctx, state_dir, error))
                return false;
        }
        else if (!Apply(state_dir, state.h, ctx.state, error))
            return false;
        if (!SecureChildren(ctx, state_dir, std::nullopt, error))
            return false;
        return !how.grant_vector || CreateStateFolders(ctx, state_dir, error);
    }

    bool SecureProductLogsRoot(const fs::path& logs_dir, const StateHardening& how, std::vector<std::string>& log,
                               std::string& error)
    {
        Context ctx(how);
        return ctx.Init(error) && SecureLogsRoot(ctx, logs_dir, log, error);
    }

    bool WritePolicyFile(const fs::path& path, const std::string& content, const StateHardening& how, std::string& error)
    {
        Context ctx(how);
        return ctx.Init(error) && SecurePolicyFile(ctx, path, content, error);
    }

    namespace
    {
        // An explicit allow ACE of `sid` with at least `mask` and exactly these inheritance flags.
        bool HasExplicitAce(PACL dacl, PSID sid, ACCESS_MASK mask, BYTE inheritance)
        {
            if (dacl == nullptr)
                return false;
            constexpr BYTE kInheritanceFlags = OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE | INHERIT_ONLY_ACE | NO_PROPAGATE_INHERIT_ACE;
            for (DWORD i = 0; i < dacl->AceCount; ++i)
            {
                void* ace = nullptr;
                if (!GetAce(dacl, i, &ace))
                    continue;
                const auto* header = static_cast<const ACE_HEADER*>(ace);
                if (header->AceType != ACCESS_ALLOWED_ACE_TYPE || (header->AceFlags & INHERITED_ACE) != 0 ||
                    (header->AceFlags & kInheritanceFlags) != inheritance)
                    continue;
                const auto* allowed = static_cast<const ACCESS_ALLOWED_ACE*>(ace);
                if ((allowed->Mask & mask) == mask && EqualSid(const_cast<DWORD*>(&allowed->SidStart), sid))
                    return true;
            }
            return false;
        }

        // `dacl` with Vector's ACE merged in (SetEntriesInAcl keeps the order Windows expects). LocalFree it.
        PACL WithVectorAce(PACL dacl, PSID vector, ACCESS_MASK mask, bool inherit, DWORD& code)
        {
            EXPLICIT_ACCESS_W entry{};
            entry.grfAccessPermissions = mask;
            entry.grfAccessMode = GRANT_ACCESS;
            entry.grfInheritance = inherit ? SUB_CONTAINERS_AND_OBJECTS_INHERIT : NO_INHERITANCE;
            entry.Trustee.TrusteeForm = TRUSTEE_IS_SID;
            entry.Trustee.TrusteeType = TRUSTEE_IS_UNKNOWN;
            entry.Trustee.ptstrName = static_cast<LPWSTR>(vector);
            PACL merged = nullptr;
            code = SetEntriesInAclW(1, &entry, dacl, &merged);
            return code == ERROR_SUCCESS ? merged : nullptr;
        }

        bool SamePath(const fs::path& a, const fs::path& b)
        {
            const auto text = [](const fs::path& p) {
                std::wstring out = p.lexically_normal().wstring();
                while (out.size() > 3 && (out.back() == L'\\' || out.back() == L'/'))
                    out.pop_back();
                return out;
            };
            return _wcsicmp(text(a).c_str(), text(b).c_str()) == 0;
        }

        // A folder of the way to a read root: opened itself, never what a reparse point names.
        bool OpenFolder(const fs::path& path, DWORD access, FileHandle& handle, const char* what, std::string& error)
        {
            handle.h = Open(path, access);
            if (handle.h == INVALID_HANDLE_VALUE)
            {
                const DWORD code = GetLastError();
                if (code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND)
                    error = "'" + Utf8(path) + "' does not exist: create it first; nothing was changed";
                else
                    error = "cannot open " + std::string(what) + " '" + Utf8(path) + "' (error " + std::to_string(code) +
                            "); nothing was changed";
                return false;
            }
            BY_HANDLE_FILE_INFORMATION file{};
            if (!GetFileInformationByHandle(handle.h, &file))
            {
                error = Failed(path, "GetFileInformationByHandle", GetLastError());
                return false;
            }
            if ((file.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                error = "'" + Utf8(path) + "' is a junction, symbolic link or mount point: allow the folder it points to; "
                        "nothing was changed";
                return false;
            }
            if ((file.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            {
                error = "'" + Utf8(path) + "' is a file, not a folder; nothing was changed";
                return false;
            }
            return true;
        }

        struct Dacl
        {
            PSECURITY_DESCRIPTOR sd = nullptr;
            PACL dacl = nullptr;
            SECURITY_DESCRIPTOR_CONTROL control = 0;
            Dacl() = default;
            Dacl(const Dacl&) = delete;
            Dacl& operator=(const Dacl&) = delete;
            ~Dacl()
            {
                if (sd != nullptr)
                    LocalFree(sd);
            }
            DWORD Read(HANDLE handle)
            {
                const DWORD code = GetSecurityInfo(handle, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &dacl,
                                                   nullptr, &sd);
                DWORD revision = 0;
                if (code == ERROR_SUCCESS)
                    GetSecurityDescriptorControl(sd, &control, &revision);
                return code;
            }
        };

        // A path as SamePath compares it: `\\?\` taken off, `\\?\UNC\` made `\\`.
        std::wstring Plain(const std::wstring& text)
        {
            if (text.rfind(LR"(\\?\UNC\)", 0) == 0)
                return LR"(\\)" + text.substr(8);
            if (text.rfind(LR"(\\?\)", 0) == 0)
                return text.substr(4);
            return text;
        }

        // A string a Win32 call fills (`call(buffer, size)` answers the length, or the size it needs, or 0).
        template <typename Call>
        bool Filled(std::wstring& out, Call call)
        {
            out.assign(MAX_PATH, L'\0');
            for (;;)
            {
                const DWORD n = call(out.data(), static_cast<DWORD>(out.size()));
                if (n == 0)
                    return false;
                const bool fits = n < out.size();
                out.resize(n);
                if (fits)
                    return true;
            }
        }

        // `handle` is the folder `path` names and nothing else: the path Windows reached it by is `path` itself in
        // long names. A junction, symbolic link or mount point on the way (one put there after the path was
        // checked included) or a substituted drive makes them differ.
        bool ReachedDirectly(const fs::path& path, HANDLE handle, std::string& error)
        {
            std::wstring wanted;
            if (!Filled(wanted, [&](wchar_t* buffer, DWORD size) { return GetLongPathNameW(path.c_str(), buffer, size); }))
            {
                error = Failed(path, "GetLongPathName", GetLastError());
                return false;
            }
            std::wstring reached;
            if (!Filled(reached, [&](wchar_t* buffer, DWORD size) {
                    return GetFinalPathNameByHandleW(handle, buffer, size, FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
                }))
            {
                error = Failed(path, "GetFinalPathNameByHandle", GetLastError());
                return false;
            }
            if (SamePath(Plain(wanted), Plain(reached)))
                return true;
            error = "'" + Utf8(path) + "' is reached through a junction, symbolic link, mount point or substituted drive (it is '" +
                    Utf8(fs::path(Plain(reached))) + "'): allow that folder; nothing was changed";
            return false;
        }

        // The read root itself, through the handle it was checked by: Vector's read, inheritable.
        bool GrantReadRoot(const fs::path& folder, HANDLE handle, PSID vector, std::vector<std::string>& log, std::string& error)
        {
            Dacl current;
            if (const DWORD code = current.Read(handle); code != ERROR_SUCCESS)
            {
                error = Failed(folder, "GetSecurityInfo", code);
                return false;
            }
            if (HasExplicitAce(current.dacl, vector, rights::kReadExecute, OBJECT_INHERIT_ACE | CONTAINER_INHERIT_ACE))
            {
                log.push_back("HsmVector already reads " + Utf8(folder) + " and everything below it");
                return true;
            }
            DWORD code = 0;
            const PACL merged = WithVectorAce(current.dacl, vector, rights::kReadExecute, /*inherit=*/true, code);
            if (merged == nullptr)
            {
                error = Failed(folder, "SetEntriesInAcl", code);
                return false;
            }
            // Its protection as it is: a folder that inherits keeps inheriting, a protected one stays so. Windows
            // passes the inheritable ACE on to what is already below, as icacls does.
            const SECURITY_INFORMATION protection = (current.control & SE_DACL_PROTECTED) != 0
                ? PROTECTED_DACL_SECURITY_INFORMATION
                : UNPROTECTED_DACL_SECURITY_INFORMATION;
            code = SetSecurityInfo(handle, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | protection, nullptr, nullptr, merged, nullptr);
            LocalFree(merged);
            if (code != ERROR_SUCCESS)
            {
                error = Failed(folder, "SetSecurityInfo", code);
                return false;
            }
            log.push_back("HsmVector may now read " + Utf8(folder) + " and everything below it, files created later included");
            return true;
        }

        // One folder above the read root, through the handle it was checked by: Vector may pass through it and
        // read its attributes, that folder alone, nothing below walked. SE_DACL_AUTO_INHERIT_REQ keeps the
        // folder's inherited ACEs as they are (see Apply).
        bool GrantParent(const fs::path& path, HANDLE handle, PSID vector, std::vector<std::string>& log, std::string& error)
        {
            Dacl current;
            if (const DWORD code = current.Read(handle); code != ERROR_SUCCESS)
            {
                error = Failed(path, "GetSecurityInfo", code);
                return false;
            }
            if (HasExplicitAce(current.dacl, vector, rights::kPassThrough, 0))
            {
                log.push_back("HsmVector already passes through " + Utf8(path));
                return true;
            }
            DWORD code = 0;
            const PACL merged = WithVectorAce(current.dacl, vector, rights::kPassThrough, /*inherit=*/false, code);
            if (merged == nullptr)
            {
                error = Failed(path, "SetEntriesInAcl", code);
                return false;
            }
            SECURITY_DESCRIPTOR sd{};
            InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION);
            SetSecurityDescriptorDacl(&sd, TRUE, merged, FALSE);
            const SECURITY_DESCRIPTOR_CONTROL keep = (current.control & SE_DACL_PROTECTED) | SE_DACL_AUTO_INHERIT_REQ;
            SetSecurityDescriptorControl(&sd, SE_DACL_PROTECTED | SE_DACL_AUTO_INHERIT_REQ, keep);
            const bool ok = SetKernelObjectSecurity(handle, DACL_SECURITY_INFORMATION, &sd) != 0;
            code = GetLastError();
            LocalFree(merged);
            if (!ok)
            {
                error = Failed(path, "SetKernelObjectSecurity", code);
                return false;
            }
            log.push_back("HsmVector may now pass through " + Utf8(path) + " (that folder alone; it cannot list it)");
            return true;
        }
    } // namespace

    bool GrantVectorRead(const fs::path& folder, const fs::path& stop_at, const StateHardening& how,
                         std::vector<std::string>& log, std::string& error)
    {
        Context ctx(how);
        if (!ctx.Init(error))
            return false;
        if (!folder.is_absolute() || !folder.has_parent_path() || SamePath(folder, folder.root_path()))
        {
            error = "'" + Utf8(folder) + "' is not an absolute folder below a drive's root; nothing was changed";
            return false;
        }
        std::vector<fs::path> parents;
        for (fs::path parent = folder.parent_path(); !SamePath(parent, parent.root_path()); parent = parent.parent_path())
        {
            if (!stop_at.empty() && SamePath(parent, stop_at))
                break;
            parents.push_back(parent);
            if (!parent.has_parent_path() || parent.parent_path() == parent)
                break;
        }
        // One handle per folder from the check to the change: each opened as itself (a reparse point is not
        // followed, it is refused) and checked to be the folder its path names, all of them before anything
        // changes; each ACE is then set through the folder's own handle, so nothing put in a folder's place
        // meanwhile gets it.
        constexpr DWORD kAccess = READ_CONTROL | WRITE_DAC | FILE_READ_ATTRIBUTES | SYNCHRONIZE;
        if (ctx.how.before_open)
            ctx.how.before_open(folder);
        FileHandle handle;
        if (!OpenFolder(folder, kAccess | FILE_LIST_DIRECTORY, handle, "the folder", error) ||
            !ReachedDirectly(folder, handle.h, error))
            return false;
        std::vector<std::unique_ptr<FileHandle>> above;
        for (const auto& parent : parents)
        {
            if (ctx.how.before_open)
                ctx.how.before_open(parent);
            above.push_back(std::make_unique<FileHandle>());
            if (!OpenFolder(parent, kAccess, *above.back(), "the folder above it", error) ||
                !ReachedDirectly(parent, above.back()->h, error))
                return false;
        }

        if (!GrantReadRoot(folder, handle.h, ctx.vector, log, error))
            return false;
        for (std::size_t i = 0; i < parents.size(); ++i)
            if (!GrantParent(parents[i], above[i]->h, ctx.vector, log, error))
                return false;
        return true;
    }

    bool ReplacePolicyFile(const fs::path& path, const std::string& content, const StateHardening& how, std::string& error)
    {
        Context ctx(how);
        if (!ctx.Init(error))
            return false;
        {
            FileHandle existing;
            existing.h = Open(path, CheckAccess(false));
            if (existing.h != INVALID_HANDLE_VALUE)
            {
                EntryInfo info;
                if (!CheckEntry(ctx, path, existing.h, info, error))
                    return false;
                if (info.is_dir)
                {
                    error = "refusing " + Utf8(path) + ": it is a folder, not the policy file";
                    return false;
                }
            }
            else if (GetLastError() != ERROR_FILE_NOT_FOUND)
            {
                error = Failed(path, "opening", GetLastError());
                return false;
            }
        }
        // Written beside it with its final security, then moved over it: a reader sees the old file or the new
        // one, never a part of either, and nobody else may open the new one for writing at any moment.
        fs::path temp = path;
        temp += L".allow.tmp";
        DeleteFileW(temp.c_str());
        {
            FileHandle handle;
            SECURITY_ATTRIBUTES attributes{ sizeof(SECURITY_ATTRIBUTES), ctx.policy.sd, FALSE };
            handle.h = CreateFileW(temp.c_str(), GENERIC_WRITE | CheckAccess(true), 0, &attributes, CREATE_NEW,
                                   FILE_ATTRIBUTE_NORMAL, nullptr);
            if (handle.h == INVALID_HANDLE_VALUE)
            {
                error = Failed(temp, "creating", GetLastError());
                return false;
            }
            DWORD written = 0;
            const bool ok = WriteFile(handle.h, content.data(), static_cast<DWORD>(content.size()), &written, nullptr) &&
                            written == content.size() && FlushFileBuffers(handle.h) && Apply(temp, handle.h, ctx.policy, error);
            if (!ok)
            {
                if (error.empty())
                    error = Failed(temp, "writing", GetLastError());
                handle.Close();
                DeleteFileW(temp.c_str());
                return false;
            }
        }
        if (!MoveFileExW(temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            error = Failed(path, "replacing it", GetLastError());
            DeleteFileW(temp.c_str());
            return false;
        }
        return true;
    }

    bool PrepareVectorState(const fs::path& state_dir, const std::wstring& service, std::string& error)
    {
        StateHardening how;
        how.vector_service = service;
        const fs::path root = state_dir.parent_path();
        std::vector<std::string> unused;
        return HardenVectorState(state_dir, how, error) && SecureProductLogsRoot(root / L"logs", how, unused, error) &&
               WritePolicyFile(root / L"logs-policy.json", WindowsPolicyExample(root.parent_path().wstring()), how, error);
    }

    bool ReleaseVectorState(const fs::path& state_dir, const std::wstring& service, std::vector<std::string>& log,
                            std::string& error)
    {
        StateHardening how;
        how.vector_service = service;
        how.grant_vector = false;
        const fs::path root = state_dir.parent_path();
        // Nothing is created: no state directory means nothing to take back there.
        if (!Missing(state_dir) && !HardenVectorState(state_dir, how, error))
            return false;
        return SecureProductLogsRoot(root / L"logs", how, log, error);
    }
} // namespace hsm::agent::vector
