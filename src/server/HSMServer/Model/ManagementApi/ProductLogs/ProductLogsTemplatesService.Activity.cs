using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using HSMServer.LogStore;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// What the log store says of the products (#2034, owner 2026-12-27): the errors of the last 24 hours, and of one
    /// product also each module's errors and last line. Asked for apart from the grid and Details, which never wait for
    /// the store.
    /// </summary>
    public sealed record LogActivityDto
    {
        // False: the store did not answer, so nothing below is known (never shown as zero).
        public bool Available { get; init; }

        public IReadOnlyList<LogProductErrorsDto> Products { get; init; } = [];

        // Of the one product asked for; empty for the grid.
        public IReadOnlyList<LogModuleActivityDto> Modules { get; init; } = [];
    }


    // ErrorsUrl: the viewer with exactly these lines; null when HSM shows none (its store is not HSM's own).
    public sealed record LogProductErrorsDto(Guid ProductId, long Errors, string ErrorsUrl);


    // LastLine: null when the store holds no line of the module, or, without LastLineKnown, did not say.
    public sealed record LogModuleActivityDto(string Module, long Errors, string ErrorsUrl, DateTime? LastLine, bool LastLineKnown = true);


    public sealed partial class ProductLogsTemplatesService
    {
        private static readonly TimeSpan Day = LogsUiLinks.ErrorsRange;

        // The names in scope of one query are cut into chunks of at most this many bytes, as the sensors from logs do.
        private const int MaxScopeBytes = 8 * 1024;

        // The page waits this long for the store at most, whatever the number of queries.
        private static readonly TimeSpan ActivityTimeout = TimeSpan.FromSeconds(15);


        /// <summary>The errors of every product whose logs are in use; with a product, its modules too.</summary>
        public async Task<ManagementReadResult<LogActivityDto>> GetActivityAsync(Guid? productId, IProductLogsAccess access, CancellationToken token)
        {
            if (!access.CanRead)
                return ManagementReadResult<LogActivityDto>.Fail(ManagementReadOutcome.Forbidden, message: ProductLogsAdministrationService.NotAdminMessage);

            var view = productId is { } asked ? model.GetProduct(asked).Value : null;

            if (productId is not null && view is null)
                return ManagementReadResult<LogActivityDto>.Fail(ManagementReadOutcome.NotFound);

            var unknown = ManagementReadResult<LogActivityDto>.Ok(new LogActivityDto());

            if (store is null || options is not { IsOn: true })
                return unknown;

            using var limited = CancellationTokenSource.CreateLinkedTokenSource(token);
            limited.CancelAfter(ActivityTimeout);

            try
            {
                var answer = view is not null ? await ProductActivityAsync(view, limited.Token, token) : await GridActivityAsync(limited.Token);

                return answer is null ? unknown : ManagementReadResult<LogActivityDto>.Ok(answer);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return unknown;
            }
        }


        // Null: the store did not answer a query.
        private async Task<LogActivityDto> GridActivityAsync(CancellationToken token)
        {
            var products = model.GetProducts().Select(p => p.ProductId).Where(id => model.GetProduct(id).Value?.Model.HasLogs == true).ToList();
            var counts = products.ToDictionary(id => id, _ => new ErrorCount());
            var owners = new Dictionary<(LogTenant Tenant, string Name), Guid>();

            foreach (var id in products)
                foreach (var (tenant, names) in model.GetReadableNames([id]))
                    foreach (var name in names)
                        owners[(tenant, name)] = id;

            var answered = await ReadAsync(products, target => LogSensorQueries.ErrorsOfNames(target.NameField, Day), (target, row) =>
            {
                if (owners.TryGetValue((TenantOf(target), row.GetValueOrDefault(target.NameField) ?? string.Empty), out var owner))
                    counts[owner].Add(target.ClassName, NumberOf(row));
            }, token);

            return !answered ? null : new LogActivityDto { Available = true, Products = [.. counts.Select(c => ErrorsOf(c.Key, c.Value))] };
        }

        private async Task<LogActivityDto> ProductActivityAsync(ProductLogsView view, CancellationToken token, CancellationToken caller)
        {
            var productId = view.ProductId;

            // The modules Details lists: the template's, and the ones only this product has.
            var expected = ModulesOf(view).Select(m => m.Module).Distinct(StringComparer.Ordinal).ToList();
            var total = new ErrorCount();
            var modules = new Dictionary<string, ModuleActivity>(StringComparer.Ordinal);

            if (!await ReadAsync([productId], _ => LogSensorQueries.ErrorsAndLastOfModules(Day), Add, token))
                return null;

            // A module silent for the day: its last line at any time. Asked for these only, so the store reads their few
            // lines and not everything it keeps.
            var silent = expected.Where(m => !modules.ContainsKey(m)).ToList();

            var silentKnown = silent.Count == 0 || await ReadSilentAsync();

            return new LogActivityDto
            {
                Available = true,
                Products = [ErrorsOf(productId, total)],
                Modules = [.. expected.Union(modules.Keys, StringComparer.Ordinal).Select(name =>
                    // Answered in part (one class of two), a line found may not be the last one.
                    !silentKnown && silent.Contains(name) ? new LogModuleActivityDto(name, 0, null, null, false)
                    : modules.TryGetValue(name, out var m) ? new LogModuleActivityDto(name, m.Errors.Total, ErrorsUrlOf(productId, m.Errors, name), m.LastLine)
                    : new LogModuleActivityDto(name, 0, null, null))],
            };

            // The errors are counted by now: a store that fails or is too slow here leaves only the last lines unknown.
            async Task<bool> ReadSilentAsync()
            {
                try
                {
                    return await ReadAsync([productId], target => LogSensorQueries.LastOfModules(target.StreamFields, silent), Add, token);
                }
                catch (OperationCanceledException) when (!caller.IsCancellationRequested)
                {
                    return false;
                }
            }

            void Add(LogStoreTarget target, IReadOnlyDictionary<string, string> row)
            {
                total.Add(target.ClassName, NumberOf(row));

                if (row.GetValueOrDefault(LogSensorQueries.Module) is not { Length: > 0 } name)
                    return;

                if (!modules.TryGetValue(name, out var module))
                    modules[name] = module = new ModuleActivity();

                module.Errors.Add(target.ClassName, NumberOf(row));

                if (TimeOf(row) is { } time && !(module.LastLine >= time))
                    module.LastLine = time;
            }
        }


        // One query over the products' lines in every class and tenant they are in. False: one was not answered, or was cut
        // (it would count too few).
        private async Task<bool> ReadAsync(IReadOnlyList<Guid> products, Func<LogStoreTarget, string> query,
            Action<LogStoreTarget, IReadOnlyDictionary<string, string>> add, CancellationToken token)
        {
            var readable = model.GetReadableNames(products);

            foreach (var target in options.Targets)
                foreach (var scope in LogSensorQueries.Scopes(target, readable.GetValueOrDefault(TenantOf(target)), MaxScopeBytes))
                {
                    var answer = await store.QueryAsync(target, query(target), scope, LogSensorQueries.RowLimit, ActivityTimeout, token);

                    if (!answer.IsOk || answer.Value.Truncated)
                        return false;

                    foreach (var row in answer.Value.Rows)
                        add(target, row);
                }

            return true;
        }

        private static LogTenant TenantOf(LogStoreTarget target) => new(target.AccountId, target.ProjectId);

        private LogProductErrorsDto ErrorsOf(Guid productId, ErrorCount errors) => new(productId, errors.Total, ErrorsUrlOf(productId, errors, null));

        private string ErrorsUrlOf(Guid productId, ErrorCount errors, string module) =>
            errors.Total == 0 ? null : links?.ForErrors(productId, errors.MainClass, module)?.Url;

        private static long NumberOf(IReadOnlyDictionary<string, string> row) =>
            long.TryParse(row.GetValueOrDefault(LogSensorQueries.Errors), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private static DateTime? TimeOf(IReadOnlyDictionary<string, string> row) =>
            DateTime.TryParse(row.GetValueOrDefault(LogSensorQueries.Last), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time) ? time : null;


        private sealed class ModuleActivity
        {
            public ErrorCount Errors { get; } = new();

            public DateTime? LastLine { get; set; }
        }


        // The errors per storage class: a link opens one class, the one with the most of them.
        private sealed class ErrorCount
        {
            private readonly Dictionary<string, long> _perClass = new(StringComparer.Ordinal);

            public long Total => _perClass.Values.Sum();

            public string MainClass => _perClass.MaxBy(c => c.Value).Key;

            public void Add(string className, long errors) => _perClass[className] = _perClass.GetValueOrDefault(className) + errors;
        }
    }
}
