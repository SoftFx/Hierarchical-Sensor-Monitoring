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
///   - A pre-existing `HSM`, `HSM\vector` or anything inside `vector` that is a reparse point
///     (junction, symbolic link, mount point) is refused, at every level, and nothing is followed.
///   - A pre-existing one owned by anyone but SYSTEM or Administrators is refused: something other
///     than the agent or an administrator created it and may have written a configuration or kept a
///     handle; the administrator inspects and deletes it. Content an administrator wrote is kept.
///   - Then `HSM` and `vector` get the owner and protected DACL above, and every entry inside
///     `vector` the owner Administrators and only the ACEs it inherits from it (explicit ACEs go).
///
/// Every check and change goes through a handle opened on the entry itself
/// (FILE_FLAG_OPEN_REPARSE_POINT), and the DACLs are written without the automatic propagation of
/// SetNamedSecurityInfo, which would walk the tree by name before it is checked.

#include <filesystem>
#include <functional>
#include <string>

namespace hsm::agent::vector
{
    struct StateHardening
    {
        /// Whether `owner_sid` (a PSID) may own `path`. Empty: SYSTEM or Administrators only. The unit
        /// tests, unelevated, pass their own.
        std::function<bool(const std::filesystem::path& path, void* owner_sid)> trusted_owner;
        /// false: only the checks, nothing created with a security descriptor and nothing changed
        /// (setting the owner to Administrators needs an elevated process).
        bool apply = true;
    };

    /// Harden `state_dir` and its parent as described above. Returns false, with the reason, when the
    /// directory must not be used.
    bool HardenVectorState(const std::filesystem::path& state_dir, std::string& error);
    bool HardenVectorState(const std::filesystem::path& state_dir, const StateHardening& how, std::string& error);
} // namespace hsm::agent::vector
