// _wgetenv is the simplest portable way to read %ProgramFiles%; the _s variant adds nothing here.
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#include "agent/paths.hpp"

#include "agent/dir_acl.hpp"

#include <cstdlib>
#include <cwctype>
#include <cstring>
#include <fstream>
#include <sstream>

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <knownfolders.h>
#include <shlobj.h>

namespace hsm::agent
{
    namespace
    {
        std::wstring& ProgramDataOverride()
        {
            static std::wstring dir;
            return dir;
        }
    } // namespace

    void OverrideProgramDataDirForTests(const std::wstring& dir) { ProgramDataOverride() = dir; }

    std::wstring ProgramDataDir()
    {
        if (!ProgramDataOverride().empty())
            return ProgramDataOverride();
        PWSTR known = nullptr;
        std::wstring base = L"C:\\ProgramData";
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_ProgramData, KF_FLAG_DEFAULT, nullptr, &known)) && known != nullptr &&
            known[0] != L'\0')
            base = known;
        CoTaskMemFree(known);
        return base;
    }

    std::wstring ProgramDataAgentDir()
    {
        return ProgramDataDir() + L"\\HSM Agent";
    }

    std::wstring DefaultConfigPath()
    {
        return ProgramDataAgentDir() + L"\\config.json";
    }

    std::wstring LogDir()
    {
        return ProgramDataAgentDir() + L"\\logs";
    }

    std::wstring LogFilePath()
    {
        return LogDir() + L"\\hsm-agent.log";
    }

    bool EnsureDirectories(std::vector<std::string>* acl_errors)
    {
        const std::wstring dir = ProgramDataAgentDir();
        const std::wstring logs = dir + L"\\logs";

        // Harden on every start, not only when creating: agents installed before #1279 already have a
        // data dir that inherits BUILTIN\Users read from %ProgramData%, and this is what repairs them —
        // the re-propagation tightens the existing config.json and log files in place.
        const auto harden = [acl_errors](const std::wstring& path, VectorAccess vector) {
            std::string error;
            if (!ApplyAgentDirectoryDacl(path, error, vector) && acl_errors != nullptr)
                acl_errors->push_back(error);
        };

        CreateDirectoryW(dir.c_str(), nullptr); // ignore "already exists"

        // A data dir that is a junction / symlink (a non-admin may have pre-created one) is not ours:
        // do not create logs\ through it and do not harden anything behind it. ApplyAgentDirectoryDacl
        // refuses the reparse point and its error is what gets reported.
        const DWORD dir_attributes = GetFileAttributesW(dir.c_str());
        if (dir_attributes != INVALID_FILE_ATTRIBUTES && (dir_attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            harden(dir, VectorAccess::PassThrough);
            return true;
        }

        // Create logs\ before hardening: once the data dir is hardened, a non-elevated console run could
        // no longer create it.
        CreateDirectoryW(logs.c_str(), nullptr);
        harden(dir, VectorAccess::PassThrough);
        // logs\ gets the same protected DACL (decision documented in aicontext/features/agent): the
        // log never holds the access key but does carry host / process / service names, and a
        // protected DACL of its own keeps it closed even if the parent's ACL is later loosened by hand.
        // The agent's Vector reads it (and passes through the data dir, which it cannot list or read):
        // the agent's own log is shipped like any module's.
        harden(logs, VectorAccess::Read);

        return GetFileAttributesW(dir.c_str()) != INVALID_FILE_ATTRIBUTES;
    }

    bool ReadTextFileWide(const std::wstring& path, std::string& out)
    {
        std::ifstream stream(path, std::ios::binary);
        if (!stream)
            return false;
        std::ostringstream buffer;
        buffer << stream.rdbuf();
        out = buffer.str();
        return true;
    }

    std::wstring CurrentExePath()
    {
        std::wstring path(MAX_PATH, L'\0');
        for (;;)
        {
            const DWORD length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
            if (length == 0)
                return std::wstring{};
            if (length < path.size())
            {
                path.resize(length);
                return path;
            }
            path.resize(path.size() * 2); // truncated -> grow and retry
        }
    }

    UpdateFiles UpdateFilesFor(const std::wstring& running_exe)
    {
        UpdateFiles files;
        const std::size_t slash = running_exe.find_last_of(L"\\/");
        if (slash == std::wstring::npos || slash == 0)
            return files; // not a full path: no install directory to act on

        files.dir = running_exe.substr(0, slash);
        files.exe = running_exe;
        files.new_exe = files.dir + L"\\hsm-agent.new.exe";
        files.old_exe = files.dir + L"\\hsm-agent.old.exe";
        return files;
    }

    UpdateFiles CurrentUpdateFiles()
    {
        return UpdateFilesFor(CurrentExePath());
    }

    std::wstring NewExePath()
    {
        return CurrentUpdateFiles().new_exe;
    }

    std::wstring OldExePath()
    {
        return CurrentUpdateFiles().old_exe;
    }

    bool RemoveUpdateFile(const std::wstring& path)
    {
        // One call, and no look first: nothing there answers the delete with "not found".
        return DeleteFileW(path.c_str()) != FALSE;
    }

    bool IsFile(const std::wstring& path)
    {
        const DWORD attributes = GetFileAttributesW(path.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    namespace
    {
        // What `path` opens to, links followed: its volume and file id. False when it cannot be
        // opened or read, or carries no file id (a file system may leave it empty: such a file is
        // not known to be the same as another).
        bool IdentityOf(const std::wstring& path, DWORD open_flags, BY_HANDLE_FILE_INFORMATION& info)
        {
            // Attributes only, sharing everything: this does not disturb a running service binary.
            HANDLE file = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                      nullptr, OPEN_EXISTING, open_flags, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return false;
            info = {};
            const BOOL read = GetFileInformationByHandle(file, &info) && (info.nFileIndexHigh != 0 || info.nFileIndexLow != 0);
            CloseHandle(file);
            return read != FALSE;
        }

        bool FileIdentityOf(const std::wstring& path, BY_HANDLE_FILE_INFORMATION& info)
        {
            return IdentityOf(path, FILE_ATTRIBUTE_NORMAL, info);
        }

        // A folder opens as one with FILE_FLAG_BACKUP_SEMANTICS; a junction in the path is followed,
        // as every open follows it.
        bool DirectoryIdentityOf(const std::wstring& path, BY_HANDLE_FILE_INFORMATION& info)
        {
            return IdentityOf(path, FILE_FLAG_BACKUP_SEMANTICS, info);
        }

        bool SameIdentity(const BY_HANDLE_FILE_INFORMATION& a, const BY_HANDLE_FILE_INFORMATION& b)
        {
            return a.dwVolumeSerialNumber == b.dwVolumeSerialNumber && a.nFileIndexHigh == b.nFileIndexHigh && a.nFileIndexLow == b.nFileIndexLow;
        }

        // The name the directory holds for `path`: the long one, whatever the case or the short
        // spelling of the path. False when there is no such entry.
        bool EntryName(const std::wstring& path, std::wstring& name)
        {
            WIN32_FIND_DATAW found = {};
            const HANDLE search = FindFirstFileW(path.c_str(), &found);
            if (search == INVALID_HANDLE_VALUE)
                return false;
            FindClose(search);
            name = found.cFileName;
            return true;
        }

        bool SameDirectory(const std::wstring& a, const std::wstring& b)
        {
            BY_HANDLE_FILE_INFORMATION info[2] = {};
            return DirectoryIdentityOf(a, info[0]) && DirectoryIdentityOf(b, info[1]) && SameIdentity(info[0], info[1]);
        }

        // A path with a drive letter or a UNC server at its start: it names a file wherever the
        // process is, unlike a bare name or one without its drive.
        bool IsFullyQualified(const std::wstring& path)
        {
            if (path.size() >= 2 && path[0] == L'\\' && path[1] == L'\\')
                return true;
            return path.size() >= 3 && iswalpha(static_cast<wint_t>(path[0])) != 0 && path[1] == L':' && (path[2] == L'\\' || path[2] == L'/');
        }

        // ".exe" is added to a name without an extension, by Windows itself.
        std::wstring WithExeExtension(const std::wstring& name)
        {
            const auto last_separator = name.find_last_of(L"\\/:");
            const size_t name_start = last_separator == std::wstring::npos ? 0 : last_separator + 1;
            return name.find(L'.', name_start) == std::wstring::npos ? name + L".exe" : name;
        }

        // The path absolute, with the slashes and the dot segments normalized.
        std::wstring FullPath(const std::wstring& path)
        {
            const DWORD needed = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
            std::wstring full(needed, L'\0');
            const DWORD written = needed == 0 ? 0 : GetFullPathNameW(path.c_str(), needed, full.data(), nullptr);
            if (written == 0 || written >= needed)
                return path;
            full.resize(written);
            return full;
        }
    }

    std::wstring ExeOfServiceBinaryPath(const std::wstring& binary_path)
    {
        if (!binary_path.empty() && binary_path.front() == L'"')
        {
            const auto end = binary_path.find(L'"', 1);
            return WithExeExtension(binary_path.substr(1, end == std::wstring::npos ? std::wstring::npos : end - 1));
        }

        // Unquoted: Windows starts the first piece of the text that names a file, the shortest
        // first — the text up to each space, then the whole text — and a folder does not count.
        // A piece that is not fully qualified is not looked up: it is not this process that finds
        // it. A registration that names no file is handed back as it is.
        size_t cut = binary_path.find(L' ');
        for (;;)
        {
            const std::wstring candidate = WithExeExtension(binary_path.substr(0, cut));
            if (IsFullyQualified(candidate) && IsFile(candidate))
                return candidate;
            if (cut == std::wstring::npos)
                return binary_path;
            cut = binary_path.find(L' ', cut + 1);
        }
    }

    std::wstring DirectoryOfPath(const std::wstring& full_path)
    {
        const std::size_t separator = full_path.find_last_of(L"\\/");
        std::wstring directory = full_path.substr(0, separator);
        // The root of a drive keeps its separator: a bare "C:" is the current directory of the
        // drive, which is another folder for every process.
        if (separator == 2 && full_path[1] == L':')
            directory += L'\\';
        return directory;
    }

    bool SameFile(const std::wstring& a, const std::wstring& b)
    {
        BY_HANDLE_FILE_INFORMATION info[2] = {};
        return FileIdentityOf(a, info[0]) && FileIdentityOf(b, info[1]) && SameIdentity(info[0], info[1]);
    }

    bool IsExe(const std::wstring& registered, const std::wstring& exe)
    {
        // A path that is not fully qualified is found through the search path of the account that
        // runs it, the service's: from here it cannot be known to name the installed exe.
        if (!IsFullyQualified(registered))
            return false;

        // One path is one entry of its directory, whatever the file system says of the file.
        const std::wstring full_registered = FullPath(registered);
        const std::wstring full_exe = FullPath(exe);
        if (_wcsicmp(full_registered.c_str(), full_exe.c_str()) == 0)
            return true;

        // The same file is not enough. --update renames the entry that `exe` names, and a hard link
        // is the same file under another entry (a file symlink: the same file through another
        // entry): renamed, only that entry moves, and a service registered with the other name goes
        // on starting the old binary, under a health gate that passes on it. So the two must be one
        // entry of one directory: the same file, in the same directory — one directory through a
        // junction or under a short name counts — under the name the directory holds.
        std::wstring name[2];
        return SameFile(registered, exe) && SameDirectory(DirectoryOfPath(full_registered), DirectoryOfPath(full_exe)) &&
               EntryName(registered, name[0]) && EntryName(exe, name[1]) && _wcsicmp(name[0].c_str(), name[1].c_str()) == 0;
    }

    bool ServiceBinaryIs(const std::wstring& binary_path, const std::wstring& exe)
    {
        return IsExe(ExeOfServiceBinaryPath(binary_path), exe);
    }
} // namespace hsm::agent
