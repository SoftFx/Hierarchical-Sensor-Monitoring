#pragma once

/// @file
/// @brief What the update commands do with the version the server offers (#2026, #2117).
///
/// Platform-agnostic like the rest of the config library, so the comparison is unit-tested on
/// every CI lane. The commands themselves (`--check-update`, `--update`) are Windows-only.

#include <string>

namespace hsm::agent
{
    /// The oldest version `--update` installs (0.6.8, the first that checks a release signature,
    /// #2117). An agent older than it takes any binary its server serves, so a downgrade to one
    /// followed by an update would be the road back in for whoever took the server over — two
    /// commands per machine. An offered version below it is refused with `--allow-downgrade` as
    /// well; it is installed with the install script of its release, which is a person's own doing.
    /// It moves only with a decision like the one that set it (ADR-0028).
    constexpr const char* kOldestInstallableVersion = "0.6.8";

    /// The outcome of comparing the version the server offers with the running one.
    enum class UpdateVerdict
    {
        UpToDate,   ///< the offered version equals the running one: nothing to change
        Install,    ///< install the offered version: it is newer, or older with the downgrade allowed
        Older,      ///< the offered version is older and the downgrade is not allowed: refuse
        BelowFloor, ///< the offered version is older than `kOldestInstallableVersion`: refuse, whatever the flag
        Unreadable, ///< a version that is not x.y.z: neither newer nor older, refuse
    };

    /// Compare `offered` (what `GET /api/agent/version` says) with `installed` (the running exe's
    /// `HSM_AGENT_VERSION`), major, then minor, then patch. An equal version is up to date; a newer
    /// one is installed; an older one only when `allow_downgrade` is set (`--allow-downgrade`, to
    /// take back a bad release), and never one below `kOldestInstallableVersion`. Both must be x.y.z,
    /// and nothing else but whitespace around it: a pre-release suffix, a leading "v" or a fourth
    /// number is not a version an agent can have, and is refused as one that cannot be read.
    UpdateVerdict JudgeUpdate(const std::string& offered, const std::string& installed, bool allow_downgrade);
} // namespace hsm::agent
