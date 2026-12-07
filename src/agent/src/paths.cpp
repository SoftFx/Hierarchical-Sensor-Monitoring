// _wgetenv is the simplest portable way to read %ProgramData%; the _s variant adds nothing here.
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

namespace hsm::agent
{
    std::wstring ProgramDataAgentDir()
    {
        const wchar_t* program_data = _wgetenv(L"ProgramData");
        std::wstring base = (program_data != nullptr && program_data[0] != L'\0') ? program_data : L"C:\\ProgramData";
        return base + L"\\HSM Agent";
    }

    std::wstring DefaultConfigPath()
    {
        return ProgramDataAgentDir() + L"\\config.json";
    }

    std::wstring LogFilePath()
    {
        return ProgramDataAgentDir() + L"\\logs\\hsm-agent.log";
    }

    bool EnsureDirectories(std::vector<std::string>* acl_errors)
    {
        const std::wstring dir = ProgramDataAgentDir();
        const std::wstring logs = dir + L"\\logs";

        // Harden on every start, not only when creating: agents installed before #1279 already have a
        // data dir that inherits BUILTIN\Users read from %ProgramData%, and this is what repairs them —
        // the re-propagation tightens the existing config.json and log files in place.
        const auto harden = [acl_errors](const std::wstring& path) {
            std::string error;
            if (!ApplyAgentDirectoryDacl(path, error) && acl_errors != nullptr)
                acl_errors->push_back(error);
        };

        CreateDirectoryW(dir.c_str(), nullptr); // ignore "already exists"

        // A data dir that is a junction / symlink (a non-admin may have pre-created one) is not ours:
        // do not create logs\ through it and do not harden anything behind it. ApplyAgentDirectoryDacl
        // refuses the reparse point and its error is what gets reported.
        const DWORD dir_attributes = GetFileAttributesW(dir.c_str());
        if (dir_attributes != INVALID_FILE_ATTRIBUTES && (dir_attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
        {
            harden(dir);
            return true;
        }

        // Create logs\ before hardening: once the data dir is hardened, a non-elevated console run could
        // no longer create it.
        CreateDirectoryW(logs.c_str(), nullptr);
        harden(dir);
        // logs\ gets the same protected DACL (decision documented in aicontext/features/agent): the
        // log never holds the access key but does carry host / process / service names, and a
        // protected DACL of its own keeps it closed even if the parent's ACL is later loosened by hand.
        harden(logs);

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

    bool IsFile(const std::wstring& path)
    {
        const DWORD attributes = GetFileAttributesW(path.c_str());
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    namespace
    {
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

    bool SameFile(const std::wstring& a, const std::wstring& b)
    {
        BY_HANDLE_FILE_INFORMATION info[2] = {};
        const std::wstring* const paths[2] = { &a, &b };
        for (int i = 0; i < 2; ++i)
        {
            // Attributes only, sharing everything: this does not disturb a running service binary.
            HANDLE file = CreateFileW(paths[i]->c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                      nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return false;

            const BOOL read = GetFileInformationByHandle(file, &info[i]);
            CloseHandle(file);
            if (!read)
                return false;
        }

        // A file index of zero identifies nothing (a file system may leave it empty): such files
        // are not known to be the same.
        const auto identified = [](const BY_HANDLE_FILE_INFORMATION& file) {
            return file.nFileIndexHigh != 0 || file.nFileIndexLow != 0;
        };
        return identified(info[0]) && identified(info[1]) && info[0].dwVolumeSerialNumber == info[1].dwVolumeSerialNumber &&
               info[0].nFileIndexHigh == info[1].nFileIndexHigh && info[0].nFileIndexLow == info[1].nFileIndexLow;
    }

    bool IsExe(const std::wstring& registered, const std::wstring& exe)
    {
        // A path that is not fully qualified is found through the search path of the account that
        // runs it, the service's: from here it cannot be known to name the installed exe.
        return IsFullyQualified(registered) &&
               (_wcsicmp(FullPath(registered).c_str(), FullPath(exe).c_str()) == 0 || SameFile(registered, exe));
    }

    bool ServiceBinaryIs(const std::wstring& binary_path, const std::wstring& exe)
    {
        return IsExe(ExeOfServiceBinaryPath(binary_path), exe);
    }
} // namespace hsm::agent
