using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.ProductLogs.Preview;
using HSMServer.Core.ProductLogs.Vrl;
using HSMServer.Folders;
using HSMServer.Model.Authentication;
using HSMServer.Model.ManagementApi.Alerts;
using HSMServer.Model.ManagementApi.ChangeSets;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// The product-logs surface of the management API (#2037): log names, sources and product type of a product, product
    /// types with their rules, the masking rules of all types, folder tenants, the names found in the store, and the
    /// transforms a product's rules make for its hosts. Administrators only, reads included: the server-settings rule
    /// (a read-only token of an administrator may read). Transport-agnostic: the REST controller and the MCP tools both
    /// call it and get the area's envelopes back; the admin page (#2043) passes its cookie seam
    /// (<see cref="IProductLogsAccess"/>, <see cref="CookieAdminAccess"/>). Every change is journaled by
    /// <see cref="ProductLogsService"/>.
    /// </summary>
    public sealed class ProductLogsAdministrationService
    {
        internal const string NotAdminMessage = "Product logs are administered by administrators only.";

        private readonly ProductLogsService _model;
        private readonly ProductLogsStoreNames _storeNames;
        private readonly ILogStoreSettings _store;
        private readonly ILogStoreNameSource _storeSource;
        private readonly IFolderManager _folders;
        private readonly IApiTokenAuthorizationService _authorization;
        private readonly IUserManager _users;
        private readonly HostLogConfigurationService _hosts;
        private readonly LogSensorDryRun _dryRun;
        private readonly LogSensorScheduler _scheduler;
        private readonly LogStoreOptions _storeOptions;
        private readonly ILogQueryAddresses _queryAddresses;
        private readonly LogPreviewStoreReader _previewReader;
        private readonly LogStoreUsage _usage;
        private readonly LogStoreDeletions _deletions;


        public ProductLogsAdministrationService(ProductLogsService model, ProductLogsStoreNames storeNames, ILogStoreSettings store,
            ILogStoreNameSource storeSource, IFolderManager folders, IApiTokenAuthorizationService authorization, IUserManager users,
            HostLogConfigurationService hosts = null, LogSensorDryRun dryRun = null, LogSensorScheduler scheduler = null,
            LogStoreOptions storeOptions = null, ILogQueryAddresses queryAddresses = null, LogPreviewStoreReader previewReader = null,
            TimeSpan? previewDeadline = null, LogStoreUsage usage = null, LogStoreDeletions deletions = null)
        {
            _deletions = deletions;
            _usage = usage;
            _previewDeadline = previewDeadline ?? PreviewDeadline;
            _storeOptions = storeOptions ?? LogStoreOptions.Off;
            _queryAddresses = queryAddresses ?? new StoreQueryAddresses(_storeOptions);
            _scheduler = scheduler;
            _previewReader = previewReader;
            _hosts = hosts;
            _dryRun = dryRun;
            _model = model;
            _storeNames = storeNames;
            _store = store;
            _storeSource = storeSource;
            _folders = folders;
            _authorization = authorization;
            _users = users;
        }


        // === A product ===

        /// <summary>Every root product with its folder, type and whether its logs are in use (the admin page's picker, #2043).</summary>
        public ManagementReadResult<IReadOnlyList<ProductLogsListItemDto>> GetProducts(ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read<IReadOnlyList<ProductLogsListItemDto>>(caller, access, () =>
                ManagementReadResult<IReadOnlyList<ProductLogsListItemDto>>.Ok([.. _model.GetProducts().Select(p => new ProductLogsListItemDto
                {
                    ProductId = p.ProductId,
                    ProductName = p.ProductName,
                    FolderId = p.FolderId,
                    FolderName = p.FolderId is Guid folderId && _folders.TryGetValue(folderId, out var folder) ? folder?.Name : null,
                    ProductType = p.ProductType,
                    LogsInUse = p.HasLogs,
                    Unreadable = p.Unreadable,
                })]));

        public ManagementReadResult<ProductLogsDto> GetProduct(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ToRead(_model.GetProduct(productId), ProductLogsDtoMapper.ToDto));

        public PolicyWriteResult<ProductLogsDto> SetProductType(Guid productId, SetProductLogTypeRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator => ToWrite(_model.SetProductType(productId, request?.ProductType, initiator), ProductLogsDtoMapper.ToDto));

        public PolicyWriteResult<ProductLogsDto> AddLogName(Guid productId, AddLogNameRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                if (!ProductLogsDtoMapper.TryParseTenant(request?.Tenant, out var tenant))
                    return Invalid<ProductLogsDto>("tenant", ProductLogsDtoMapper.TenantMessage);

                return ToWrite(_model.AddLogName(productId, request?.Name, tenant, initiator), ProductLogsDtoMapper.ToDto);
            });

        public PolicyWriteResult<ProductLogsDto> RemoveLogName(Guid productId, string name, string tenantText, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                if (string.IsNullOrEmpty(name))
                    return Invalid<ProductLogsDto>("name", "The name to remove is required.");

                if (!ProductLogsDtoMapper.TryParseTenant(tenantText, out var tenant))
                    return Invalid<ProductLogsDto>("tenant", ProductLogsDtoMapper.TenantMessage);

                return ToWrite(_model.RemoveLogName(productId, name, tenant, initiator), ProductLogsDtoMapper.ToDto);
            });

        public PolicyWriteResult<ProductLogsDto> SetProductSources(Guid productId, SetProductLogSourcesRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                var errors = new ProductLogsDtoMapper.Errors();
                var sources = ProductLogsDtoMapper.ToModel(request?.Sources, "sources", errors);

                if (errors.Any)
                    return PolicyWriteResult<ProductLogsDto>.Fail(PolicyWriteOutcome.Invalid, errors.ToDictionary());

                return ToWrite(_model.SetProductSources(productId, sources, request?.DisabledTypeSourceIds ?? [], initiator, request?.ExpectedRevision,
                    request?.ExpectedTypeRevision),
                    ProductLogsDtoMapper.ToDto);
            });

        /// <summary>Replaces the product's module table (#2118): module to log folder, rows an administrator enters.</summary>
        public PolicyWriteResult<ProductLogsDto> SetProductModules(Guid productId, SetProductLogModulesRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
                ToWrite(_model.SetModuleFolders(productId, ProductLogsDtoMapper.ToModel(request?.Modules), initiator, request?.ExpectedRevision), ProductLogsDtoMapper.ToDto));

        /// <summary>
        /// Removes a row a module's collector reported (#2118): the module's row from that host, or with no host its row for
        /// every host. The row comes back if the module reports its folder again. A row that does not exist is a not-found
        /// whose message names it.
        /// </summary>
        public PolicyWriteResult<ProductLogsDto> RemoveReportedModuleFolder(Guid productId, RemoveReportedModuleFolderRequestDto request, ClaimsPrincipal caller,
            IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
                ToWrite(_model.RemoveReportedModuleFolder(productId, request?.Module, request?.Host, initiator, request?.ExpectedRevision), ProductLogsDtoMapper.ToDto));

        /// <summary>
        /// The product's logs page (#2118): each row of its module table with the state of its module, from the kinds the
        /// product's type names for it, the host configuration composed for the folder's platform and what the hosts report.
        /// </summary>
        public ManagementReadResult<ProductModuleLogsDto> GetProductModules(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                var product = _model.GetProduct(productId);

                if (!product.Success)
                    return ToRead(product, _ => (ProductModuleLogsDto)null);

                var view = product.Value;
                var type = view.Model.ProductType is { } typeName && _model.GetProductType(typeName) is { Success: true } found ? found.Value : null;
                var states = ModuleLogStates.Of(view.Model, type, _hosts?.GetStates(productId));

                return ManagementReadResult<ProductModuleLogsDto>.Ok(new ProductModuleLogsDto
                {
                    ProductId = view.ProductId,
                    ProductName = view.ProductName,
                    ProductType = view.Model.ProductType,
                    Revision = view.Model.Revision,
                    Modules = [.. states.Select(s => new ProductModuleLogDto
                    {
                        Module = s.Row.Module,
                        Folder = s.Row.Folder,
                        Origin = ProductLogsDtoMapper.ToDto(s.Row).Origin,
                        Host = s.Row.Host,
                        State = ProductLogsDtoMapper.ModuleStateName(s.State),
                        Detail = s.Detail,
                        Kinds = [.. s.Kinds.Select(k => new ProductModuleKindDto
                        {
                            Kind = k.Kind,
                            SourceId = k.SourceId,
                            ComponentId = k.ComponentId,
                            Skipped = k.Skipped,
                            Hosts = [.. k.Hosts.Select(h => new ProductModuleKindHostDto { Host = h.Host, State = h.State, Detail = h.Detail })],
                            Origin = k.Declared ? "application" : "type",
                            State = ProductLogsDtoMapper.ModuleStateName(k.State),
                            Detail = k.Detail,
                        })],
                        DeclaredKinds = [.. s.Row.DeclaredKinds.Select(k => new DeclaredLogKindDto
                        {
                            Name = k.Name,
                            Mask = k.Mask,
                            StartPattern = k.StartPattern,
                            Vrl = k.Vrl,
                            OverriddenByType = ProductLogsService.IsDeclaredKindOverridden(type, s.Row.Module, k.Name),
                            SwitchedOffByType = ProductLogsService.IsDeclaredKindSwitchedOff(type, s.Row.Module, k.Name),
                        })],
                    })],
                });
            });

        /// <summary>The transforms the product's rules make for its hosts, as step 3 puts them into a host configuration.</summary>
        public ManagementReadResult<ProductLogHostRulesDto> GetHostRules(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ToRead(_model.GetRuleSet(productId), rules =>
            {
                var stage = LogVrlGenerator.All(rules, "source", new LogVrlOptions { DefaultClass = _store.DefaultClass });

                return new ProductLogHostRulesDto
                {
                    ProductId = productId,
                    Revision = LogVrlGenerator.Revision(stage),
                    Transforms = LogVrlGenerator.ToTransforms(stage),
                };
            }));

        /// <summary>The host configuration of the product's agents (#2038), the keys that fetched it and what the hosts report.</summary>
        public ManagementReadResult<ProductLogHostsDto> GetHosts(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                if (_hosts is null)
                    return ManagementReadResult<ProductLogHostsDto>.Fail(ManagementReadOutcome.Unavailable, message: "The host configuration is not served by this server.");

                if (_model.GetProduct(productId).Outcome == ProductLogsOutcome.NotFound)
                    return ManagementReadResult<ProductLogHostsDto>.Fail(ManagementReadOutcome.NotFound);

                return ManagementReadResult<ProductLogHostsDto>.Ok(ProductLogsDtoMapper.ToDto(_hosts.GetStates(productId)));
            });


        // === Names of all products ===

        public ManagementReadResult<IReadOnlyList<LogNameListItemDto>> GetLogNames(bool orphanedOnly, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read<IReadOnlyList<LogNameListItemDto>>(caller, access, () =>
                ManagementReadResult<IReadOnlyList<LogNameListItemDto>>.Ok([.. _model.GetLogNames(orphanedOnly).Select(ProductLogsDtoMapper.ToDto)]));

        public PolicyWriteResult<ReleasedLogNamesDto> ReleaseOrphanedNames(Guid deletedProductId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator => ToWrite(_model.ReleaseOrphanedNames(deletedProductId, initiator),
                released => new ReleasedLogNamesDto { ProductId = deletedProductId, Released = released }));

        public ManagementReadResult<StoreLogNamesDto> GetStoreNames(ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                var last = _storeNames.Last;

                return ManagementReadResult<StoreLogNamesDto>.Ok(new StoreLogNamesDto
                {
                    IsConfigured = _storeSource.IsConfigured,
                    ListedAt = last.ListedAt,
                    Names = [.. last.Names.Select(n => new StoreLogNameDto
                    {
                        Tenant = n.Tenant.ToString(),
                        Name = n.Name,
                        Lines = n.Lines,
                        ProductId = n.ProductId,
                    })],
                });
            });


        /// <summary>
        /// The store as the server is set up for it (#2043): mode, read path, default class, and each class's retention, disk
        /// cap, tenants, name and stream fields. Never an address, a login or a secret.
        /// </summary>
        public ManagementReadResult<LogStoreDto> GetStore(ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ManagementReadResult<LogStoreDto>.Ok(LogStoreDtoMapper.ToDto(_storeOptions, _queryAddresses.ReadPath, DiskOf)));

        /// <summary>
        /// <see cref="GetStore"/>, and with includeHits each class's lines per day and the oldest day it keeps (the Store tab,
        /// #2043 step 8.6): read from the store with the class's read login, kept for 10 minutes, one query of a class at a
        /// time (<see cref="LogStoreUsage"/>). A class the store did not answer for says so by its status alone.
        /// </summary>
        public async Task<ManagementReadResult<LogStoreDto>> GetStoreAsync(bool includeHits, ClaimsPrincipal caller, CancellationToken token,
            IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanRead)
                return ManagementReadResult<LogStoreDto>.Fail(ManagementReadOutcome.Forbidden, message: NotAdminMessage);

            Dictionary<string, LogStoreClassHits> hits = null;

            if (includeHits && _usage is not null)
                hits = (await Task.WhenAll(_storeOptions.Classes.Select(name => _usage.GetHitsAsync(name, token))))
                    .ToDictionary(h => h.ClassName, StringComparer.Ordinal);

            return ManagementReadResult<LogStoreDto>.Ok(LogStoreDtoMapper.ToDto(_storeOptions, _queryAddresses.ReadPath, DiskOf, hits));
        }

        private LogStoreDiskSample DiskOf(string className) => _usage?.DiskOf(className);

        /// <summary>
        /// The volumes of the store over a window (D5: only when an administrator asks): per class, the lines and bytes of the
        /// message per log name, module and kind, largest first, and the product each name belongs to. The queries are
        /// the server's own; nothing of the request but the window's choice reaches them. Kept for 10 minutes per class and
        /// window, one query of a class at a time, each read within its deadline (<see cref="LogStoreUsage"/>).
        /// </summary>
        public async Task<ManagementReadResult<LogVolumesDto>> GetVolumesAsync(string window, ClaimsPrincipal caller, CancellationToken token,
            IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanRead)
                return ManagementReadResult<LogVolumesDto>.Fail(ManagementReadOutcome.Forbidden, message: NotAdminMessage);

            if (!LogStoreUsage.TryParseWindow(string.IsNullOrEmpty(window) ? "24h" : window, out var length))
                return ManagementReadResult<LogVolumesDto>.Fail(ManagementReadOutcome.ValidationFailed,
                    new Dictionary<string, string[]> { ["window"] = ["One of 1h, 24h, 7d."] });

            var classes = _usage is null || !_storeOptions.IsOn
                ? []
                : await Task.WhenAll(_storeOptions.Classes.Select(name => _usage.GetVolumesAsync(name, length, token)));

            var products = _model.ProductsOfStoreNames(classes.SelectMany(c => c.Volumes).Select(v => (v.Tenant, v.Name)));

            return ManagementReadResult<LogVolumesDto>.Ok(new LogVolumesDto
            {
                Window = LogStoreUsage.NameOf(length),
                Mode = LogStoreDtoMapper.ModeOf(_storeOptions),
                Classes = [.. classes.Select(c => new LogClassVolumesDto
                {
                    Name = c.ClassName,
                    Status = LogStoreDtoMapper.StatusOf(c.Status),
                    From = c.FromUtc,
                    To = c.ToUtc,
                    ComputedAt = c.ComputedAt,
                    Truncated = c.Truncated,
                    Failures = c.Failures,
                    Volumes = [.. c.Volumes.Select(v =>
                    {
                        var product = products.TryGetValue((v.Tenant, v.Name), out var found) ? found : ((Guid, string)?)null;

                        return new LogVolumeDto
                        {
                            Tenant = v.Tenant.ToString(),
                            Name = v.Name,
                            Module = v.Module,
                            Kind = v.Kind,
                            Lines = v.Lines,
                            Bytes = v.Bytes,
                            ProductId = product?.Item1,
                            ProductName = product?.Item2,
                        };
                    })],
                })],
            });
        }


        // === Hosts of all products (#2043, step 8.6, D6) ===

        public const int MaxHostsPage = 500;

        public const int DefaultHostsPage = 100;

        // A source sensor last posted this long before the host's last report is one the host no longer runs (removed or
        // renamed; the server keeps its sensor): the agents post every source with the configuration, every minute (#2113).
        public static readonly TimeSpan StaleSourceReport = TimeSpan.FromMinutes(5);

        // The values of ?state= and ?platform= of the hosts list.
        public static readonly IReadOnlyList<string> HostStates = ["current", "behind", "notApplied", "unknown"];

        public static readonly IReadOnlyList<string> HostPlatformFilters = ["linux", "windows", "unknown"];

        /// <summary>
        /// Every product's hosts that report their host configuration, in one list ordered by product and host: the version
        /// each reports against the one composed now for its platform, whether it applied it and why not, the sources its
        /// platform's configuration leaves out, the sources it reports in another state than ok (#2101: error when Vector does
        /// not read the source or one of its containers) with its text, and when it last reported. Filtered by product, platform (unknown: the host's
        /// version is no platform's) and state, and paged (at most <see cref="MaxHostsPage"/> rows); Total counts the rows the
        /// filters match.
        /// </summary>
        public ManagementReadResult<LogHostsListDto> GetLogHosts(Guid? productId, string platform, string state, int? offset, int? limit,
            ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                var errors = new Dictionary<string, string[]>();

                if (!string.IsNullOrEmpty(platform) && !HostPlatformFilters.Contains(platform, StringComparer.Ordinal))
                    errors["platform"] = [$"One of {string.Join(", ", HostPlatformFilters)}."];

                if (!string.IsNullOrEmpty(state) && !HostStates.Contains(state, StringComparer.Ordinal))
                    errors["state"] = [$"One of {string.Join(", ", HostStates)}."];

                if (offset is < 0)
                    errors["offset"] = ["Zero or more."];

                if (limit is < 1 or > MaxHostsPage)
                    errors["limit"] = [$"From 1 to {MaxHostsPage}."];

                if (errors.Count > 0)
                    return ManagementReadResult<LogHostsListDto>.Fail(ManagementReadOutcome.ValidationFailed, errors);

                if (_hosts is null)
                    return ManagementReadResult<LogHostsListDto>.Fail(ManagementReadOutcome.Unavailable, message: "The host configuration is not served by this server.");

                var rows = new List<LogHostsListItemDto>();

                foreach (var product in _model.GetProducts().Where(p => productId is null || p.ProductId == productId))
                {
                    var states = _hosts.GetStates(product.ProductId);

                    foreach (var host in states.Hosts)
                    {
                        var composition = host.Platform is { } hostPlatform && states.Compositions.TryGetValue(hostPlatform, out var found) ? found : null;
                        // Either version of the configuration (with or without knownSources, #2102) is the current one.
                        var current = states.IsCurrent(host);

                        rows.Add(new LogHostsListItemDto
                        {
                            ProductId = product.ProductId,
                            ProductName = product.ProductName,
                            Host = host.Host,
                            Platform = host.Platform?.Name(),
                            Version = host.Version,
                            CurrentVersion = current ? host.Version : composition?.Version,
                            Applied = host.Applied,
                            State = host.Version is null ? "unknown" : !host.Applied ? "notApplied" : current ? "current" : "behind",
                            Configuration = composition is null ? null : ProductLogsDtoMapper.CompositionStates[composition.Outcome],
                            Problem = host.Problem,
                            Status = host.Status.ToString(),
                            SkippedSources = composition is null ? [] : [.. composition.Sources.Where(s => s.Skipped is not null)
                                .Select(s => new LogHostSkippedSourceDto { SourceId = s.SourceId, Reason = s.Skipped })],
                            SourceProblems = [.. host.Sources.Where(s => s.State is not null && s.State != "ok" && s.At >= host.At - StaleSourceReport)
                                .Select(s => new LogHostSourceProblemDto { ComponentId = s.ComponentId, SourceId = s.SourceId, State = s.State, Detail = s.Detail })],
                            LocalConfig = host.Local?.Text,
                            LocalConfigValid = host.Local?.Valid,
                            LastSeen = host.At,
                        });
                    }
                }

                var matched = rows.Where(r => string.IsNullOrEmpty(platform) || (r.Platform ?? "unknown") == platform)
                                  .Where(r => string.IsNullOrEmpty(state) || r.State == state)
                                  .ToList();
                var skip = offset ?? 0;
                var take = limit ?? DefaultHostsPage;

                return ManagementReadResult<LogHostsListDto>.Ok(new LogHostsListDto
                {
                    Total = matched.Count,
                    Offset = skip,
                    Limit = take,
                    Hosts = [.. matched.Skip(skip).Take(take)],
                });
            });


        // === Deletion by filter (#2043, step 8.7, D4) ===

        private const string NoStoreMessage = "No log store is configured: there is nothing to delete.";

        /// <summary>
        /// Counts what a deletion would delete, per class and tenant, with each class's read login, and answers the token that
        /// confirms exactly this deletion for this caller for 10 minutes, once. A write right: the token starts a deletion.
        /// Nothing is deleted or journaled.
        /// </summary>
        public async Task<PolicyWriteResult<LogDeletionPreviewDto>> PreviewLogDeletionAsync(LogDeletionRequestDto request, ClaimsPrincipal caller,
            CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanWrite)
                return PolicyWriteResult<LogDeletionPreviewDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            var resolved = ToDeletionRequest(request);

            if (!resolved.Success)
                return Fail<LogDeletionPreviewDto, LogDeletionRequest>(resolved);

            var preview = await _deletions.PreviewAsync(resolved.Value, CallerKeyOf(caller), token);

            if (!preview.Success)
                return Fail<LogDeletionPreviewDto, LogDeletionPreview>(preview);

            var value = preview.Value;

            return PolicyWriteResult<LogDeletionPreviewDto>.Ok(new LogDeletionPreviewDto
            {
                From = value.From,
                To = value.To,
                Lines = value.Lines,
                ConfirmationToken = value.Token,
                ExpiresAt = value.ExpiresAt,
                Tasks = [.. value.Counts.Select(c => new LogDeletionTaskPreviewDto
                {
                    StorageClass = c.Task.ClassName,
                    Tenant = c.Task.Tenant.ToString(),
                    Filter = c.Task.Filter,
                    Status = StatusName(c.Status),
                    Lines = c.Lines,
                    Truncated = c.Truncated,
                    Groups = [.. c.Groups.Select(g => new LogDeletionGroupDto { Name = g.Name, Module = g.Module, Kind = g.Kind, Lines = g.Lines })],
                })],
            });
        }

        /// <summary>
        /// Runs a deletion the caller previewed: the same request, the window the preview answered and its token. The filter
        /// is built again; a token of another filter, window, class or user, an expired one or a used one is refused (422
        /// under confirmationToken). Each task is journaled (who, class, tenant, task, lines counted, filter); the store
        /// deletes in the background.
        /// </summary>
        public async Task<PolicyWriteResult<LogDeletionRunDto>> RunLogDeletionAsync(RunLogDeletionRequestDto request, ClaimsPrincipal caller,
            CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanWrite)
                return PolicyWriteResult<LogDeletionRunDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            var resolved = ToDeletionRequest(request);

            if (!resolved.Success)
                return Fail<LogDeletionRunDto, LogDeletionRequest>(resolved);

            var initiator = ChangeSetRecorder.InitiatorOf(caller, _users);
            var run = await _deletions.RunAsync(resolved.Value, CallerKeyOf(caller), request?.ConfirmationToken, initiator.ToString(), token);

            if (!run.Success)
                return Fail<LogDeletionRunDto, LogDeletionRun>(run);

            var tasks = run.Value.Tasks;

            _model.JournalLogDeletion(request.ProductId, ProductLogsService.LogDeletionJournalProperty, [.. tasks.Select(t =>
                $"class {t.Task.ClassName} tenant {t.Task.Tenant}: " +
                (t.Started ? $"task {t.TaskId}" : $"not started ({t.Status})") +
                $", {t.Lines} line(s) counted at the preview; filter {t.Task.Filter}")], initiator);

            if (!tasks.Any(t => t.Started))
                return PolicyWriteResult<LogDeletionRunDto>.Fail(PolicyWriteOutcome.Conflict,
                    message: $"No deletion started: {string.Join("; ", tasks.Select(t => $"{t.Task.ClassName} {t.Task.Tenant}: {t.Status}"))}. Preview it again.");

            return PolicyWriteResult<LogDeletionRunDto>.Ok(new LogDeletionRunDto
            {
                Tasks = [.. tasks.Select(t => new LogDeletionStartedDto
                {
                    StorageClass = t.Task.ClassName,
                    Tenant = t.Task.Tenant.ToString(),
                    Filter = t.Task.Filter,
                    Lines = t.Lines,
                    TaskId = t.TaskId,
                    Status = StatusName(t.Status),
                })],
            });
        }

        /// <summary>
        /// The deletions the store runs now, per class and of the class's own tenants (the store lists every tenant's), and
        /// those this server started since it started. A class without deletion is listed without asking the store.
        /// </summary>
        public async Task<ManagementReadResult<LogDeletionsDto>> GetLogDeletionsAsync(ClaimsPrincipal caller, CancellationToken token,
            IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanRead)
                return ManagementReadResult<LogDeletionsDto>.Fail(ManagementReadOutcome.Forbidden, message: NotAdminMessage);

            if (_deletions is null || !_deletions.IsOn)
                return ManagementReadResult<LogDeletionsDto>.Ok(new LogDeletionsDto { Mode = LogStoreDtoMapper.ModeOf(_storeOptions) });

            var classes = await _deletions.ListAsync(token);
            var running = classes.SelectMany(c => c.Tasks.Select(t => (c.ClassName, t.TaskId))).ToHashSet();

            return ManagementReadResult<LogDeletionsDto>.Ok(new LogDeletionsDto
            {
                Mode = LogStoreDtoMapper.ModeOf(_storeOptions),
                Classes = [.. classes.Select(c => new LogDeletionClassDto
                {
                    StorageClass = c.ClassName,
                    DeletionAvailable = c.DeletionAvailable,
                    Failures = c.Failures,
                    Running = [.. c.Tasks.Select(t => new LogDeletionTaskDto
                    {
                        TaskId = t.TaskId,
                        Tenants = [.. t.Tenants.Select(n => n.ToString())],
                        Filter = t.Filter,
                        StartedAt = t.StartedAt,
                    })],
                })],
                Recent = [.. _deletions.Recent.Select(r => new LogDeletionRecordDto
                {
                    At = r.At,
                    By = r.By,
                    StorageClass = r.ClassName,
                    Tenant = r.Tenant.ToString(),
                    TaskId = r.TaskId,
                    Lines = r.Lines,
                    Filter = r.Filter,
                    Running = running.Contains((r.ClassName, r.TaskId)),
                })],
            });
        }

        /// <summary>
        /// Stops a running deletion of a class: 404 unless the id is among the class's running tasks in one of its tenants
        /// (the store would stop any id of any tenant). Journaled. Lines already deleted stay deleted.
        /// </summary>
        public async Task<PolicyWriteResult<LogDeletionStoppedDto>> StopLogDeletionAsync(string storageClass, string taskId, ClaimsPrincipal caller,
            CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanWrite)
                return PolicyWriteResult<LogDeletionStoppedDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            if (_deletions is null)
                return PolicyWriteResult<LogDeletionStoppedDto>.Fail(PolicyWriteOutcome.NotFound);

            var stopped = await _deletions.StopAsync(storageClass, taskId, token);

            if (!stopped.Success)
                return Fail<LogDeletionStoppedDto, LogStoreDeleteTask>(stopped);

            _model.JournalLogDeletion(null, ProductLogsService.LogDeletionStopJournalProperty,
                [$"class {storageClass} tenant {string.Join(", ", stopped.Value.Tenants)}: task {taskId}; filter {stopped.Value.Filter}"],
                ChangeSetRecorder.InitiatorOf(caller, _users));

            return PolicyWriteResult<LogDeletionStoppedDto>.Ok(new LogDeletionStoppedDto { StorageClass = storageClass, TaskId = taskId });
        }

        // The names a request names, per tenant: a product's (each in its tenant) or one store name (in its tenant or every one).
        private LogDeletionResult<LogDeletionRequest> ToDeletionRequest(LogDeletionRequestDto request)
        {
            if (_deletions is null)
                return LogDeletionResult<LogDeletionRequest>.Conflict(NoStoreMessage);

            if (request is null || request.ProductId is null && string.IsNullOrEmpty(request.Name))
                return LogDeletionResult<LogDeletionRequest>.Invalid("name", "A product or a store name is required.");

            if (request.ProductId is not null && !string.IsNullOrEmpty(request.Name))
                return LogDeletionResult<LogDeletionRequest>.Invalid("name", "Either productId or name, not both.");

            IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> names;

            if (request.ProductId is Guid productId)
            {
                if (!string.IsNullOrEmpty(request.Tenant))
                    return LogDeletionResult<LogDeletionRequest>.Invalid("tenant", "A product's names are each in their own tenant: no tenant with productId.");

                if (_model.GetProduct(productId).Outcome == ProductLogsOutcome.NotFound)
                    return LogDeletionResult<LogDeletionRequest>.NotFound();

                names = _model.GetReadableNames([productId]);
            }
            else
            {
                if (!ProductLogsDtoMapper.TryParseTenant(request.Tenant, out var tenant))
                    return LogDeletionResult<LogDeletionRequest>.Invalid("tenant", ProductLogsDtoMapper.TenantMessage);

                IReadOnlyList<string> name = [request.Name];

                names = tenant is { } one
                    ? new Dictionary<LogTenant, IReadOnlyList<string>> { [one] = name }
                    : _storeOptions.Tenants.ToDictionary(t => new LogTenant(t.AccountId, t.ProjectId), _ => name);
            }

            return LogDeletionResult<LogDeletionRequest>.Ok(new LogDeletionRequest
            {
                Names = names,
                StorageClass = string.IsNullOrEmpty(request.StorageClass) ? null : request.StorageClass,
                Module = request.Module,
                Kind = request.Kind,
                From = request.From,
                To = request.To,
                Extra = request.Extra,
            });
        }

        // The token binds the user, not the credential: the cookie user and the owner of an API token are the same caller.
        private static string CallerKeyOf(ClaimsPrincipal caller)
        {
            if (caller is User user)
                return $"user:{user.Id:D}";

            if (Guid.TryParse(caller?.FindFirst(HsmApiTokenClaims.OwnerUserId)?.Value, out var owner))
                return $"user:{owner:D}";

            return $"name:{caller?.Identity?.Name}";
        }

        private static string StatusName(LogStoreCallStatus status) => JsonNamingPolicy.CamelCase.ConvertName(status.ToString());

        private static PolicyWriteResult<TDto> Fail<TDto, T>(LogDeletionResult<T> result) =>
            result.Outcome switch
            {
                LogDeletionOutcome.NotFound => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.NotFound),
                LogDeletionOutcome.Invalid => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.Invalid, new Dictionary<string, string[]>(result.Errors)),
                _ => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.Conflict, message: result.Message),
            };


        // === Product types ===

        public ManagementReadResult<IReadOnlyList<LogProductTypeDto>> GetProductTypes(ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read<IReadOnlyList<LogProductTypeDto>>(caller, access, () =>
                ManagementReadResult<IReadOnlyList<LogProductTypeDto>>.Ok([.. _model.GetProductTypes().Select(TypeDto)]));

        public ManagementReadResult<LogProductTypeDto> GetProductType(string name, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ToRead(_model.GetProductType(name), TypeDto));

        public PolicyWriteResult<LogProductTypeDto> CreateProductType(CreateLogProductTypeRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator => ToWrite(_model.CreateType(request?.Name, request?.Description, initiator), TypeDto));

        public PolicyWriteResult<LogProductTypeDto> UpdateProductType(string name, UpdateLogProductTypeRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator => ToWrite(_model.UpdateTypeDescription(name, request?.Description, initiator), TypeDto));

        public PolicyWriteResult<LogProductTypeDto> DeleteProductType(string name, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator => ToWrite(_model.DeleteType(name, initiator), type => ProductLogsDtoMapper.ToDto(type, [])));

        public PolicyWriteResult<LogProductTypeDto> SetProductTypeSources(string name, SetLogProductTypeSourcesRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                var errors = new ProductLogsDtoMapper.Errors();
                var sources = ProductLogsDtoMapper.ToModel(request?.Sources, "sources", errors);

                if (errors.Any)
                    return PolicyWriteResult<LogProductTypeDto>.Fail(PolicyWriteOutcome.Invalid, errors.ToDictionary());

                return ToWrite(_model.SetTypeSources(name, sources, initiator, request?.ExpectedRevision), TypeDto);
            });

        public PolicyWriteResult<LogProductTypeDto> SetProductTypeRules(string name, SetLogProductTypeRulesRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                request ??= new();

                var errors = new ProductLogsDtoMapper.Errors();
                var rules = ProductLogsDtoMapper.ToModel(request, errors);

                if (errors.Any)
                    return PolicyWriteResult<LogProductTypeDto>.Fail(PolicyWriteOutcome.Invalid, errors.ToDictionary());

                return ToWrite(_model.SetTypeRules(name, rules, request.ExpectedRevision, initiator), TypeDto);
            });

        /// <summary>
        /// Replaces the tree of a type (#2118): modules, their kinds and the parsings the kinds choose, and, when the request
        /// carries them, the declared kinds switched off on the type (part 5e; left out: kept as they are).
        /// </summary>
        public PolicyWriteResult<LogProductTypeDto> SetProductTypeModules(string name, SetLogProductTypeModulesRequestDto request, ClaimsPrincipal caller,
            IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
                ToWrite(_model.SetTypeModules(name, ProductLogsDtoMapper.ToModel(request?.Modules), ProductLogsDtoMapper.ToModel(request?.Parsings),
                    request?.ExpectedRevision, initiator, ProductLogsDtoMapper.ToModel(request?.SwitchedOffKinds)), TypeDto));


        // === The rules preview (#2043, D1 and D2) ===

        public const int MaxPreviewLines = LogPreviewStoreReader.MaxLines;

        public const int MaxPreviewLineBytes = LogPreviewStoreReader.MaxLineBytes;

        public const int MaxPreviewFieldChars = 1024;

        // The body a preview takes, checked before it is bound (BoundedBodyAttribute on the REST and page actions):
        // - a line: JSON writes a byte of its message in at most 6 bytes (a control character as \u0001) and a UTF-16 unit
        //   of its module or kind in at most 6, plus 256 bytes of keys and punctuation;
        // - the draft: one the preview accepts passes a save's checks, so its host's transforms are at most
        //   ProductLogsValidator.MaxHostRulesBytes (256 KiB) and hold the values it carries; at 6 bytes a character, plus
        //   its keys, 4 MiB holds it with room. The per-field limits alone bound nothing useful (200 rules of 50 steps with
        //   2000-character patterns are over 100 MB), and a draft over the host budget is refused anyway;
        // - 64 KiB of the request's own keys and whitespace.
        // 50 lines of 209,152 bytes, the draft and the rest: 14,717,440 bytes (about 14 MiB), against Kestrel's 50 MiB.
        public const int MaxPreviewLineJsonBytes = 6 * MaxPreviewLineBytes + 2 * 6 * MaxPreviewFieldChars + 256;

        public const int MaxPreviewDraftJsonBytes = 4 * 1024 * 1024;

        public const long MaxPreviewBodyBytes = (long)MaxPreviewLines * MaxPreviewLineJsonBytes + MaxPreviewDraftJsonBytes + 64 * 1024;

        /// <summary>
        /// The whole preview's deadline: the store's read and the lines' evaluation. The rules engine checks it between the
        /// patterns of a line; the line it cuts and those after it are counted (notPreviewed, deadlinePassed), not previewed.
        /// </summary>
        public static readonly TimeSpan PreviewDeadline = TimeSpan.FromSeconds(20);

        private readonly TimeSpan _previewDeadline;

        /// <summary>
        /// What a type's rules (a draft, or the saved ones) make of pasted lines or of the most recent lines of the type's
        /// products in the store (<see cref="LogPreviewStoreReader"/>). A read: administrators only, journaled (without a line),
        /// nothing stored or cached, no line logged. The answer never holds a line as it came: its message is the masked one.
        /// </summary>
        public async Task<ManagementReadResult<LogRulesPreviewDto>> PreviewProductTypeRulesAsync(string name, PreviewLogProductTypeRulesRequestDto request,
            ClaimsPrincipal caller, CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanRead)
                return ManagementReadResult<LogRulesPreviewDto>.Fail(ManagementReadOutcome.Forbidden, message: NotAdminMessage);

            var started = System.Diagnostics.Stopwatch.StartNew();
            var errors = new ProductLogsDtoMapper.Errors();
            var pasted = request?.Lines ?? [];
            var fromStore = request?.FromStore == true;

            if (fromStore && pasted.Count > 0)
                errors.Add("lines", "Either lines or fromStore, not both.");
            else if (!fromStore && pasted.Count == 0)
                errors.Add("lines", "At least one line, or fromStore.");
            else if (pasted.Count > MaxPreviewLines)
                errors.Add("lines", $"At most {MaxPreviewLines} lines.");
            else
                for (var i = 0; i < pasted.Count; i++)
                    CheckPreviewLine(pasted[i], $"lines[{i}]", errors);

            var draft = request?.Rules is { } rules ? ProductLogsDtoMapper.ToModel(rules, errors) : null;

            if (errors.Any)
                return ManagementReadResult<LogRulesPreviewDto>.Fail(ManagementReadOutcome.ValidationFailed, errors.ToDictionary());

            var set = _model.GetPreviewRules(name, draft);

            if (set.Outcome != ProductLogsOutcome.Ok)
                return ToRead(set, _ => (LogRulesPreviewDto)null);

            IReadOnlyList<LogPreviewInput> inputs;
            LogPreviewStoreDto store = null;

            if (fromStore)
            {
                var read = _previewReader is null
                    ? new LogPreviewStoreRead(LogPreviewStoreStatus.Off, [], 0, [])
                    : await _previewReader.ReadAsync(_model.GetReadableNames(set.Value.Products), token);

                inputs = read.Lines;
                store = new LogPreviewStoreDto
                {
                    Status = JsonNamingPolicy.CamelCase.ConvertName(read.Status.ToString()),
                    WindowHours = (int)LogPreviewStoreReader.Window.TotalHours,
                    Skipped = read.Skipped,
                    Failures = read.Failures,
                };
            }
            else
                inputs = [.. pasted.Select(l => new LogPreviewInput { Message = l.Message, Module = l.Module, Kind = l.Kind })];

            var preview = new LogRulePreview(set.Value.Rules, name, new LogVrlOptions { DefaultClass = _store.DefaultClass }, set.Value.DraftMaskingFrom,
                draftRules: draft is not null);
            var lines = new List<LogPreviewLineDto>(inputs.Count);

            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var left = _previewDeadline - started.Elapsed;

                if (left > TimeSpan.Zero)
                    budget.CancelAfter(left);
                else
                    budget.Cancel();

                foreach (var input in inputs)
                {
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        lines.Add(PreviewLineDto(input, preview.Run(input, budget.Token)));
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }

            _model.JournalRulesPreview(name, fromStore ? "from the store" : "pasted", lines.Count, ChangeSetRecorder.InitiatorOf(caller, _users));

            return ManagementReadResult<LogRulesPreviewDto>.Ok(new LogRulesPreviewDto
            {
                Engine = LogRulePreview.Engine,
                Approximate = true,
                ProductType = name,
                Source = fromStore ? "store" : "lines",
                Lines = lines,
                RuleProblems = [.. preview.Problems.Select(p => new LogPreviewRuleProblemDto
                {
                    Kind = p.Kind,
                    Scope = ScopeName(p.Scope),
                    Id = p.Id,
                    Problem = p.Problem,
                })],
                NotPreviewed = inputs.Count - lines.Count,
                DeadlinePassed = lines.Count < inputs.Count,
                Store = store,
            });
        }

        // The messages name the limit only, never the line.
        private static void CheckPreviewLine(LogPreviewLineRequestDto line, string key, ProductLogsDtoMapper.Errors errors)
        {
            if (line is null)
            {
                errors.Add(key, "A line is required.");
                return;
            }

            if (line.Message is null)
                errors.Add($"{key}.message", "A message is required.");
            else if (System.Text.Encoding.UTF8.GetByteCount(line.Message) > MaxPreviewLineBytes)
                errors.Add($"{key}.message", $"At most {MaxPreviewLineBytes} bytes (UTF-8).");

            if (line.Module is { Length: > MaxPreviewFieldChars })
                errors.Add($"{key}.module", $"At most {MaxPreviewFieldChars} characters.");

            if (line.Kind is { Length: > MaxPreviewFieldChars })
                errors.Add($"{key}.kind", $"At most {MaxPreviewFieldChars} characters.");
        }

        private static LogPreviewLineDto PreviewLineDto(LogPreviewInput input, LogPreviewLine line) => new()
        {
            Module = input.Module,
            Kind = input.Kind,
            Product = input.Product,
            Host = input.Host,
            Message = line.Message,
            Fields = Vrl.ToJsonObject(line.Fields ?? new Dictionary<string, object>()),
            Rules = [.. line.Rules.Select(r => new LogPreviewRuleHitDto { Kind = r.Kind, Scope = ScopeName(r.Scope), Id = r.Id, Count = r.Count })],
            RuleFailed = line.RuleFailed,
            MaskingFailed = line.MaskingFailed,
            Dropped = line.Dropped,
            Class = line.Class,
            Redactions = line.Redactions,
            Notes = line.Notes,
        };

        private static string ScopeName(LogPreviewScope scope) => JsonNamingPolicy.CamelCase.ConvertName(scope.ToString());


        // === Log-based sensors of a product type (#2041) ===

        /// <summary>The sensors from logs of a product: its type's definitions, its streams and the jobs that read its logs.</summary>
        public ManagementReadResult<ProductLogSensorsDto> GetProductSensors(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                var product = _model.GetProduct(productId);

                if (product.Outcome != ProductLogsOutcome.Ok)
                    return ToRead(product, _ => (ProductLogSensorsDto)null);

                LogTypeSensorsDto typeSensors = null;

                if (product.Value.Model.ProductType is { } type)
                {
                    var sensors = _model.GetTypeSensors(type);

                    if (sensors.Outcome != ProductLogsOutcome.Ok)
                        return ToRead(sensors, _ => (ProductLogSensorsDto)null);

                    typeSensors = LogSensorsDtoMapper.ToDto(sensors.Value);
                }

                return ManagementReadResult<ProductLogSensorsDto>.Ok(new ProductLogSensorsDto
                {
                    ProductId = productId,
                    Running = _scheduler is not null,
                    TypeSensors = typeSensors,
                    Streams = [.. (_scheduler?.StreamsOf(productId) ?? []).Select(LogSensorsDtoMapper.ToDto)],
                    Jobs = [.. (_scheduler?.JobsOf(productId) ?? []).Select(LogSensorsDtoMapper.ToDto)],
                });
            });

        public ManagementReadResult<LogTypeSensorsDto> GetProductTypeSensors(string name, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ToRead(_model.GetTypeSensors(name), LogSensorsDtoMapper.ToDto));

        /// <summary>
        /// Replaces the log-based sensors of a type: the shapes are checked, then the store runs each query once (a query
        /// it refuses is a 422 under sensors[i].filter; a store that cannot be asked does not block the save), then the
        /// model saves them under the expected revision.
        /// </summary>
        public async Task<PolicyWriteResult<LogTypeSensorsDto>> SetProductTypeSensorsAsync(string name, SetLogProductTypeSensorsRequestDto request,
            ClaimsPrincipal caller, CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanWrite)
                return PolicyWriteResult<LogTypeSensorsDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            var errors = new ProductLogsDtoMapper.Errors();
            var definitions = LogSensorsDtoMapper.ToModel(request?.Sensors, errors);

            if (errors.Any)
                return PolicyWriteResult<LogTypeSensorsDto>.Fail(PolicyWriteOutcome.Invalid, errors.ToDictionary());

            // The checks of the model first (they are cheap and the store needs a valid filter), so the store is asked
            // only about sensors that would be saved; the model checks them again under its lock.
            var shape = new ProductLogsValidator.Errors();
            var normalized = LogSensorValidator.Normalize(definitions, shape);

            if (shape.Any)
                return PolicyWriteResult<LogTypeSensorsDto>.Fail(PolicyWriteOutcome.Invalid, shape.ToDictionary());

            var current = _model.GetTypeSensors(name);

            if (!current.Success)
                return Fail<LogTypeSensorsDto, LogTypeSensors>(current);

            LogSensorValidator.CheckValueKinds(current.Value.Definitions, normalized, shape);

            if (shape.Any)
                return PolicyWriteResult<LogTypeSensorsDto>.Fail(PolicyWriteOutcome.Invalid, shape.ToDictionary());

            IReadOnlyList<string> notChecked = null;

            if (_dryRun is not null && normalized.Count > 0)
            {
                var check = await _dryRun.CheckAsync(normalized, token);

                if (check.Refused.Count > 0)
                    return PolicyWriteResult<LogTypeSensorsDto>.Fail(PolicyWriteOutcome.Invalid, check.Refused);

                notChecked = check.Unchecked.Count > 0 ? check.Unchecked : null;
            }

            return ToWrite(_model.SetTypeSensors(name, normalized, request?.ExpectedRevision, ChangeSetRecorder.InitiatorOf(caller, _users)),
                sensors => LogSensorsDtoMapper.ToDto(sensors) with { Unchecked = notChecked });
        }


        // === Saved queries of a product type (#2043) ===

        public ManagementReadResult<LogTypeQueriesDto> GetProductTypeQueries(string name, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ToRead(_model.GetTypeQueries(name), LogSavedQueriesDtoMapper.ToDto));

        /// <summary>
        /// Replaces the saved queries of a type: the shapes are checked, then the store runs each query once (a query it
        /// refuses is a 422 under queries[i].query; a store that cannot be asked does not block the save), then the model
        /// saves them under the expected revision.
        /// </summary>
        public async Task<PolicyWriteResult<LogTypeQueriesDto>> SetProductTypeQueriesAsync(string name, SetLogProductTypeQueriesRequestDto request,
            ClaimsPrincipal caller, CancellationToken token, IProductLogsAccess access = null)
        {
            if (!AccessOf(caller, access).CanWrite)
                return PolicyWriteResult<LogTypeQueriesDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            // The checks of the model first (they are cheap), so the store is asked only about queries that would be saved;
            // the model checks them again under its lock.
            var shape = new ProductLogsValidator.Errors();
            var normalized = LogSavedQueryValidator.Normalize(LogSavedQueriesDtoMapper.ToModel(request?.Queries), shape);

            if (shape.Any)
                return PolicyWriteResult<LogTypeQueriesDto>.Fail(PolicyWriteOutcome.Invalid, shape.ToDictionary());

            var current = _model.GetTypeQueries(name);

            if (!current.Success)
                return Fail<LogTypeQueriesDto, LogTypeQueries>(current);

            IReadOnlyList<string> notChecked = null;

            if (_dryRun is not null && normalized.Count > 0)
            {
                var check = await _dryRun.CheckQueriesAsync(normalized, token);

                if (check.Refused.Count > 0)
                    return PolicyWriteResult<LogTypeQueriesDto>.Fail(PolicyWriteOutcome.Invalid, check.Refused);

                notChecked = check.Unchecked.Count > 0 ? check.Unchecked : null;
            }

            return ToWrite(_model.SetTypeQueries(name, normalized, request?.ExpectedRevision, ChangeSetRecorder.InitiatorOf(caller, _users)),
                queries => LogSavedQueriesDtoMapper.ToDto(queries) with { Unchecked = notChecked });
        }

        /// <summary>
        /// The saved queries of a product's type as the log catalog gives them to the product's readers (#2043, the admin
        /// page): per store of the product, the query limited to the product (scope product) or as written (scope type), and
        /// where it opens in vmui as a path on HSM's own origin (bundled store only). A page-only read, no REST route or MCP
        /// tool: readers have the catalog.
        /// </summary>
        public ManagementReadResult<ProductQueryLinksDto> GetProductQueryLinks(Guid productId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () =>
            {
                var product = _model.GetProduct(productId);

                if (product.Outcome != ProductLogsOutcome.Ok)
                    return ToRead(product, _ => (ProductQueryLinksDto)null);

                var view = product.Value;

                if (view.Model.ProductType is not { } typeName)
                    return ManagementReadResult<ProductQueryLinksDto>.Ok(new ProductQueryLinksDto { ProductId = productId, Queries = [] });

                var type = _model.GetProductType(typeName);
                var queries = _model.GetTypeQueries(typeName);
                var queriesUnreadable = _model.IsRowUnreadable(ProductLogsService.TypeQueriesRowKey(typeName));
                var catalog = LogCatalog.LogCatalogBuilder.Build(view, type.Success ? type.Value : null, !type.Success, _storeOptions, _queryAddresses,
                    null, queries.Success ? queries.Value : null, queriesUnreadable);
                var saved = queries.Success && !queriesUnreadable ? queries.Value.Queries : [];

                return ManagementReadResult<ProductQueryLinksDto>.Ok(new ProductQueryLinksDto
                {
                    ProductId = productId,
                    ProductType = typeName,
                    // The catalog keeps the order of the saved queries, one item each.
                    Queries = [.. catalog.SavedQueries.Select((query, i) => new ProductQueryLinksItemDto
                    {
                        Id = i < saved.Count ? saved[i].Id : null,
                        Name = query.Name,
                        Links = [.. query.Links.Select(LogSavedQueriesDtoMapper.ToPageLink)],
                    })],
                    UnreadableRows = catalog.UnreadableRows.Count > 0 ? catalog.UnreadableRows : null,
                });
            });


        // === The masking rules of all types ===

        public ManagementReadResult<LogMaskingRulesDto> GetMaskingRules(ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => ManagementReadResult<LogMaskingRulesDto>.Ok(MaskingDto()));

        public PolicyWriteResult<LogMaskingRulesDto> SetMaskingRules(SetLogMaskingRulesRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                var errors = new ProductLogsDtoMapper.Errors();
                var rules = ProductLogsDtoMapper.ToMaskingRules(request?.Rules, "rules", errors);

                if (errors.Any)
                    return PolicyWriteResult<LogMaskingRulesDto>.Fail(PolicyWriteOutcome.Invalid, errors.ToDictionary());

                var result = _model.SetGlobalMasking(rules, initiator, request?.ExpectedRevision);

                return result.Success
                    ? PolicyWriteResult<LogMaskingRulesDto>.Ok(MaskingDto())
                    : Fail<LogMaskingRulesDto, IReadOnlyList<LogMaskingRule>>(result);
            });

        private LogMaskingRulesDto MaskingDto()
        {
            var (rules, revision) = _model.GetGlobalMasking();

            return new LogMaskingRulesDto
            {
                Rules = [.. rules.Select(ProductLogsDtoMapper.ToDto)],
                Revision = revision,
                UnreadableRows = _model.IsRowUnreadable(ProductLogsService.LogSettingsRowKey) ? [ProductLogsService.LogSettingsRowKey] : null,
            };
        }


        // === Folder tenants ===

        public ManagementReadResult<FolderLogTenantDto> GetFolderTenant(Guid folderId, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Read(caller, access, () => _folders.TryGetValue(folderId, out _)
                ? ManagementReadResult<FolderLogTenantDto>.Ok(FolderTenantDto(folderId, _model.GetFolderTenant(folderId)))
                : ManagementReadResult<FolderLogTenantDto>.Fail(ManagementReadOutcome.NotFound));

        public PolicyWriteResult<FolderLogTenantDto> SetFolderTenant(Guid folderId, SetFolderLogTenantRequestDto request, ClaimsPrincipal caller, IProductLogsAccess access = null) =>
            Write(caller, access, initiator =>
            {
                if (!_folders.TryGetValue(folderId, out _))
                    return PolicyWriteResult<FolderLogTenantDto>.Fail(PolicyWriteOutcome.NotFound);

                if (!ProductLogsDtoMapper.TryParseTenant(request?.Tenant, out var tenant))
                    return Invalid<FolderLogTenantDto>("tenant", ProductLogsDtoMapper.TenantMessage);

                return ToWrite(_model.SetFolderTenant(folderId, tenant, initiator), set => FolderTenantDto(folderId, set));
            });


        // === Admission and the envelopes ===

        // The token rule unless the caller supplies its own (the admin page's cookie twin, #2043).
        private IProductLogsAccess AccessOf(ClaimsPrincipal caller, IProductLogsAccess access) =>
            access ?? new TokenProductLogsAccess(_authorization, caller);

        private ManagementReadResult<T> Read<T>(ClaimsPrincipal caller, IProductLogsAccess access, Func<ManagementReadResult<T>> read) =>
            AccessOf(caller, access).CanRead
                ? read()
                : ManagementReadResult<T>.Fail(ManagementReadOutcome.Forbidden, message: NotAdminMessage);

        // Admission first, before the body is looked at (the area's rule). The initiator names the token's owner or the
        // web user (ChangeSetRecorder.InitiatorOf reads both).
        private PolicyWriteResult<T> Write<T>(ClaimsPrincipal caller, IProductLogsAccess access, Func<HSMServer.Core.TableOfChanges.InitiatorInfo,PolicyWriteResult<T>> write) =>
            AccessOf(caller, access).CanWrite
                ? write(ChangeSetRecorder.InitiatorOf(caller, _users))
                : PolicyWriteResult<T>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

        private static ManagementReadResult<TDto> ToRead<T, TDto>(ProductLogsResult<T> result, Func<T, TDto> map) =>
            result.Outcome switch
            {
                ProductLogsOutcome.Ok => ManagementReadResult<TDto>.Ok(map(result.Value)),
                ProductLogsOutcome.NotFound => ManagementReadResult<TDto>.Fail(ManagementReadOutcome.NotFound),
                ProductLogsOutcome.Invalid => ManagementReadResult<TDto>.Fail(ManagementReadOutcome.ValidationFailed, result.Errors),
                _ => ManagementReadResult<TDto>.Fail(ManagementReadOutcome.Unavailable, message: result.Message),
            };

        private static PolicyWriteResult<TDto> ToWrite<T, TDto>(ProductLogsResult<T> result, Func<T, TDto> map) =>
            result.Success ? PolicyWriteResult<TDto>.Ok(map(result.Value)) : Fail<TDto, T>(result);

        private static PolicyWriteResult<TDto> Fail<TDto, T>(ProductLogsResult<T> result) =>
            result.Outcome switch
            {
                ProductLogsOutcome.NotFound => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.NotFound, message: result.Message),
                ProductLogsOutcome.Invalid => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.Invalid, result.Errors),
                _ => PolicyWriteResult<TDto>.Fail(PolicyWriteOutcome.Conflict, message: result.Message),
            };

        private static PolicyWriteResult<T> Invalid<T>(string key, string message) =>
            PolicyWriteResult<T>.Fail(PolicyWriteOutcome.Invalid, new Dictionary<string, string[]> { [key] = [message] });

        private LogProductTypeDto TypeDto(LogProductType type) => ProductLogsDtoMapper.ToDto(type, _model.ProductsOfType(type.Name));

        // A folder whose stored tenant cannot be read shows no tenant, never the default it would read as.
        private FolderLogTenantDto FolderTenantDto(Guid folderId, LogTenant? tenant)
        {
            var key = ProductLogsService.FolderTenantRowKey(folderId);

            if (_model.IsRowUnreadable(key))
                return new FolderLogTenantDto { FolderId = folderId, UnreadableRows = [key] };

            return new FolderLogTenantDto
            {
                FolderId = folderId,
                Tenant = (tenant ?? _store.DefaultTenant).ToString(),
                IsDefault = tenant is null,
            };
        }
    }
}
