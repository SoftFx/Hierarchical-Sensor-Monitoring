#pragma once

/// @file
/// @brief Exit codes of `hsm-agent --install` / `--uninstall`, which the install scripts act on.

namespace hsm::agent
{
    /// The agent's own service step succeeded (installed or removed) and the Vector step failed. The
    /// install scripts start HSMAgent anyway, report the Vector failure and exit with this code:
    /// metrics must not stop because the log shipper could not be installed.
    constexpr int kExitVectorStepFailed = 3;

    /// Exit code of `--install` / `--uninstall` from its two steps: a failure of the agent's own
    /// service step is returned as is (1); otherwise a failed Vector step is `kExitVectorStepFailed`.
    constexpr int AgentAndVectorExitCode(int service_rc, bool vector_ok)
    {
        return service_rc != 0 ? service_rc : (vector_ok ? 0 : kExitVectorStepFailed);
    }
} // namespace hsm::agent
