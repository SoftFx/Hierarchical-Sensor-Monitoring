#pragma once

/// @file
/// @brief Makes `%ProgramData%\HSM\vector`, the state directory of the agent's Vector (#2040), the
/// agent's own before anything is written there. Windows-only.
///
/// The directory will hold the configuration Vector runs as LocalSystem (a configuration can run
/// commands) and the log store's write logins, and any user may create folders in %ProgramData%. So:
///
///   - `%ProgramData%\HSM` and `HSM\vector` are created, when missing, with their final security
///     (owner Administrators, a protected DACL of SYSTEM + Administrators full control): there is no
///     moment in which another user could reach into them.
///   - A reparse point (junction, symbolic link, mount point) at `HSM`, `HSM\vector` or anywhere inside
///     is refused, and nothing is followed. So is a file with more than one name (a hard link: securing
///     it would change the security of its other name too).
///   - An entry owned by anyone but SYSTEM or Administrators is refused: something other than the agent
///     or an administrator created it and may have written a configuration.
///   - A DACL that grants anyone else rights is judged by what a handle opened under it could still do,
///     since changing a DACL does not revoke a handle already open:
///       - on `HSM`: any write, add, delete or security right is refused (it is not rebuilt: it is the
///         parent of whatever else lands there);
///       - inside: a folder that lets others only add entries or write attributes (the default
///         %ProgramData% DACL hands that to Users) makes the whole state directory be **rebuilt**: it is
///         moved aside, a new one created with its final security, and every trusted file moved over by
///         handle into new folders, so no handle opened in an old folder reaches the new one; what is
///         left (entries a user added since) stays in `vector.untrusted[.N]`;
///       - a folder that lets others delete, rename or change security, or a file that lets them write
///         its content, is refused: a rebuild could not trust what it would move.
///   - Then `HSM` and `vector` get the owner and protected DACL above, and every entry inside `vector`
///     the owner Administrators and only the ACEs it inherits from it (explicit ACEs go).
///   - An entry that disappears while the tree is walked (Vector, or anyone, deleting or renaming it,
///     including a delete still pending) is skipped; any other failure to open one is an error.
///
/// Every check and change goes through a handle opened on the entry itself
/// (FILE_FLAG_OPEN_REPARSE_POINT), and the DACLs are written without the automatic propagation of
/// SetNamedSecurityInfo, which would walk the tree by name before it is checked.

#include <filesystem>
#include <functional>
#include <string>
#include <vector>

namespace hsm::agent::vector
{
    struct StateHardening
    {
        /// The owner set on everything, a PSID; null: BUILTIN\Administrators. The unit tests,
        /// unelevated, pass their own SID.
        void* owner_sid = nullptr;
        /// The only principals granted access (full control), PSIDs; empty: SYSTEM and Administrators.
        std::vector<void*> granted_sids;
        /// Whether `owner_sid` (a PSID) may own `path`. Empty: one of the granted principals.
        std::function<bool(const std::filesystem::path& path, void* owner_sid)> trusted_owner;
        /// false: only the reparse, owner and hard-link checks, nothing created with a security
        /// descriptor, nothing judged by its DACL and nothing changed (a unit-test mode).
        bool apply = true;
        /// Called before each entry inside the state directory is opened (a unit-test seam).
        std::function<void(const std::filesystem::path& path)> before_open;
    };

    /// Harden `state_dir` and its parent as described above. Returns false, with the reason, when the
    /// directory must not be used.
    bool HardenVectorState(const std::filesystem::path& state_dir, std::string& error);
    bool HardenVectorState(const std::filesystem::path& state_dir, const StateHardening& how, std::string& error);
} // namespace hsm::agent::vector
