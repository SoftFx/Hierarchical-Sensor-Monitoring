#pragma once

/// @file
/// @brief `hsm-agent --allow-logs-folder <folder>` (#2118 part 7): the one action by which the host's
/// administrator allows Vector to read a folder of product logs on this host. Windows-only.
///
/// Before it, allowing a folder took two steps: adding it to `readRoots` of `%ProgramData%\HSM\logs-policy.json`
/// and granting `NT SERVICE\HsmVector` read of it. Now:
///   1. the policy is edited by the shared Rust core (`hsm_logs_allow_read_root`, the edit the Linux agent's
///      `--allow-folder` makes): a folder a root already covers changes nothing; a folder that cannot be a root
///      (not absolute, a short 8.3 name, the agent's own folders) is refused;
///   2. Vector's read is granted (`GrantVectorRead`): inheritable on the folder, pass-through (not listing) on
///      each folder above it, each through the handle it was checked by; a missing folder, a file or a junction
///      on the way is refused before anything changes;
///   3. the policy file is replaced with its security (`ReplacePolicyFile`). The agent reads it again on its
///      next pass (every 30 s), so nothing is restarted.
/// The server never runs it and cannot: it is a command for an elevated prompt on the host.

#include "agent/vector_state_acl.hpp"

#include <filesystem>
#include <string>
#include <vector>

namespace hsm::agent::vector
{
    struct AllowLogsFolderOptions
    {
        /// `%ProgramData%` (`ProgramDataDir()`): the policy file is `<it>\HSM\logs-policy.json`.
        std::filesystem::path program_data;
        /// The owner and principals of the policy file and Vector's SID (the unit tests stand their own in).
        StateHardening how;
        /// Folders at or above it keep their DACL (empty: only the drive's root does); the unit tests pass a
        /// scratch folder.
        std::filesystem::path stop_at;
    };

    /// Allow `folder` (UTF-16, as typed). Returns false with the reason; `out` gets what was done, one line each.
    bool AllowLogsFolder(const std::wstring& folder, const AllowLogsFolderOptions& options, std::vector<std::string>& out,
                         std::string& error);

    /// `hsm-agent --allow-system-log`: the administrator allows Vector to read the computer's own log, the Event
    /// Log channels System and Application. They are added to `eventLogChannels` of the same policy file
    /// (`hsm_logs_allow_system_log`), nothing else changes: both channels are readable by every service.
    bool AllowSystemLog(const AllowLogsFolderOptions& options, std::vector<std::string>& out, std::string& error);
} // namespace hsm::agent::vector
