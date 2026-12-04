#pragma once

/// @file
/// @brief The update commands of hsm-agent: `--check-update` and `--update` (#2026).
///
/// An administrator runs them on the machine. The running agent never polls the server and never
/// replaces its own binary; the binary comes from the agent's own server (`GET /api/agent/exe`).
/// Both run as the installed exe and refuse any other copy (exit 1): the version they compare is
/// the one built into the exe that runs them, and the previous binary stays in place for a
/// rollback only when that exe is the installed one.

#include <string>

namespace hsm::agent
{
    // Exit codes of the two commands, apart from the agent's usual 1 (error), so that a script or
    // an orchestrator can tell the outcomes apart.
    constexpr int kUpdateOfferedNewerExitCode = 10; ///< --check-update: the server offers a newer version
    constexpr int kUpdateOfferedOlderExitCode = 11; ///< an older version (--update needs --allow-downgrade)
    constexpr int kUpdateRolledBackExitCode = 2;    ///< --update: the new version did not pass the health gate (it did
                                                    ///< not start, or did not reach RUNNING in 30 s), was rolled back,
                                                    ///< and the previous version runs again when it ran before

    /// `--check-update`: fetch `GET /api/agent/version` with the server of `config_path`, print the
    /// installed and the offered version, change nothing. Exit codes: 0 up to date, 10 the server
    /// offers a newer version, 11 an older one, 1 error (not elevated, service not installed, config
    /// or server unreachable).
    int RunCheckUpdate(const std::wstring& config_path);

    /// `--update`: the same comparison, then — for a newer version, or any version with
    /// `allow_downgrade` — download the binary, verify its SHA-256, stop the HSMAgent service, swap
    /// the binaries, start the service and wait for it to reach RUNNING (rolling back when it does
    /// not). It replaces `%ProgramFiles%\HSM Agent\hsm-agent.exe` and refuses (exit 1, nothing
    /// changed) when the service is registered with another binary: the service would go on
    /// running that one, or when its start type is disabled: the gate could not start it. A service
    /// that was stopped before the update is stopped again once the gate is passed. The server's
    /// certificate is verified whatever the config says (the binary
    /// runs as SYSTEM, and its SHA-256 comes over the same connection); `allow_untrusted`, the
    /// `--allow-untrusted` flag, accepts a certificate that is not trusted for this one update.
    /// Exit codes: 0 updated or already up to date, 11 the server offers an older version and
    /// `--allow-downgrade` was not given, 2 the new version did not pass the health gate and was
    /// rolled back, 1 any other error, the agent untouched. A rollback that could not put the
    /// previous binary back is 1 too: the new one is then left in place. So is an outcome in which
    /// the previous version does not run in the end (the new one would not stop, or the previous one
    /// would not start): 2 promises that the machine is as it was.
    int RunUpdate(const std::wstring& config_path, bool allow_downgrade, bool allow_untrusted);

    /// Entry point of the `--restart-service` detached helper. Waits up to 60 s for the HSMAgent
    /// service to reach STOPPED, then StartService()s it again. There is NO binary swap — it just
    /// bounces the service so an on-disk config change (a sensor-group enable/disable directive,
    /// #1198) takes effect, since the collector's sensor set is built once at Start. Returns 0 on
    /// success, non-zero on any failure.
    int RunRestartService();

    /// Spawn THIS exe as a detached `--restart-service` helper. The running service calls this right
    /// before RequestStop()ing: the helper outlives the service process, waits for it to stop, then
    /// starts it back up — a graceful (exit-0) stop is NOT auto-restarted by the SCM. Returns false
    /// if the child process could not be created.
    bool SpawnRestartService();
} // namespace hsm::agent
