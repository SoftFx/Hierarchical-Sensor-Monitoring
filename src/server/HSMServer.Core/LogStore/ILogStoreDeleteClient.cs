using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.ProductLogs;

namespace HSMServer.Core.LogStore
{
    /// <summary>
    /// Deletion of lines by filter (#2043, step 8.7, D4): the /delete endpoints of a VictoriaLogs instance, which needs
    /// <c>-delete.enable</c>. Sent to the class's read address (for the bundled store the instance inside the compose
    /// network; HSM's Caddy keeps <c>/logs/&lt;class&gt;/delete/*</c> at 404) with the target's delete login. As verified on
    /// v1.55.0: a task is scoped by the tenant headers it is started with, but the list and the stop are not (the store
    /// lists every tenant's tasks and stops any id), so the caller checks a task belongs to it before stopping it. The
    /// store's own messages are not answered on: they quote the filter.
    /// </summary>
    public interface ILogStoreDeleteClient
    {
        /// <summary>POST /delete/run_task with the filter, in the target's tenant: the id of the task the store started.</summary>
        Task<LogStoreResult<string>> StartDeleteAsync(LogStoreTarget target, string filter, CancellationToken token);

        /// <summary>GET /delete/active_tasks: the tasks the instance runs, of every tenant. A finished task is not listed.</summary>
        Task<LogStoreResult<IReadOnlyList<LogStoreDeleteTask>>> GetDeleteTasksAsync(LogStoreTarget target, CancellationToken token);

        /// <summary>POST /delete/stop_task?task_id=: the store answers ok for any id, running or not.</summary>
        Task<LogStoreResult<bool>> StopDeleteAsync(LogStoreTarget target, string taskId, CancellationToken token);
    }


    /// <summary>A task of an instance: its id, the tenants it deletes in, its filter as the store normalized it, and its start.</summary>
    public sealed record LogStoreDeleteTask(string TaskId, IReadOnlyList<LogTenant> Tenants, string Filter, DateTime? StartedAt);
}
