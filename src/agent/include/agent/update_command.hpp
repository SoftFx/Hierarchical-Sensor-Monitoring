#pragma once

/// @file
/// @brief The update commands of hsm-agent: `--check-update` and `--update` (#2026).
///
/// An administrator runs them on the machine. The running agent never polls the server and never
/// replaces its own binary; the binary comes from the agent's own server (`GET /api/agent/exe`).
/// Both run as the installed exe — the binary the `HSMAgent` service is registered with, wherever
/// the agent is installed — and refuse any other copy (exit 1): the version they compare is the one
/// built into the exe that runs them, and only that exe can swap the binary the service runs.
///
/// The stop / swap / start / health gate / rollback of `--update` is `apply_update.hpp`.

#include <string>

namespace hsm::agent
{
    /// `--check-update`: fetch `GET /api/agent/version` with the server of `config_path`, print the
    /// installed and the offered version, change nothing. Exit codes: 0 up to date, 10 the server
    /// offers a newer version, 11 an older one, 1 error (not elevated, service not installed or not
    /// this exe, config or server unreachable).
    int RunCheckUpdate(const std::wstring& config_path);

    /// `--update`: the same comparison, then — for a newer version, or any version with
    /// `allow_downgrade` — download the binary, verify its SHA-256, and hand it to
    /// `ApplyStagedUpdate` (`apply_update.hpp`): the service is stopped, the binaries swapped, the
    /// service started and gated, and the previous binary put back when the new version does not
    /// come up. One at a time on a machine (`UpdateLock`, a file of the data directory held open
    /// until the command ends, taken after the checks that say what to do — they change nothing):
    /// a second run, while one is going on, is refused with exit 1 before anything is changed. A
    /// service whose start type is disabled is refused (exit 1, nothing changed) before
    /// anything is downloaded: the gate could not start it. The server's certificate is verified
    /// whatever the config says (the binary runs as SYSTEM, and its SHA-256 comes over the same
    /// connection); `allow_untrusted`, the `--allow-untrusted` flag, accepts a certificate that is
    /// not trusted for this one update. Exit codes: 0 updated or already up to date, 11 the server
    /// offers an older version and `--allow-downgrade` was not given, 2 the new version did not pass
    /// the health gate and was rolled back, 1 any other error, the agent untouched.
    int RunUpdate(const std::wstring& config_path, bool allow_downgrade, bool allow_untrusted);
} // namespace hsm::agent
