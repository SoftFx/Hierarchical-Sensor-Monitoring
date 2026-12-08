#pragma once

/// @file
/// @brief Makes `%ProgramData%\HSM\vector`, the state directory of the agent's Vector (#2040), the
/// agent's own before anything is written there. Windows-only.
///
/// The directory holds the configuration Vector runs (a configuration can run commands; Vector runs as
/// `NT SERVICE\HsmVector`, the agent that writes it as LocalSystem) and the log store's write logins,
/// and any user may create folders in %ProgramData%. So:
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
///   - Then `HSM` and `vector` get the owner and protected DACL above; the folders Vector uses get
///     their own protected DACLs (vector_acl.hpp: `config` and `shared` readable by HsmVector, `data`
///     and `metrics` modifiable by it, `staging`, `handover` and `applied.json` nothing for it), the
///     missing ones are created with them; every other entry gets the owner Administrators and only
///     the ACEs it inherits (explicit ACEs go).
///   - In `data` and `metrics` an entry HsmVector owns (Vector created it) and HsmVector's ACE are
///     expected; anywhere else they are judged like anyone else's.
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
        /// The service whose virtual account (`NT SERVICE\<name>`) Vector runs as.
        std::wstring vector_service = L"HsmVector";
        /// Its SID, a PSID; null: the one of `vector_service`. The unit tests pass one of their own.
        void* vector_sid = nullptr;
        /// true: the folders Vector uses get its grants, the missing ones created. false (the
        /// uninstall): its grants are taken back and what it owns in `data` given to the owner above.
        bool grant_vector = true;
    };

    /// Harden `state_dir` and its parent as described above. Returns false, with the reason, when the
    /// directory must not be used.
    bool HardenVectorState(const std::filesystem::path& state_dir, std::string& error);
    bool HardenVectorState(const std::filesystem::path& state_dir, const StateHardening& how, std::string& error);

    /// `HSM\logs`, the conventional root of product logs (vector_acl.hpp, `LogsRootSddl`): created with
    /// its security when missing, else its own DACL and owner set again (nothing below it is touched).
    /// A reparse point, a file or a folder owned by anyone but the granted principals is refused. With
    /// `how.grant_vector` false (the uninstall) a missing folder is not created and only the root's DACL
    /// loses HsmVector's ACEs: what is below belongs to the accounts that created it and is never walked
    /// (a walk by name could be redirected by a junction swapped in between two steps). The inherited
    /// copies left below name the SID of a deleted service, which no process holds; `log` says so.
    bool SecureProductLogsRoot(const std::filesystem::path& logs_dir, const StateHardening& how,
                               std::vector<std::string>& log, std::string& error);

    /// `HSM\logs-policy.json`: written with `content` and its security (vector_acl.hpp, `PolicyFileSddl`)
    /// when missing; an existing one keeps its content and gets the owner and DACL again. A reparse
    /// point, a folder, a file with more than one name or one owned by anyone but the granted
    /// principals is refused.
    bool WritePolicyFile(const std::filesystem::path& path, const std::string& content, const StateHardening& how,
                         std::string& error);

    /// `HSM\logs-policy.json` replaced with `content` (`hsm-agent --allow-logs-folder`, #2118 part 7): written
    /// beside it with its security (`PolicyFileSddl`), then moved over it. An existing file is checked as by
    /// `WritePolicyFile` (no reparse point, folder, second name or untrusted owner); a missing one is created.
    bool ReplacePolicyFile(const std::filesystem::path& path, const std::string& content, const StateHardening& how,
                           std::string& error);

    /// Vector's read of a read root outside `HSM\logs` (`hsm-agent --allow-logs-folder`, #2118 part 7; the ACEs
    /// are vector_acl.hpp's `ReadRootAce` and `ReadRootParentAce`), added to what each folder's DACL already
    /// holds: on `folder` inheritable, so what is already below gets it too; on each folder above it, up to the
    /// drive's root or `stop_at` (neither of them changed; the unit tests pass a scratch folder), pass-through of
    /// that folder alone. One handle per folder from the check to the change: every folder is opened as itself
    /// and must be the folder its path names (a missing folder, a file, a reparse point, or a junction, symbolic
    /// link, mount point or substituted drive on the way changes nothing), all before anything changes, and each
    /// ACE is set through its folder's handle. A folder that already has its ACE is left as it is, and `log` says
    /// so. `how.before_open` is called before each folder is opened (a unit-test seam). Vector's SID:
    /// `how.vector_sid`, else the one of `NT SERVICE\<how.vector_service>`.
    bool GrantVectorRead(const std::filesystem::path& folder, const std::filesystem::path& stop_at, const StateHardening& how,
                         std::vector<std::string>& log, std::string& error);

    /// What `--install` does under `%ProgramData%\HSM` before HsmVector is registered or updated:
    /// `HardenVectorState(state_dir)` with the grants of `NT SERVICE\<service>`, `HSM\logs` and the
    /// policy file (`WindowsPolicyExample` of the folder above `HSM`, when there is none).
    bool PrepareVectorState(const std::filesystem::path& state_dir, const std::wstring& service, std::string& error);

    /// What `--uninstall` does once HsmVector is deleted: the grants of `NT SERVICE\<service>` taken
    /// back from what is left of the state directory (`data`) and from `HSM\logs`. Nothing is created.
    bool ReleaseVectorState(const std::filesystem::path& state_dir, const std::wstring& service,
                            std::vector<std::string>& log, std::string& error);
} // namespace hsm::agent::vector
