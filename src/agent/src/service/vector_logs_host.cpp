// The hsm_logs_host_t callbacks (product logs, #2040, part W2 step 4): see vector_logs_host.hpp.

#include "agent/vector_logs_host.hpp"

#include <cstring>
#include <exception>
#include <thread>

namespace hsm::agent::vector
{
    static_assert(HSM_LOGS_START_AUTOMATIC == 0 && HSM_LOGS_START_MANUAL == 1 && HSM_LOGS_START_DISABLED == 2,
                  "hsm_agent_logs.h start types");

    namespace
    {
        LogsHostContext& Of(void* context) { return *static_cast<LogsHostContext*>(context); }

        // The reason into the caller's buffer, cut to fit, always NUL-terminated.
        int32_t Fail(const std::string& reason, char* error, size_t error_size)
        {
            if (error != nullptr && error_size > 0)
            {
                const size_t n = reason.size() < error_size - 1 ? reason.size() : error_size - 1;
                std::memcpy(error, reason.data(), n);
                error[n] = '\0';
            }
            return 1;
        }

        // Runs `body` (which returns an empty string on success, else the reason); nothing escapes.
        template <typename Body>
        int32_t Guarded(Body&& body, char* error, size_t error_size)
        {
            try
            {
                const std::string reason = body();
                return reason.empty() ? 0 : Fail(reason, error, error_size);
            }
            catch (const std::exception& e)
            {
                return Fail(std::string("unexpected error: ") + e.what(), error, error_size);
            }
            catch (...)
            {
                return Fail("unexpected error", error, error_size);
            }
        }

        std::chrono::steady_clock::time_point Now(LogsHostContext& ctx)
        {
            return ctx.now ? ctx.now() : std::chrono::steady_clock::now();
        }

        void Sleep(LogsHostContext& ctx, std::chrono::milliseconds duration)
        {
            if (ctx.sleep)
                ctx.sleep(duration);
            else
                std::this_thread::sleep_for(duration);
        }

        std::string StartAndWait(LogsHostContext& ctx)
        {
            ServiceState state;
            std::string error;
            if (!ctx.scm.Query(ctx.service_name, state, error))
                return error;
            if (!state.exists)
                return "the service is not installed";
            if (state.start_type == StartType::Disabled)
                return "the service is disabled (an administrator's choice): not started";
            if (!ctx.scm.Start(ctx.service_name, error))
                return error;
            const auto deadline = Now(ctx) + ctx.start_timeout;
            for (;;)
            {
                if (!ctx.scm.Query(ctx.service_name, state, error))
                    return error;
                if (state.current_state == service_state::kRunning)
                    return {};
                if (!state.exists || state.current_state == service_state::kStopped)
                    return "the service stopped again right after its start (see the System event log)";
                if (Now(ctx) >= deadline)
                    return "the service did not reach the running state within " +
                           std::to_string(ctx.start_timeout.count() / 1000) + " s";
                Sleep(ctx, std::chrono::milliseconds(250));
            }
        }

        std::string StopNow(LogsHostContext& ctx)
        {
            std::string error;
            return ctx.scm.Stop(ctx.service_name, ctx.stop_timeout, error) ? std::string() : error;
        }

        int32_t QueryState(void* context, hsm_logs_service_state_t* out, char* error, size_t error_size)
        {
            return Guarded(
                [&]() -> std::string {
                    if (out == nullptr)
                        return "no state to fill";
                    ServiceState state;
                    std::string reason;
                    if (!Of(context).scm.Query(Of(context).service_name, state, reason))
                        return reason;
                    out->exists = state.exists ? 1 : 0;
                    out->running = state.exists && state.running ? 1 : 0;
                    out->start_type = state.start_type == StartType::Automatic ? HSM_LOGS_START_AUTOMATIC
                                      : state.start_type == StartType::Disabled ? HSM_LOGS_START_DISABLED
                                                                                 : HSM_LOGS_START_MANUAL;
                    return {};
                },
                error, error_size);
        }

        int32_t Start(void* context, char* error, size_t error_size)
        {
            return Guarded([&] { return StartAndWait(Of(context)); }, error, error_size);
        }

        int32_t Stop(void* context, char* error, size_t error_size)
        {
            return Guarded([&] { return StopNow(Of(context)); }, error, error_size);
        }

        int32_t SetStart(void* context, int32_t start_type, char* error, size_t error_size)
        {
            return Guarded(
                [&]() -> std::string {
                    StartType type;
                    if (start_type == HSM_LOGS_START_AUTOMATIC)
                        type = StartType::Automatic;
                    else if (start_type == HSM_LOGS_START_MANUAL)
                        type = StartType::Manual;
                    else
                        return "start type " + std::to_string(start_type) + " refused: the agent sets only automatic or manual";
                    std::string reason;
                    return Of(context).scm.SetStartType(Of(context).service_name, type, reason) ? std::string() : reason;
                },
                error, error_size);
        }

        int32_t Restart(void* context, char* error, size_t error_size)
        {
            return Guarded(
                [&]() -> std::string {
                    const std::string stopped = StopNow(Of(context));
                    return stopped.empty() ? StartAndWait(Of(context)) : stopped;
                },
                error, error_size);
        }
    } // namespace

    hsm_logs_host_t MakeLogsHost(LogsHostContext& context)
    {
        hsm_logs_host_t host{};
        host.context = &context;
        host.query_state = &QueryState;
        host.start = &Start;
        host.stop = &Stop;
        host.set_start_type = &SetStart;
        host.restart = &Restart;
        return host;
    }
} // namespace hsm::agent::vector
