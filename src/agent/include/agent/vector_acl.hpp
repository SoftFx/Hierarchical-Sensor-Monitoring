#pragma once

/// @file
/// @brief Who may do what under `%ProgramData%\HSM` (product logs, #2040, part W2 step 4): the
/// security descriptors the install sets, as SDDL text. Pure builders, so every ACE is unit-tested as
/// text; `vector_state_acl.cpp` applies them through handles.
///
/// Vector runs as the virtual account `NT SERVICE\HsmVector` (ADR-0026 point 18 as amended). Under
/// `%ProgramData%\HSM`:
///
///   HSM, HSM\vector         owner Administrators, protected: SYSTEM + Administrators full, inherited
///                           by everything below. Vector gets nothing here: it passes through with
///                           SeChangeNotifyPrivilege (bypass traverse checking), its only privilege.
///   vector\config, local, incoming, shared
///                           protected: SYSTEM + Administrators full; HsmVector read and execute
///                           (its configuration; the configuration an administrator writes by hand,
///                           #2118 part 8; where it is written before it is moved into config,
///                           #2113: a moved file keeps its ACL; the logins for the `file` secret
///                           backend)
///   vector\data, metrics    protected: SYSTEM + Administrators full; HsmVector modify (read
///                           positions and buffers; its internal metrics)
///   vector\staging, handover, applied.json, anything else
///                           inherited from vector: SYSTEM + Administrators only, nothing for HsmVector
///   HSM\logs                the conventional root of product logs: see `LogsRootSddl`
///   HSM\logs-policy.json    owner Administrators, protected: SYSTEM + Administrators full,
///                           Authenticated Users read; nobody else writes it (`win/policy_file.rs`)
///
/// Principals are SDDL SID strings (`SY`, `BA`, `AU` or `S-1-...`), so the unit tests, unelevated,
/// can stand their own account in for Administrators.

#include <cstdint>
#include <string>
#include <vector>

namespace hsm::agent::vector
{
    /// File rights, as `icacls` and SDDL print them.
    namespace rights
    {
        /// FILE_GENERIC_READ | FILE_GENERIC_EXECUTE: list and read, read attributes and EAs,
        /// traverse and execute, READ_CONTROL, SYNCHRONIZE (`icacls`: RX).
        inline constexpr std::uint32_t kReadExecute = 0x001200A9;
        /// Read and execute + write, append, write attributes and EAs, DELETE (`icacls`: M).
        inline constexpr std::uint32_t kModify = 0x001301BF;
        /// FILE_ADD_SUBDIRECTORY (`icacls`: AD).
        inline constexpr std::uint32_t kAddSubdirectory = 0x00000004;
        /// FILE_TRAVERSE | FILE_READ_ATTRIBUTES | SYNCHRONIZE (`icacls`: X,RA,S): pass through a folder and
        /// read its attributes, not list it.
        inline constexpr std::uint32_t kPassThrough = 0x001000A0;
    } // namespace rights

    /// The principals of the descriptors.
    struct AclPrincipals
    {
        /// The owner of everything the install creates.
        std::string owner = "BA";
        /// Full control everywhere.
        std::vector<std::string> full = { "SY", "BA" };
        /// `NT SERVICE\HsmVector` (`ServiceSidString`). Empty: no ACE for it anywhere (the
        /// uninstall, which takes the grants back).
        std::string vector;
        /// Who may create application folders in `HSM\logs` (owner decision 3, 2026-12-05: any local
        /// account).
        std::string users = "AU";
    };

    /// What a folder directly under `HSM\vector` is for Vector.
    enum class StateZone
    {
        /// Nothing for Vector: staging, handover, applied.json and anything unknown.
        Private,
        /// Vector reads: config, local (#2118 part 8), incoming (a file moved from it into config keeps
        /// its ACL), shared.
        Read,
        /// Vector writes: data, metrics.
        Write,
    };

    /// The zone of an entry named `name` directly under `HSM\vector` (compared without case, as NTFS
    /// does). Everything below it is in the same zone.
    StateZone ZoneOf(const std::wstring& name);

    /// The folders the install creates under `HSM\vector`, each with its final security:
    /// config, local, incoming, shared, data, metrics, staging, handover.
    const std::vector<std::wstring>& StateFolders();

    /// `HSM`: "O:<owner>D:PAI(A;OICI;FA;;;<full>)...".
    std::string StateRootSddl(const AclPrincipals& who);

    /// `HSM\vector`: the same plus `(A;;0x1200a9;;;<vector>)`, read and execute on the folder itself and
    /// nothing inherited (no entry in it gets it; `applied.json` stays SYSTEM + Administrators only).
    /// Vector does not start without it: it expands its `--config-dir` as a glob (config/loading), which
    /// opens every folder on the way, and the grants on its own folders do not reach their parent. Found
    /// by the CI smoke: 1067 as the account; modify or read-and-execute on this folder alone let it run,
    /// list and read attributes without the rest did not.
    std::string StateDirSddl(const AclPrincipals& who);

    /// A zone folder itself (`config`, `data`, ...). Read and Write: protected, the full principals
    /// and Vector's ACE explicit and inheritable. Private, or without a Vector SID: inherited from
    /// `vector` like any other entry.
    std::string ZoneFolderSddl(StateZone zone, const AclPrincipals& who);

    /// An entry below a zone folder: the zone folder's inheritable ACEs, inherited (`ID`).
    std::string ZoneEntrySddl(StateZone zone, const AclPrincipals& who, bool is_dir);

    /// `HSM\logs`, protected, owner Administrators:
    ///   (D;;AD;;;<vector>)            Vector may not create folders here (it is an Authenticated
    ///                                 User too, and its configuration comes from the server)
    ///   (A;OICI;FA;;;<full>)          SYSTEM and Administrators, everything below
    ///   (A;;0x1200ad;;;AU)            any local account: read this folder and create a subfolder in
    ///                                 it; not inherited, so it gives nothing inside another
    ///                                 account's folder
    ///   (A;OICIIO;FA;;;CO)            the creator of a folder or file below gets full control of it
    ///   (A;OICI;0x1200a9;;;<vector>)  Vector reads and traverses everything below
    /// Without a Vector SID, no Vector ACEs.
    std::string LogsRootSddl(const AclPrincipals& who);

    /// `HSM\logs-policy.json`: "O:<owner>D:P(A;;FA;;;<full>)...(A;;FR;;;<users>)".
    std::string PolicyFileSddl(const AclPrincipals& who);

    /// A read root outside `HSM\logs` (`hsm-agent --allow-logs-folder`, #2118 part 7), as SDDL ACEs added to
    /// the DACLs the folders already have (nothing else in them changes):
    ///   the folder              (A;OICI;0x1200a9;;;<vector>)  Vector reads and traverses everything below,
    ///                                                         files created later included
    ///   each folder above it,   (A;;0x1000a0;;;<vector>)      pass through and read the attributes of that
    ///   up to the drive's root                                folder alone, not list it: Vector expands every
    ///   (not the root itself)                                 `include` as a glob, which reads the attributes
    ///                                                         of each named folder of the way (bypass traverse
    ///                                                         checking does not cover that: a folder whose
    ///                                                         DACL and whose parent's give nothing stops it),
    ///                                                         and HsmVector sees no sibling folder's name
    /// The drive's root keeps its DACL: Windows gives Users, which the virtual account is one of, read of it.
    std::string ReadRootAce(const std::string& vector);
    std::string ReadRootParentAce(const std::string& vector);

    /// The SID of a service's virtual account, `NT SERVICE\<name>` (S-1-5-80-...), as `sc showsid`
    /// prints it. Empty on failure (Windows only: `RtlCreateServiceSid`).
    std::string ServiceSidString(const std::wstring& service_name);

    /// The policy file the install writes when there is none: the Windows defaults of
    /// `hsm-linux-probe-logs/src/policy.rs` written out, the roots being `<program_data>\HSM\logs`.
    /// No sink host and no Event Log channel (owner decision 7, 2026-12-05): nothing is shipped until
    /// an administrator names the log store.
    std::string WindowsPolicyExample(const std::wstring& program_data);
} // namespace hsm::agent::vector
