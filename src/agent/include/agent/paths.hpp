#pragma once

/// @file
/// @brief Well-known agent paths (data under %ProgramData%, install files next to the running exe)
/// and a UTF-8 wide-path file reader.

#include <string>
#include <vector>

namespace hsm::agent
{
    // --- Data / config paths (%ProgramData%) -------------------------------------------------------

    /// The ProgramData known folder (`SHGetKnownFolderPath(FOLDERID_ProgramData)`), not the
    /// `ProgramData` environment variable, which the environment of an elevated caller may redirect to
    /// a folder a user controls. `C:\ProgramData` only if the shell cannot answer.
    std::wstring ProgramDataDir();

    /// Unit tests only: make `ProgramDataDir()` answer `dir` (empty: the known folder again), so the
    /// tests drive the real directory code against a scratch folder.
    void OverrideProgramDataDirForTests(const std::wstring& dir);

    /// `%ProgramData%\HSM Agent`.
    std::wstring ProgramDataAgentDir();

    /// `%ProgramData%\HSM Agent\config.json` — the default config location.
    std::wstring DefaultConfigPath();

    /// `%ProgramData%\HSM Agent\logs`: the agent's own log, the folder it reports to the server.
    std::wstring LogDir();

    /// `%ProgramData%\HSM Agent\logs\hsm-agent.log`.
    std::wstring LogFilePath();

    /// Create the agent data dir + its `logs` subdir if missing, and (re)apply the protected
    /// SYSTEM + Administrators DACL to both (#1279, `ApplyAgentDirectoryDacl`), with the agent's Vector
    /// reading `logs` and nothing else of them. Runs on every start, so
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

    // --- Install paths — used by --update (#2026) ---------------------------------------------------
    //
    // The install directory is the directory of the RUNNING exe, never %ProgramFiles% (#1812): a
    // service installed elsewhere (e.g. a 64-bit exe under "Program Files (x86)", whose process sees
    // the other folder as %ProgramFiles%) stages, swaps, rolls back and cleans up in its own folder.
    // Both commands run as the service's own exe, and refuse any other (IsExe), so the
    // files they touch are the service's.

    /// Full path of the running executable (GetModuleFileNameW), or empty on failure.
    std::wstring CurrentExePath();

    /// The files one update touches. All empty when the install directory is unknown; callers
    /// treat that as "cannot update".
    struct UpdateFiles
    {
        std::wstring dir;     ///< the install directory: the directory of the running exe
        std::wstring exe;     ///< the active binary: the running exe itself
        std::wstring new_exe; ///< `<dir>\hsm-agent.new.exe`: the verified download, staged before the swap
        std::wstring old_exe; ///< `<dir>\hsm-agent.old.exe`: the previous binary, the rollback target
    };

    /// The update files for an agent whose exe is `running_exe` (a full path). Pure.
    UpdateFiles UpdateFilesFor(const std::wstring& running_exe);

    /// `UpdateFilesFor(CurrentExePath())`.
    UpdateFiles CurrentUpdateFiles();

    /// `<dir of the running exe>\hsm-agent.new.exe`.
    std::wstring NewExePath();

    /// `<dir of the running exe>\hsm-agent.old.exe`; removed at the next start of the agent, once
    /// it reports RUNNING.
    std::wstring OldExePath();

    /// Removes the file at `path` when there is one. False when there is none, and when the file is
    /// in use: `--update` holds its staged file without sharing until the service has stopped, and a
    /// delete that cannot open the file leaves it where it is. It does not wait for the file. What a
    /// start of the agent removes of an update's files goes through it: the staged `hsm-agent.new.exe`
    /// as the run begins, and `hsm-agent.old.exe`, the rollback target, only once the run has
    /// reported RUNNING (`AgentRuntime::Run`).
    bool RemoveUpdateFile(const std::wstring& path);

    // --- The binary the HSMAgent service was registered with (#2026) --------------------------------

    /// The exe Windows starts for the binary path the SCM holds for a service. Quoted: what is
    /// between the quotes, the arguments after them dropped. Unquoted: the first piece of the text
    /// that names a file, the shortest first — the text up to each space, then the whole text — and
    /// a folder does not count. `.exe` is added to a name that has no extension, as Windows adds
    /// it. Only a fully qualified piece is looked up: a bare name is found through the search path
    /// of the process that starts the service. A registration that names no file is handed back as
    /// it is.
    std::wstring ExeOfServiceBinaryPath(const std::wstring& binary_path);

    /// The directory of a full path: what precedes its last separator. On the root of a drive the
    /// separator stays (`C:\hsm-agent.exe` → `C:\`): a bare `C:` names the current directory of the
    /// drive, not its root. Pure.
    std::wstring DirectoryOfPath(const std::wstring& full_path);

    /// True when two paths name the same file: the volume and the file id of the opened files
    /// agree, so another spelling of it (a short name, a path through a junction) is not taken for
    /// another file. A hard link and a file symlink are the same file too: see `IsExe` for what
    /// tells them apart. False when either path cannot be opened, or carries no file id.
    bool SameFile(const std::wstring& a, const std::wstring& b);

    /// True when `registered` and `exe` are one entry of one directory — what a rename of `exe`
    /// moves: the same fully qualified path, or the same file (`SameFile`) in the same directory
    /// under the name the directory holds. Another spelling of the installed exe counts (a short
    /// name, a path through a junction). A hard link, or a file symlink to it, does not: the same
    /// file under another entry, which a rename of the one leaves where it was. A path that is not
    /// fully qualified is never taken for `exe`: it is found through the search path of the account
    /// that starts it.
    bool IsExe(const std::wstring& registered, const std::wstring& exe);

    /// True when the service registered with `binary_path` is started from `exe`: the exe of the
    /// registration (`ExeOfServiceBinaryPath`) is `exe` (`IsExe`).
    bool ServiceBinaryIs(const std::wstring& binary_path, const std::wstring& exe);
} // namespace hsm::agent
