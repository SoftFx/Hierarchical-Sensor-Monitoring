#pragma once

/// @file
/// @brief Well-known agent paths under %ProgramData%/%ProgramFiles% and a UTF-8 wide-path file
/// reader.

#include <string>
#include <vector>

namespace hsm::agent
{
    // --- Data / config paths (%ProgramData%) -------------------------------------------------------

    /// `%ProgramData%\HSM Agent`.
    std::wstring ProgramDataAgentDir();

    /// `%ProgramData%\HSM Agent\config.json` — the default config location.
    std::wstring DefaultConfigPath();

    /// `%ProgramData%\HSM Agent\logs\hsm-agent.log`.
    std::wstring LogFilePath();

    /// Create the agent data dir + its `logs` subdir if missing, and (re)apply the protected
    /// SYSTEM + Administrators DACL to both (#1279, `ApplyAgentDirectoryDacl`). Runs on every start, so
    /// an install made before #1279 (data dir inheriting `BUILTIN\Users` read from %ProgramData%) is
    /// tightened on its next service start without touching config.json's contents.
    ///
    /// Best-effort; returns false only when the data dir does not exist afterwards. A failed ACL step
    /// is NOT a hard failure — the service must still read its config and run — but each one is
    /// appended to `acl_errors` (when non-null) for the caller to log at Error level.
    bool EnsureDirectories(std::vector<std::string>* acl_errors = nullptr);

    /// Read a whole text file by wide path into `out` (raw bytes; the config is UTF-8). Returns false
    /// if the file cannot be opened.
    bool ReadTextFileWide(const std::wstring& path, std::string& out);

    /// True when `path` names an existing file. A folder is not one.
    bool IsFile(const std::wstring& path);

    // --- Install paths (%ProgramFiles%) — used by --update (#2026) -----------------------------------

    /// `%ProgramFiles%\HSM Agent` — the directory the install script places the exe in.
    std::wstring ProgramFilesAgentDir();

    /// `%ProgramFiles%\HSM Agent\hsm-agent.exe` — the currently-installed (active) binary.
    std::wstring InstallExePath();

    /// `%ProgramFiles%\HSM Agent\hsm-agent.new.exe` — downloaded update staged here before swap.
    std::wstring NewExePath();

    /// `%ProgramFiles%\HSM Agent\hsm-agent.old.exe` — the previous binary kept until health gate.
    std::wstring OldExePath();

    // --- The binary the HSMAgent service was registered with (#2026) --------------------------------

    /// The exe Windows starts for the binary path the SCM holds for a service. Quoted: what is
    /// between the quotes, the arguments after them dropped. Unquoted: the first piece of the text
    /// that names a file, the shortest first — the text up to each space, then the whole text — and
    /// a folder does not count. `.exe` is added to a name that has no extension, as Windows adds
    /// it. Only a fully qualified piece is looked up: a bare name is found through the search path
    /// of the process that starts the service. A registration that names no file is handed back as
    /// it is.
    std::wstring ExeOfServiceBinaryPath(const std::wstring& binary_path);

    /// True when two paths name the same file: the volume and the file id of the opened files
    /// agree, so another spelling of it (a short name, a link) is not taken for another file.
    /// False when either path cannot be opened, or carries no file id.
    bool SameFile(const std::wstring& a, const std::wstring& b);

    /// True when `registered` is `exe`: the same fully qualified path, or the same file
    /// (`SameFile`). A path that is not fully qualified is never taken for `exe`: it is found
    /// through the search path of the account that starts it.
    bool IsExe(const std::wstring& registered, const std::wstring& exe);

    /// True when the service registered with `binary_path` is started from `exe`: the exe of the
    /// registration (`ExeOfServiceBinaryPath`) is `exe` (`IsExe`).
    bool ServiceBinaryIs(const std::wstring& binary_path, const std::wstring& exe);
} // namespace hsm::agent
