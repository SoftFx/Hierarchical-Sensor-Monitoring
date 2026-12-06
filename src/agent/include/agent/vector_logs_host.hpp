#pragma once

/// @file
/// @brief The agent's side of `hsm_logs_host_t` (product logs, #2040, part W2 step 4): the SCM
/// callbacks the shared Rust layer (`hsm_agent_logs.h`, `win/service.rs`) calls during a pass to query,
/// start, stop, restart HsmVector and set its start type. They run on the pass's thread, through the
/// same `ServiceManager` as the install, and never throw (rule #6): every failure is a non-zero return
/// with its reason in the error buffer.

#include "agent/vector_service.hpp"

#include "hsm_agent_logs.h"

#include <chrono>
#include <functional>
#include <string>

namespace hsm::agent::vector
{
    /// What the callbacks act on. Must outlive every pass of the handle it is given to.
    struct LogsHostContext
    {
        ServiceManager& scm;
        std::wstring service_name = kServiceName;
        /// A stop waits this long (Vector drains for up to 60 s).
        std::chrono::milliseconds stop_timeout{ 75000 };
        /// A start waits this long for SERVICE_RUNNING.
        std::chrono::milliseconds start_timeout{ 30000 };
        /// The clock and sleep of the start wait (a unit-test seam); empty: the real ones.
        std::function<std::chrono::steady_clock::time_point()> now;
        std::function<void(std::chrono::milliseconds)> sleep;
    };

    /// The callbacks over `context` (`hsm_logs_host_t::context` points at it):
    ///   query_state     the service's existence, whether it runs (a pending state counts) and its
    ///                   start type; a missing service is success with `exists` 0
    ///   start           StartService, then wait until it reports SERVICE_RUNNING; a service that stops
    ///                   again, or a disabled one, is a failure
    ///   stop            stop and wait until its process exited (`StopAndWait`)
    ///   set_start_type  automatic or manual; HSM_LOGS_START_DISABLED is refused (the agent never
    ///                   disables Vector: that is an administrator's choice)
    ///   restart         stop, wait, start, wait
    hsm_logs_host_t MakeLogsHost(LogsHostContext& context);
} // namespace hsm::agent::vector
