using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using HSMServer.Core.Cache;
using HSMServer.Core.DataLayer;
using HSMServer.Core.Journal;
using HSMServer.Core.LogSensors;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs.Vrl;
using HSMServer.Core.TableOfChanges;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.Core.ProductLogs
{
    public enum ProductLogsOutcome
    {
        Ok,
        NotFound,

        // Field-keyed messages in Errors.
        Invalid,

        // The change contradicts the state (a name another product holds, a type in use, a tenant fixed by logs in
        // use) or did not reach the database; Message says which.
        Conflict,
    }


    public sealed record ProductLogsResult<T>(T Value, ProductLogsOutcome Outcome, IDictionary<string, string[]> Errors, string Message)
    {
        public bool Success => Outcome == ProductLogsOutcome.Ok;

        public static ProductLogsResult<T> Ok(T value) => new(value, ProductLogsOutcome.Ok, null, null);

        public static ProductLogsResult<T> NotFound() => new(default, ProductLogsOutcome.NotFound, null, null);

        // Not found, saying what: a part of something that exists (a row of a product), not the product itself.
        public static ProductLogsResult<T> NotFound(string message) => new(default, ProductLogsOutcome.NotFound, null, message);

        public static ProductLogsResult<T> Invalid(IDictionary<string, string[]> errors) => new(default, ProductLogsOutcome.Invalid, errors, null);

        public static ProductLogsResult<T> Invalid(string key, string message) => Invalid(new Dictionary<string, string[]> { [key] = [message] });

        public static ProductLogsResult<T> Conflict(string message) => new(default, ProductLogsOutcome.Conflict, null, message);
    }


    /// <summary>A source in effect for a product: its own, its type's, or a convention source it did not list.</summary>
    /// <summary>
    /// A source of the product's host configuration. <see cref="ModuleFolder"/> is set only on the sources the server
    /// generates from the product's module table and its type's tree (#2118): the composer knows them by it, never by
    /// their id, so no source an administrator wrote or a stored row holds is taken for one.
    /// </summary>
    public sealed record EffectiveLogSource(LogSource Source, bool FromProductType, bool Implicit, ModuleFolderSource ModuleFolder = null);


    /// <summary>
    /// The module and kind a generated module-folder source reads (#2118), the parsing the kind chose (null: none) and, for
    /// a folder a collector reported from one host (part 4), that host: only it reads the source. <see cref="Declared"/>:
    /// the kind is one the module declared through its collector (part 5c), its parsing the declaration's start pattern and
    /// VRL; otherwise it is a kind of the type's tree.
    /// </summary>
    public sealed record ModuleFolderSource(string Module, string Kind, LogParsing Parsing, string Host = null, bool Declared = false);


    /// <summary>
    /// A kind a row of the module table is read through (#2118): a kind of its module in the type's tree, or, on a reported
    /// row, a kind its module declared that the tree has no kind of that name for (part 5c). <see cref="Parsing"/> is the
    /// type's parsing the kind chose, or the declaration's start pattern and VRL (null: none).
    /// </summary>
    public sealed record ModuleRowKind(string Name, string Mask, LogParsing Parsing, bool Declared);


    /// <summary>The log model of a product as it is in effect.</summary>
    public sealed record ProductLogsView(Guid ProductId, string ProductName, LogTenant Tenant, ProductLogs Model,
        IReadOnlyList<EffectiveLogSource> EffectiveSources)
    {
        /// <summary>
        /// The stored rows the view comes from that could not be read or parsed (the product's own, its folder's tenant,
        /// its type): what the view shows in their place is not what is stored, and none of them is overwritten.
        /// </summary>
        public IReadOnlyList<string> UnreadableRows { get; init; } = [];

        /// <summary>
        /// The revision of the product's type when the view was made; null without a type, or when the type's row cannot be
        /// read. A sources write passes it back as expectedTypeRevision (#2043): the ids of the type's sources it switches
        /// off are those of this revision.
        /// </summary>
        public long? ProductTypeRevision { get; init; }
    }


    /// <summary>A log name of any product: the first name (its own), an extra one, or one left by a deleted product.</summary>
    public sealed record LogNameView(string Name, LogTenant? Tenant, Guid ProductId, string ProductName, bool IsOwnName, LogNameOrigin? Origin, bool Orphaned);


    /// <summary>
    /// A root product as the admin page lists it (#2043): its folder, its product type and whether its logs are in use (a
    /// type, a name beyond its own, or a source). Unreadable: its stored row cannot be read, so the rest is not what is stored.
    /// </summary>
    public sealed record ProductLogsSummary(Guid ProductId, string ProductName, Guid? FolderId, string ProductType, bool HasLogs, bool Unreadable);


    /// <summary>
    /// The rules a preview of a type runs (#2043): the masking of all types and the type with the draft in it, the index of
    /// the type's first masking rule that comes from the draft, and the type's products (whose lines a preview may read).
    /// </summary>
    public sealed record LogPreviewRules(LogRuleSet Rules, int DraftMaskingFrom, IReadOnlyList<Guid> Products);


    /// <summary>
    /// The log model of products (#2037, ADR-0026): the product type and log names of each root product, the log sources of
    /// products and product types, the parsing, masking and class rules of each type, the masking rules of all types and
    /// the tenant of each folder. Kept in memory, stored in rows of its own (see <see cref="ProductLogsEntity"/>), changed
    /// through this class only. Every change runs under one lock, writes the database first and publishes only after the
    /// write landed. Every change leaves `productLogs` journal records. Authorization is the caller's (administrators only).
    ///
    /// A log name belongs to one product: the names share one namespace with root product names, held by the cache
    /// (<see cref="ITreeValuesCache.TryClaimLogName"/>). A product with logs in use also has its own name claimed, so a
    /// deleted product's names stay reserved (orphaned) until an administrator releases them.
    /// </summary>
    /// <summary>The log names the products a reader sees give it, per tenant (the read gate, #2039).</summary>
    public interface ILogReadableNames
    {
        IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> GetReadableNames(IEnumerable<Guid> productIds);
    }


    /// <summary>The log folders the modules of a product report through their collectors (#2118, part 4).</summary>
    public interface IModuleFolderReports
    {
        /// <summary>
        /// Takes the log folder <paramref name="module"/> reported from <paramref name="host"/> (null: the collector has no
        /// computer name, and the folder is read on every host) for the root product <paramref name="productId"/>, with the
        /// kinds the module declared (part 5a; null or empty: none). Returns what was refused (the whole report, or the
        /// declared kinds that were left out while the rest was taken), or null when all of it was taken. A failure of the
        /// server's own (the database refused the write) is thrown.
        /// </summary>
        string ReportModuleFolder(Guid productId, string host, string module, string folder, InitiatorInfo initiator,
            IReadOnlyList<LogDeclaredKind> declaredKinds = null);
    }


    public sealed class ProductLogsService : IDisposable, ILogReadableNames, IModuleFolderReports
    {
        public const string JournalEnviroment = "Product logs";

        // The keys of the stored rows, as the database reports a row it cannot read. A row that failed to read or parse is
        // in _unreadableRows: no write path replaces or removes it, and every view built from it says so.
        public const string LogSettingsRowKey = "LogSettings_";

        public static string ProductRowKey(Guid productId) => "ProductLogs_" + productId;

        public static string TypeRowKey(string name) => "LogProductType_" + name;

        public static string FolderTenantRowKey(Guid folderId) => "FolderLogTenant_" + folderId;

        public static string TypeSensorsRowKey(string name) => "LogTypeSensors_" + name;

        public static string TypeQueriesRowKey(string name) => "LogTypeQueries_" + name;

        private static string UnreadableMessage(string key) =>
            $"The stored row {key} cannot be read: it is kept as it is, and not replaced or removed until an administrator has repaired or removed it in the database.";

        // The journal entity of the settings that belong to no product, type or folder.
        public static readonly Guid GlobalSettingsEntityId = new("8a1d4f3e-2037-4c0b-9a6e-6c0d1f5e2037");

        private static readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private readonly object _lock = new();

        private readonly IDatabaseCore _database;
        private readonly ITreeValuesCache _cache;
        private readonly IJournalService _journal;
        private readonly ILogStoreSettings _store;
        private readonly Func<DateTime> _clock;

        private readonly Dictionary<Guid, ProductLogs> _products = [];
        private readonly Dictionary<string, LogProductType> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, LogTenant> _folderTenants = [];

        // The log-based sensors of each type that has any (#2041), from their own rows.
        private readonly Dictionary<string, LogTypeSensors> _typeSensors = new(StringComparer.Ordinal);

        // The saved queries of each type that has any (#2043), from their own rows.
        private readonly Dictionary<string, LogTypeQueries> _typeQueries = new(StringComparer.Ordinal);

        // The name and the folder of every root product as this service last saw them: a rename and a folder move are
        // told apart from other updates by them.
        private readonly Dictionary<Guid, (string Name, Guid? Folder)> _lastSeen = [];

        private readonly HashSet<string> _unreadableRows = new(StringComparer.Ordinal);

        private IReadOnlyList<LogMaskingRule> _globalMasking = [];
        private long _globalMaskingRevision;
        private long _journalTicks;


        /// <summary>Raised after a change of what the transforms are generated from (types, rules, masking of all types).</summary>
        public event Action RulesChanged;

        /// <summary>Raised after a change of what an agent of the product reads (step 3 sends it a new host configuration).</summary>
        public event Action<Guid> SourcesChanged;


        public ProductLogsService(IDatabaseCore database, ITreeValuesCache cache, IJournalService journal, ILogStoreSettings store,
            Func<DateTime> clock = null)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _journal = journal ?? throw new ArgumentNullException(nameof(journal));
            _store = store ?? new UnconfiguredLogStore();
            _clock = clock ?? (() => DateTime.UtcNow);

            Load();

            _cache.ChangeProductEvent += ChangeProductHandler;
        }

        public void Dispose() => _cache.ChangeProductEvent -= ChangeProductHandler;


        /// <summary>The keys of stored rows that could not be read: kept as they are, never overwritten.</summary>
        public IReadOnlyCollection<string> UnreadableRows
        {
            get
            {
                lock (_lock)
                    return [.. _unreadableRows];
            }
        }

        /// <summary>Whether the stored row of this key could not be read or parsed.</summary>
        public bool IsRowUnreadable(string key)
        {
            lock (_lock)
                return _unreadableRows.Contains(key);
        }


        // === Products ===

        public ProductLogsResult<ProductLogsView> GetProduct(Guid productId)
        {
            lock (_lock)
                return TryGetRoot(productId, out var product) ? ProductLogsResult<ProductLogsView>.Ok(ViewOf(product)) : ProductLogsResult<ProductLogsView>.NotFound();
        }

        /// <summary>Every root product with its type and whether its logs are in use, ordered by name (the admin page's picker, #2043).</summary>
        public IReadOnlyList<ProductLogsSummary> GetProducts()
        {
            lock (_lock)
                return [.. _cache.GetProducts()
                    .Where(p => p.IsRoot)
                    .Select(p =>
                    {
                        _products.TryGetValue(p.Id, out var model);

                        return new ProductLogsSummary(p.Id, p.DisplayName, p.FolderId, model?.ProductType, model?.HasLogs ?? false,
                            IsRowUnreadable(ProductRowKey(p.Id)));
                    })
                    .OrderBy(p => p.ProductName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.ProductId)];
        }

        public ProductLogsResult<ProductLogsView> SetProductType(Guid productId, string typeName, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                typeName = string.IsNullOrEmpty(typeName) ? null : typeName;

                if (typeName is not null && _unreadableRows.Contains(TypeRowKey(typeName)))
                    return ProductLogsResult<ProductLogsView>.Conflict(UnreadableMessage(TypeRowKey(typeName)));

                if (typeName is not null && !_types.ContainsKey(typeName))
                    return ProductLogsResult<ProductLogsView>.Invalid("productType", $"There is no product type '{typeName}'.");

                var current = ModelOf(product);

                if (current.ProductType == typeName)
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                var next = current with { ProductType = typeName };

                if (ProductLogsValidator.ChannelConflicts(EffectiveSources(next).Select(s => s.Source)) is { Count: > 0 } conflicts)
                    return ProductLogsResult<ProductLogsView>.Invalid(new Dictionary<string, string[]> { ["productType"] = [.. conflicts] });

                if (AdministratorSourcesProblem(current, TypeOfModel(current), next, TypeOfModel(next)) is { } tooMany)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType", $"The product type is refused: {tooMany}.");

                if (Save(product, next, initiator, [new("Product type", current.ProductType ?? "", typeName ?? "")]) is { } failure)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                SourcesChanged?.Invoke(productId);
                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }

        /// <summary>Attaches a log name to a product; a name another product holds (as its name or a log name) is refused.</summary>
        public ProductLogsResult<ProductLogsView> AddLogName(Guid productId, string name, LogTenant? tenant, InitiatorInfo initiator,
            LogNameOrigin origin = LogNameOrigin.Administrator)
        {
            if (ProductLogsValidator.CheckLogName(name) is { } problem)
                return ProductLogsResult<ProductLogsView>.Invalid("name", problem);

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                var current = ModelOf(product);

                // The own name in another tenant, or found in the store (which marks the product's logs in use), is an entry.
                if (name == product.DisplayName && origin != LogNameOrigin.Store && (tenant is null || tenant == TenantOf(product)))
                    return ProductLogsResult<ProductLogsView>.Invalid("name", $"'{name}' is the product's own name: it is its first log name already.");

                if (current.Names.Any(n => n.Name == name && n.Tenant == tenant))
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                if (!_cache.TryClaimLogName(name, productId, out var holder))
                    return ProductLogsResult<ProductLogsView>.Conflict(HolderMessage(name, holder));

                var next = current with { Names = [.. current.Names, new LogNameEntry(name, tenant, origin, _clock(), initiator?.Info ?? initiator?.Type.ToString())] };

                if (Save(product, next, initiator, [new("Log name", "", Describe(name, tenant))]) is { } failure)
                {
                    if (!current.Names.Any(n => n.Name == name) && name != product.DisplayName)
                        _cache.ReleaseLogName(name, productId);

                    return ProductLogsResult<ProductLogsView>.Conflict(failure);
                }

                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }

        /// <summary>Removes an extra log name (every tenant of it when <paramref name="tenant"/> is null); the own name stays.</summary>
        public ProductLogsResult<ProductLogsView> RemoveLogName(Guid productId, string name, LogTenant? tenant, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                var current = ModelOf(product);
                var removed = current.Names.Where(n => n.Name == name && (tenant is null || n.Tenant == tenant)).ToList();

                if (removed.Count == 0)
                    return name == product.DisplayName
                        ? ProductLogsResult<ProductLogsView>.Invalid("name", "The product's own name is its first log name and cannot be removed.")
                        : ProductLogsResult<ProductLogsView>.NotFound();

                var next = current with { Names = [.. current.Names.Except(removed)] };

                if (Save(product, next, initiator, [.. removed.Select(n => new JournalAppender.Change("Log name", Describe(n.Name, n.Tenant), ""))]) is { } failure)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                if (name != product.DisplayName && !next.Names.Any(n => n.Name == name))
                    _cache.ReleaseLogName(name, productId);

                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }

        /// <summary>
        /// Replaces the product's own sources and the sources of its type it switches off. Pass expectedRevision (of the
        /// product's log model, which counts every change of its type, names and sources) to refuse a change made over a
        /// newer one, and expectedTypeRevision (of its type, <see cref="ProductLogsView.ProductTypeRevision"/>) to refuse
        /// disabled ids chosen against an older type; a product without a type refuses any expectedTypeRevision.
        /// </summary>
        public ProductLogsResult<ProductLogsView> SetProductSources(Guid productId, IReadOnlyList<LogSource> sources,
            IReadOnlyList<string> disabledTypeSourceIds, InitiatorInfo initiator, long? expectedRevision = null, long? expectedTypeRevision = null)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                // A source without an id keeps the id of the source it matches (#2102): the id is the host's read position.
                var current = ModelOf(product);
                var errors = new ProductLogsValidator.Errors();
                var normalized = ProductLogsValidator.NormalizeSources(sources, ofType: false, errors, existing: current.Sources);
                var disabled = (disabledTypeSourceIds ?? []).Distinct(StringComparer.Ordinal).ToList();

                if (disabled.Count > ProductLogsValidator.MaxSources || disabled.Any(id => string.IsNullOrEmpty(id) || id.Length > 128))
                    errors.Add("disabledTypeSourceIds", "At most 100 ids of sources of the product's type.");

                if (errors.Any)
                    return ProductLogsResult<ProductLogsView>.Invalid(errors.ToDictionary());

                if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                    return ProductLogsResult<ProductLogsView>.Conflict(UnreadableMessage(ProductRowKey(product.Id)));

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<ProductLogsView>.Conflict(
                        $"The log model of product '{product.DisplayName}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                // The disabled ids name sources of the product's type: a change of the type since the read would make them
                // switch off a source the caller never saw. A product without a type has no type revision to expect.
                if (expectedTypeRevision is { } expectedType)
                {
                    long? typeRevision = current.ProductType is { } typeName && _types.TryGetValue(typeName, out var productType) ? productType.Revision : null;

                    if (typeRevision != expectedType)
                        return ProductLogsResult<ProductLogsView>.Conflict(typeRevision is null
                            ? $"The product type of product '{product.DisplayName}' changed meanwhile (it has none, the request expected revision {expectedType} of one): read it again."
                            : $"The product type '{current.ProductType}' of product '{product.DisplayName}' changed meanwhile (revision {typeRevision}, the request expected {expectedType}): read it again.");
                }

                var next = current with { Sources = normalized, DisabledTypeSourceIds = disabled };

                if (ProductLogsValidator.ChannelConflicts(EffectiveSources(next).Select(s => s.Source)) is { Count: > 0 } conflicts)
                    return ProductLogsResult<ProductLogsView>.Invalid(new Dictionary<string, string[]> { ["sources"] = [.. conflicts] });

                if (Save(product, next, initiator, SourceChanges(current.Sources, normalized, current.DisabledTypeSourceIds, disabled)) is { } failure)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                SourcesChanged?.Invoke(productId);
                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }


        /// <summary>
        /// Replaces the product's module table (#2118): module to log folder, rows an administrator enters. Pass
        /// expectedRevision (of the product's log model) to refuse a change made over a newer one. Each row is read through
        /// the kinds its module has in the product's type (one folder source per kind); a module without kinds is not read.
        /// </summary>
        public ProductLogsResult<ProductLogsView> SetModuleFolders(Guid productId, IReadOnlyList<LogModuleFolder> rows, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            var errors = new ProductLogsValidator.Errors();
            var normalized = ProductLogsValidator.NormalizeModuleFolders(rows, errors);

            if (errors.Any)
                return ProductLogsResult<ProductLogsView>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                    return ProductLogsResult<ProductLogsView>.Conflict(UnreadableMessage(ProductRowKey(product.Id)));

                var current = ModelOf(product);

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<ProductLogsView>.Conflict(
                        $"The log model of product '{product.DisplayName}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                static string Describe(LogModuleFolder row) => $"{row.Module}: {row.Folder}";

                // The rows the collectors reported (part 4) are theirs: kept as they are, after the administrator's.
                var reported = current.ModuleFolders.Where(row => row.IsReported).ToList();
                var before = current.ModuleFolders.Where(row => !row.IsReported).Select(Describe).ToList();
                var after = normalized.Select(Describe).ToList();
                var changes = before.Except(after, StringComparer.Ordinal).Select(r => new JournalAppender.Change("Module folder", r, ""))
                    .Concat(after.Except(before, StringComparer.Ordinal).Select(r => new JournalAppender.Change("Module folder", "", r)))
                    .ToList();

                if (changes.Count == 0)
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                var next = current with { ModuleFolders = [.. normalized, .. reported] };

                if (AdministratorSourcesProblem(current, TypeOfModel(current), next, TypeOfModel(next)) is { } tooMany)
                    return ProductLogsResult<ProductLogsView>.Invalid("modules", $"The module table is refused: {tooMany}.");

                if (Save(product, next, initiator, changes) is { } failure)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                SourcesChanged?.Invoke(productId);
                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }


        /// <summary>
        /// A module's log folder its collector reported (#2118, part 4): replaces the row the module reported from the same
        /// host before (host names compared case-insensitively, as the agents compare them; a report without a host replaces
        /// the module's row for every host), or adds one. The folder is checked as an administrator's is. A report of the
        /// folder the row holds already changes nothing, so a collector that reports at every start writes once.
        ///
        /// The kinds the module declared (part 5a, "declared kinds") are the module's whole declaration and replace the
        /// row's (a report without them leaves the row none). Each is checked as an administrator's kind and parsing are
        /// (<see cref="ProductLogsValidator.CheckDeclaredKinds"/>): a bad kind is left out alone, the folder and the other
        /// kinds are taken, and the answer names each kind left out (<c>kinds[i]...</c>).
        ///
        /// No cap on declared kinds ever refuses the folder (a 5a feature must not stop part 4's delivery). More than
        /// <see cref="ProductLogsValidator.MaxKindsPerModule"/> kinds in the report, a product whose reported rows would
        /// hold more than <see cref="ProductLogsValidator.MaxDeclaredKinds"/> kinds or
        /// <see cref="ProductLogsValidator.MaxDeclaredKindBytes"/> of their text, or (part 5c) whose module sources would pass
        /// <see cref="ProductLogsValidator.MaxKinds"/> with the report's kinds and not without them, leaves out all the kinds
        /// of the report: the folder is taken, the row has no declared kinds (those it had are cleared, so the kinds read are
        /// always the module's latest accepted declaration, or none), and the answer says the kinds were left out for the
        /// cap. A folder that passes <see cref="ProductLogsValidator.MaxKinds"/> without its kinds is refused, as before.
        /// The declared kinds of a row are read (part 5c): see <see cref="KindsOfRow"/>.
        /// </summary>
        public string ReportModuleFolder(Guid productId, string host, string module, string folder, InitiatorInfo initiator,
            IReadOnlyList<LogDeclaredKind> declaredKinds = null)
        {
            host = string.IsNullOrEmpty(host) ? null : host;
            declaredKinds ??= [];

            if (ProductLogsValidator.CheckReportedModuleFolder(host, module, folder) is { } problem)
                return $"The log folder report is refused: {problem}";

            var refusedKinds = new ProductLogsValidator.Errors();

            // Null: the report's kinds are left out for a cap, and the row has none.
            IReadOnlyList<LogDeclaredKind> takenKinds = null;
            string capProblem = null;

            if (declaredKinds.Count > ProductLogsValidator.MaxKindsPerModule)
                capProblem = $"the report declares {declaredKinds.Count} kinds, at most {ProductLogsValidator.MaxKindsPerModule} for a module";
            else
                takenKinds = ProductLogsValidator.CheckDeclaredKinds(declaredKinds, refusedKinds);

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return "The log folder report is refused: the key's product is not a root product.";

                if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                    return $"The log folder report is refused: {UnreadableMessage(ProductRowKey(product.Id))}";

                var current = ModelOf(product);
                var rows = current.ModuleFolders.ToList();
                var index = rows.FindIndex(row => row.IsReported && row.Module == module && string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase));
                var previousKinds = index >= 0 ? rows[index].DeclaredKinds : [];

                // The product-wide caps, over the kinds of the product's other reported rows and this row's as reported now.
                if (takenKinds is { Count: > 0 })
                {
                    var others = rows.Where((row, i) => row.IsReported && i != index).SelectMany(row => row.DeclaredKinds).ToList();
                    var kindCount = others.Count + takenKinds.Count;
                    var kindBytes = others.Concat(takenKinds).Sum(ProductLogsValidator.DeclaredKindBytes);

                    if (kindCount > ProductLogsValidator.MaxDeclaredKinds)
                        capProblem = $"the product's declared-kind cap is reached: its reported rows would hold {kindCount} declared kinds, at most {ProductLogsValidator.MaxDeclaredKinds}";
                    else if (kindBytes > ProductLogsValidator.MaxDeclaredKindBytes)
                        capProblem = $"the product's declared-kind cap is reached: their text would take about {kindBytes} bytes, at most {ProductLogsValidator.MaxDeclaredKindBytes}";

                    if (capProblem is not null)
                        takenKinds = null;
                }

                if (index < 0 && rows.Count(row => row.IsReported) >= ProductLogsValidator.MaxReportedModuleFolders)
                    return $"The log folder report is refused: the product has {ProductLogsValidator.MaxReportedModuleFolders} module folders reported by collectors, the most it takes.";

                // A cap clears the row's kinds (part 5c): kinds kept from an earlier report would go on being read as if the
                // module still declared them.
                var next = new LogModuleFolder { Module = module, Folder = folder, Origin = LogSourceOrigin.Collector, Host = host, DeclaredKinds = takenKinds ?? [] };
                var type = TypeOfModel(current);

                ProductLogs With(LogModuleFolder row)
                {
                    var changed = rows.ToList();

                    if (index < 0)
                        changed.Add(row);
                    else
                        changed[index] = row;

                    return current with { ModuleFolders = changed };
                }

                // The product's module sources, its declared kinds' included (part 5c). Past the cap with the report's kinds
                // and not without them, the kinds are left out and the folder is taken; past it without them, the report is
                // refused as before.
                var nextModel = With(next);

                if (ModuleSourcesProblem(current, type, nextModel, type) is { } tooMany)
                {
                    if (next.DeclaredKinds.Count == 0)
                        return $"The log folder report is refused: {tooMany}.";

                    var bare = next with { DeclaredKinds = [] };

                    if (ModuleSourcesProblem(current, type, With(bare), type) is { } bareTooMany)
                        return $"The log folder report is refused: {bareTooMany}.";

                    capProblem = tooMany;
                    next = bare;
                    nextModel = With(bare);
                }

                // What is answered once the folder was taken: the kinds left out for a cap, or each kind refused by its index.
                var partial = capProblem is not null
                    ? $"The log folder is taken; its {declaredKinds.Count} declared kinds are not stored and the row has none" +
                      (previousKinds.Count == 0 ? "" : $" (the {previousKinds.Count} it had are cleared)") + $": {capProblem}." +
                      (refusedKinds.Any ? $" Refused besides: {refusedKinds}" : "")
                    : refusedKinds.Any
                        ? $"The log folder is taken; {declaredKinds.Count - takenKinds.Count} of its {declaredKinds.Count} declared kinds are refused and not stored: {refusedKinds}"
                        : null;

                // The same report again changes nothing (a collector reports at every start); the answer is the same.
                if (index >= 0 && rows[index] == next)
                    return partial;

                var change = new JournalAppender.Change("Reported module folder", index < 0 ? "" : DescribeReported(rows[index]), DescribeReported(next));

                // A failure of the database is the server's own: thrown, so that the collector sends the report again.
                if (Save(product, nextModel, initiator, [change]) is { } failure)
                    throw new InvalidOperationException(failure);

                SourcesChanged?.Invoke(productId);
                return partial;
            }
        }

        // A reported row as the journal names it: the module, the host and the folder, then the kinds it declared (name and
        // mask; '+' marks a start pattern or VRL).
        private static string DescribeReported(LogModuleFolder row)
        {
            var text = $"{row.Module} on {row.Host ?? "every host"}: {row.Folder}";

            if (row.DeclaredKinds is not { Count: > 0 } kinds)
                return text;

            static string Parsing(LogDeclaredKind kind) =>
                (kind.StartPattern, kind.Vrl) switch
                {
                    (null, null) => "",
                    (not null, null) => " +start pattern",
                    (null, not null) => " +VRL",
                    _ => " +start pattern +VRL",
                };

            return $"{text}; declared kinds: {string.Join(", ", kinds.Select(k => $"{k.Name} ({k.Mask}{Parsing(k)})"))}";
        }

        /// <summary>
        /// Removes a row a module's collector reported (#2118; owner decision 2026-12-09): the row of <paramref name="module"/>
        /// reported from <paramref name="host"/>, compared as a report compares it (case-insensitively), or, with no host,
        /// the module's row for every host, with the kinds it declared (part 5a). Nothing else expires a reported row. If the
        /// module reports again, its row comes back: that is expected. A row for every host that was set aside only because
        /// the module reported per host is read again once the last per-host row of the module is gone. Pass
        /// expectedRevision (of the product's log model) to refuse a change made over a newer one. A row that does not exist is the not-found that names it.
        /// </summary>
        public ProductLogsResult<ProductLogsView> RemoveReportedModuleFolder(Guid productId, string module, string host, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            host = string.IsNullOrEmpty(host) ? null : host;

            if (string.IsNullOrEmpty(module))
                return ProductLogsResult<ProductLogsView>.Invalid("module", "The module of the reported row to remove is required.");

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                    return ProductLogsResult<ProductLogsView>.Conflict(UnreadableMessage(ProductRowKey(product.Id)));

                var current = ModelOf(product);

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<ProductLogsView>.Conflict(
                        $"The log model of product '{product.DisplayName}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                var rows = current.ModuleFolders.ToList();
                var index = rows.FindIndex(row => row.IsReported && row.Module == module && string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase));

                if (index < 0)
                    return ProductLogsResult<ProductLogsView>.NotFound(
                        $"Product '{product.DisplayName}' has no folder reported by module '{module}' {(host is null ? "for every host" : $"from host '{host}'")}.");

                var removed = rows[index];
                rows.RemoveAt(index);

                if (Save(product, current with { ModuleFolders = rows }, initiator,
                        [new("Reported module folder", DescribeReported(removed), "")]) is { } failure)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                SourcesChanged?.Invoke(productId);
                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }


        // === Names of all products ===

        /// <summary>Every log name: each product's own name, its extra names, and the names left by deleted products.</summary>
        public IReadOnlyList<LogNameView> GetLogNames(bool orphanedOnly = false)
        {
            lock (_lock)
            {
                var names = new List<LogNameView>();

                if (!orphanedOnly)
                    foreach (var product in _cache.GetProducts().Where(p => p.IsRoot))
                        names.Add(new LogNameView(product.DisplayName, null, product.Id, product.DisplayName, true, null, false));

                foreach (var model in _products.Values)
                {
                    var orphaned = model.OrphanedAt is not null;

                    if (orphanedOnly && !orphaned)
                        continue;

                    var productName = orphaned ? model.LastSeenOwnName : _cache.GetProduct(model.ProductId)?.DisplayName;

                    if (orphaned)
                        names.Add(new LogNameView(model.LastSeenOwnName, null, model.ProductId, productName, true, null, true));

                    foreach (var entry in model.Names)
                        names.Add(new LogNameView(entry.Name, entry.Tenant, model.ProductId, productName, false, entry.Origin, orphaned));
                }

                return [.. names.OrderBy(n => n.Name, StringComparer.Ordinal).ThenBy(n => n.ProductId)];
            }
        }

        /// <summary>
        /// The product each value of the name field found in a tenant belongs to (the Store tab's volumes, #2043): the root
        /// product that holds the name and reads it in that tenant (a log name of it, or its own name in its own tenant).
        /// A value attached to no product is left out.
        /// </summary>
        public IReadOnlyDictionary<(LogTenant Tenant, string Name), (Guid ProductId, string ProductName)> ProductsOfStoreNames(
            IEnumerable<(LogTenant Tenant, string Name)> values)
        {
            ArgumentNullException.ThrowIfNull(values);

            var products = new Dictionary<(LogTenant, string), (Guid, string)>();

            lock (_lock)
            {
                foreach (var (tenant, name) in values)
                {
                    if (string.IsNullOrEmpty(name) || products.ContainsKey((tenant, name)))
                        continue;

                    if (_cache.GetNameHolder(name) is not { } holder || !TryGetRoot(holder, out var product))
                        continue;

                    var model = ModelOf(product);
                    var reads = model.Names.Any(n => n.Name == name && (n.Tenant ?? TenantOf(product)) == tenant)
                                || name == product.DisplayName && tenant == TenantOf(product);

                    if (reads)
                        products[(tenant, name)] = (product.Id, product.DisplayName);
                }
            }

            return products;
        }

        /// <summary>
        /// The log names a reader of these root products reads, per tenant (the read gate, #2039): each product's own name
        /// in its tenant and its other names in theirs, each once, ordered ordinally. A product whose stored row cannot be
        /// read gives its own name only. Unknown ids, products that are not roots, and the names deleted products left
        /// (orphaned) give nothing: those lines are for administrators.
        /// </summary>
        public IReadOnlyDictionary<LogTenant, IReadOnlyList<string>> GetReadableNames(IEnumerable<Guid> productIds)
        {
            ArgumentNullException.ThrowIfNull(productIds);

            lock (_lock)
            {
                var names = new Dictionary<LogTenant, SortedSet<string>>();

                void Add(LogTenant tenant, string name)
                {
                    if (string.IsNullOrEmpty(name))
                        return;

                    if (!names.TryGetValue(tenant, out var set))
                        names[tenant] = set = new SortedSet<string>(StringComparer.Ordinal);

                    set.Add(name);
                }

                foreach (var id in productIds.Distinct())
                {
                    if (!TryGetRoot(id, out var product))
                        continue;

                    var tenant = TenantOf(product);

                    Add(tenant, product.DisplayName);

                    if (_unreadableRows.Contains(ProductRowKey(id)) || !_products.TryGetValue(id, out var model) || model.OrphanedAt is not null)
                        continue;

                    foreach (var entry in model.Names)
                        Add(entry.Tenant ?? tenant, entry.Name);
                }

                return names.ToDictionary(p => p.Key, p => (IReadOnlyList<string>)[.. p.Value]);
            }
        }

        /// <summary>Releases every name a deleted product left: a new product may then take them.</summary>
        public ProductLogsResult<IReadOnlyList<string>> ReleaseOrphanedNames(Guid deletedProductId, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (_unreadableRows.Contains(ProductRowKey(deletedProductId)))
                    return ProductLogsResult<IReadOnlyList<string>>.Conflict(UnreadableMessage(ProductRowKey(deletedProductId)));

                if (!_products.TryGetValue(deletedProductId, out var model) || model.OrphanedAt is null)
                    return ProductLogsResult<IReadOnlyList<string>>.NotFound();

                try
                {
                    _database.RemoveProductLogs(deletedProductId);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"The log model of the deleted product {deletedProductId} could not be removed");
                    return ProductLogsResult<IReadOnlyList<string>>.Conflict("The names could not be released: the database refused the change.");
                }

                _products.Remove(deletedProductId);

                var released = NamesOf(model).ToList();

                foreach (var name in released)
                    _cache.ReleaseLogName(name, deletedProductId);

                Journal(deletedProductId, null, model.LastSeenOwnName, initiator,
                    [.. released.Select(n => new JournalAppender.Change("Orphaned log name released", n, ""))]);

                return ProductLogsResult<IReadOnlyList<string>>.Ok(released);
            }
        }


        // === Product types ===

        public IReadOnlyList<LogProductType> GetProductTypes()
        {
            lock (_lock)
                return [.. _types.Values.OrderBy(t => t.Name, StringComparer.Ordinal)];
        }

        /// <summary>A type whose stored row cannot be read is a conflict naming the row, never "not found".</summary>
        public ProductLogsResult<LogProductType> GetProductType(string name)
        {
            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                return name is not null && _types.TryGetValue(name, out var type) ? ProductLogsResult<LogProductType>.Ok(type) : ProductLogsResult<LogProductType>.NotFound();
            }
        }

        // Under the lock: the conflict of a type whose stored row cannot be read, null otherwise.
        private ProductLogsResult<LogProductType> UnreadableType(string name) =>
            name is not null && _unreadableRows.Contains(TypeRowKey(name)) ? ProductLogsResult<LogProductType>.Conflict(UnreadableMessage(TypeRowKey(name))) : null;

        public IReadOnlyList<Guid> ProductsOfType(string name)
        {
            lock (_lock)
                return [.. _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name).Select(p => p.ProductId)];
        }

        public ProductLogsResult<LogProductType> CreateType(string name, string description, InitiatorInfo initiator)
        {
            var errors = new ProductLogsValidator.Errors();

            if (ProductLogsValidator.CheckTypeName(name) is { } problem)
                errors.Add("name", problem);

            CheckDescription(description, errors);

            if (errors.Any)
                return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (_types.ContainsKey(name))
                    return ProductLogsResult<LogProductType>.Conflict($"The product type '{name}' exists already.");

                var type = new LogProductType { Name = name, Description = description, Revision = 1 };

                return SaveType(null, type, initiator, [new("Product type", "", name)]);
            }
        }

        public ProductLogsResult<LogProductType> UpdateTypeDescription(string name, string description, InitiatorInfo initiator)
        {
            var errors = new ProductLogsValidator.Errors();
            CheckDescription(description, errors);

            if (errors.Any)
                return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogProductType>.NotFound();

                if (current.Description == description)
                    return ProductLogsResult<LogProductType>.Ok(current);

                return SaveType(current, current with { Description = description, Revision = current.Revision + 1 }, initiator,
                    [new("Description", current.Description ?? "", description ?? "")]);
            }
        }

        public ProductLogsResult<LogProductType> DeleteType(string name, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogProductType>.NotFound();

                // A deleted product's model keeps its type but cannot be given another: it does not hold the type.
                var users = _products.Values.Where(p => p.ProductType == name && p.OrphanedAt is null).ToList();

                if (users.Count > 0)
                    return ProductLogsResult<LogProductType>.Conflict(
                        $"The product type '{name}' is the type of {users.Count} product(s) ({string.Join(", ", users.Take(10).Select(p => NameOf(p)))}): set another type on them first.");

                try
                {
                    _database.RemoveLogProductType(name);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"The product type {name} could not be removed");
                    return ProductLogsResult<LogProductType>.Conflict("The product type could not be removed: the database refused the change.");
                }

                _types.Remove(name);
                Journal(TypeEntityId(name), null, $"product type {name}", initiator, [new("Product type", name, "")]);
                RulesChanged?.Invoke();

                // Its log-based sensors go with it: a type created again under the name starts without them. A row that
                // cannot be read is left as it is.
                if (_typeSensors.Remove(name, out var sensors) && sensors.Definitions.Count > 0)
                {
                    try
                    {
                        _database.RemoveLogTypeSensors(name);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, $"The log-based sensors of the deleted product type {name} could not be removed: they come back with a type of that name");
                    }
                }

                // So do its saved queries (#2043); a row that cannot be read is left as it is.
                if (_typeQueries.Remove(name))
                {
                    try
                    {
                        _database.RemoveLogTypeQueries(name);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, $"The saved queries of the deleted product type {name} could not be removed: they come back with a type of that name");
                    }
                }

                return ProductLogsResult<LogProductType>.Ok(current);
            }
        }

        /// <summary>Replaces the sources of a type. Pass expectedRevision (of the type) to refuse a change made over a newer one.</summary>
        public ProductLogsResult<LogProductType> SetTypeSources(string name, IReadOnlyList<LogSource> sources, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogProductType>.NotFound();

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<LogProductType>.Conflict(
                        $"The product type '{name}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                var errors = new ProductLogsValidator.Errors();
                var normalized = ProductLogsValidator.NormalizeSources(sources, ofType: true, errors, existing: current.Sources);

                if (errors.Any)
                    return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

                var next = current with { Sources = normalized, Revision = current.Revision + 1 };

                if (ProductLogsValidator.ChannelConflicts(normalized) is { Count: > 0 } own)
                    return ProductLogsResult<LogProductType>.Invalid(new Dictionary<string, string[]> { ["sources"] = [.. own] });

                // A channel the type takes must not be one a product of the type reads already.
                var conflicts = new List<string>();

                foreach (var product in _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name))
                    foreach (var conflict in ProductLogsValidator.ChannelConflicts(EffectiveSources(product, next).Select(s => s.Source)))
                        conflicts.Add($"Product '{NameOf(product)}': {conflict}");

                if (conflicts.Count > 0)
                    return ProductLogsResult<LogProductType>.Invalid(new Dictionary<string, string[]> { ["sources"] = [.. conflicts.Take(20)] });

                var result = SaveType(current, next, initiator, SourceChanges(current.Sources, normalized, [], []), rulesChanged: false);

                if (result.Success)
                    foreach (var productId in ProductsOfTypeUnlocked(name))
                        SourcesChanged?.Invoke(productId);

                return result;
            }
        }

        /// <summary>
        /// Replaces the rule set of a type. Checked here first (shapes, reserved fields, storage classes); a set that fails
        /// changes nothing. What passes is generated into transforms; a regular expression the generator's target refuses is
        /// reported there and the target keeps its last good configuration.
        /// </summary>
        public ProductLogsResult<LogProductType> SetTypeRules(string name, LogTypeRules rules, long? expectedRevision, InitiatorInfo initiator)
        {
            var errors = new ProductLogsValidator.Errors();
            rules = WithRuleIds(rules ?? new LogTypeRules());
            ProductLogsValidator.CheckRules(rules, _store.StorageClasses, errors);

            if (errors.Any)
                return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogProductType>.NotFound();

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<LogProductType>.Conflict(
                        $"The product type '{name}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                var next = current with
                {
                    ParsingRules = rules.ParsingRules,
                    MaskingRules = rules.MaskingRules,
                    ClassRoutes = rules.ClassRoutes,
                    DefaultClass = rules.DefaultClass,
                    Revision = current.Revision + 1,
                };

                ProductLogsValidator.CheckHostRules(new LogRuleSet(_globalMasking, [next]), "rules", errors);

                if (errors.Any)
                    return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

                var changes = new List<JournalAppender.Change>();
                AddRuleChange(changes, "Parsing rules", current.ParsingRules, next.ParsingRules);
                AddRuleChange(changes, "Masking rules", current.MaskingRules, next.MaskingRules);
                AddRuleChange(changes, "Class routes", current.ClassRoutes, next.ClassRoutes);

                if (current.DefaultClass != next.DefaultClass)
                    changes.Add(new("Default storage class", current.DefaultClass ?? "", next.DefaultClass ?? ""));

                if (changes.Count == 0)
                    return ProductLogsResult<LogProductType>.Ok(current);

                return SaveType(current, next, initiator, changes);
            }
        }


        /// <summary>
        /// Replaces the tree of a type (#2118): its modules with their kinds, and the parsings the kinds choose. Each
        /// parsing's VRL is checked as the agents check VRL (the deny-list, at most 64 KiB, no <c>SECRET[</c>). Pass
        /// expectedRevision (of the type) to refuse a change made over a newer one. The products of the type with module
        /// rows get a new host configuration; the others' do not change.
        /// <paramref name="switchedOffKinds"/> (#2118 part 5e) are the declared kinds switched off on the type, written in the
        /// same row, revision and journal as the tree; null keeps the type's list as it is (a caller that predates it), an
        /// empty list switches every one on again.
        /// </summary>
        public ProductLogsResult<LogProductType> SetTypeModules(string name, IReadOnlyList<LogTypeModule> modules, IReadOnlyList<LogParsing> parsings,
            long? expectedRevision, InitiatorInfo initiator, IReadOnlyList<LogSwitchedOffKind> switchedOffKinds = null)
        {
            var errors = new ProductLogsValidator.Errors();
            modules = [.. (modules ?? []).Select(m => m is null ? null : m with { Kinds = m.Kinds ?? [] })];
            parsings ??= [];
            ProductLogsValidator.CheckTypeModules(modules, parsings, errors);
            ProductLogsValidator.CheckSwitchedOffKinds(switchedOffKinds, errors);

            if (errors.Any)
                return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogProductType>.NotFound();

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<LogProductType>.Conflict(
                        $"The product type '{name}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.");

                // Each parsing is a program of its own on the hosts (a remap in the file of each kind that chose it), checked
                // above as the agents check it; the type's shared pipeline does not change with the tree.
                var next = current with
                {
                    Modules = modules,
                    Parsings = parsings,
                    SwitchedOffKinds = switchedOffKinds ?? current.SwitchedOffKinds,
                    Revision = current.Revision + 1,
                };

                var changes = new List<JournalAppender.Change>();
                AddRuleChange(changes, "Modules and kinds", current.Modules, next.Modules);
                AddRuleChange(changes, "Parsings", current.Parsings, next.Parsings);

                if (!current.SwitchedOffKinds.SequenceEqual(next.SwitchedOffKinds))
                    changes.Add(new("Switched-off kinds", DescribeSwitchedOff(current.SwitchedOffKinds), DescribeSwitchedOff(next.SwitchedOffKinds)));

                if (changes.Count == 0)
                    return ProductLogsResult<LogProductType>.Ok(current);

                // The products of the type get one module source per row and kind, each at most MaxKinds of them from the
                // administrator's rows (part 4: the rows collectors reported never refuse an administrator's write; the
                // composition cuts the total at the cap).
                var tooMany = new List<string>();

                foreach (var product in _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name))
                    if (AdministratorSourcesProblem(product, current, product, next) is { } problem)
                        tooMany.Add($"Product '{NameOf(product)}': {problem}.");

                if (tooMany.Count > 0)
                    return ProductLogsResult<LogProductType>.Invalid(new Dictionary<string, string[]> { ["modules"] = [.. tooMany.Take(20)] });

                var result = SaveType(current, next, initiator, changes);

                // The sources of the products of the type change with its kinds.
                if (result.Success)
                    foreach (var productId in ProductsOfTypeUnlocked(name))
                        SourcesChanged?.Invoke(productId);

                return result;
            }
        }

        // === Masking rules of all types ===

        public (IReadOnlyList<LogMaskingRule> Rules, long Revision) GetGlobalMasking()
        {
            lock (_lock)
                return (_globalMasking, _globalMaskingRevision);
        }

        /// <summary>
        /// Replaces the masking rules of all types. Pass expectedRevision (of these rules) to refuse a change made over a
        /// newer one.
        /// </summary>
        public ProductLogsResult<IReadOnlyList<LogMaskingRule>> SetGlobalMasking(IReadOnlyList<LogMaskingRule> rules, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            var errors = new ProductLogsValidator.Errors();
            rules = WithIds(rules ?? [], "mask");
            ProductLogsValidator.CheckMaskingRules(rules, "maskingRules", errors);

            if (errors.Any)
                return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (_unreadableRows.Contains(LogSettingsRowKey))
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Conflict(UnreadableMessage(LogSettingsRowKey));

                if (expectedRevision is { } expected && expected != _globalMaskingRevision)
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Conflict(
                        $"The masking rules of all types changed meanwhile (revision {_globalMaskingRevision}, the request expected {expected}): read them again.");

                // The masking rules of all types run on every host: with no type, and with each type.
                ProductLogsValidator.CheckHostRules(new LogRuleSet(rules, []), "maskingRules", errors);

                foreach (var type in _types.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
                    ProductLogsValidator.CheckHostRules(new LogRuleSet(rules, [type]), "maskingRules", errors);

                if (errors.Any)
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Invalid(errors.ToDictionary());

                var changes = new List<JournalAppender.Change>();
                AddRuleChange(changes, "Masking rules of all types", _globalMasking, rules);

                if (changes.Count == 0)
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Ok(_globalMasking);

                try
                {
                    _database.PutLogSettings(new LogSettingsEntity
                    {
                        MaskingRules = [.. rules.Select(ProductLogsEntityMapper.ToEntity)],
                        Revision = _globalMaskingRevision + 1,
                    });
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "The masking rules of all types could not be saved");
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Conflict("The masking rules could not be saved: the database refused the change.");
                }

                _globalMasking = rules;
                _globalMaskingRevision++;

                Journal(GlobalSettingsEntityId, null, "product logs", initiator, changes);
                RulesChanged?.Invoke();

                return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Ok(rules);
            }
        }


        // === Folder tenants ===

        /// <summary>The folder's own tenant; null: none, or its stored row cannot be read (<see cref="IsRowUnreadable"/>).</summary>
        public LogTenant? GetFolderTenant(Guid folderId)
        {
            lock (_lock)
                return _folderTenants.TryGetValue(folderId, out var tenant) ? tenant : null;
        }

        /// <summary>
        /// Sets the tenant of a folder's products (null: the shared default). Refused once any product of the folder has
        /// logs in use: its lines are in the old tenant and cannot be moved.
        /// </summary>
        public ProductLogsResult<LogTenant?> SetFolderTenant(Guid folderId, LogTenant? tenant, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (_unreadableRows.Contains(FolderTenantRowKey(folderId)))
                    return ProductLogsResult<LogTenant?>.Conflict(UnreadableMessage(FolderTenantRowKey(folderId)));

                var current = _folderTenants.TryGetValue(folderId, out var stored) ? stored : (LogTenant?)null;

                if (current == tenant)
                    return ProductLogsResult<LogTenant?>.Ok(tenant);

                var users = _cache.GetProducts()
                    .Where(p => p.IsRoot && p.FolderId == folderId && _products.TryGetValue(p.Id, out var model) && model.HasLogs)
                    .Select(p => p.DisplayName).ToList();

                if (users.Count > 0)
                    return ProductLogsResult<LogTenant?>.Conflict(
                        $"The tenant of the folder cannot change: its products {string.Join(", ", users.Take(10))} have logs in use, and stored lines cannot move to another tenant.");

                try
                {
                    if (tenant is { } value)
                        _database.PutFolderLogTenant(new FolderLogTenantEntity { FolderId = folderId, Tenant = value.ToString() });
                    else
                        _database.RemoveFolderLogTenant(folderId);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"The log tenant of folder {folderId} could not be saved");
                    return ProductLogsResult<LogTenant?>.Conflict("The tenant could not be saved: the database refused the change.");
                }

                if (tenant is { } set)
                    _folderTenants[folderId] = set;
                else
                    _folderTenants.Remove(folderId);

                Journal(folderId, null, "folder", initiator,
                    [new("Log tenant", current?.ToString() ?? $"default ({_store.DefaultTenant})", tenant?.ToString() ?? $"default ({_store.DefaultTenant})")]);

                return ProductLogsResult<LogTenant?>.Ok(tenant);
            }
        }


        // === Names found in a store ===

        /// <summary>
        /// Lists the values of the name field in each tenant of the store and attaches every value equal to a product's
        /// name, or to a log name of a product without that tenant yet, to that product (journaled as the system). The rest
        /// are answered with no product, for an administrator to attach or leave.
        /// </summary>
        public async Task<IReadOnlyList<StoreNameState>> AttachStoreNamesAsync(ILogStoreNameSource source, TimeSpan window, CancellationToken token)
        {
            var states = new List<StoreNameState>();

            if (source is null || !source.IsConfigured)
                return states;

            foreach (var tenant in source.Tenants)
            {
                IReadOnlyList<StoreNameValue> values;

                try
                {
                    values = await source.GetNameValuesAsync(tenant, window, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warn(ex, $"The log names of tenant {tenant} could not be listed");
                    continue;
                }

                foreach (var value in values)
                {
                    if (ProductLogsValidator.CheckLogName(value.Name) is not null)
                    {
                        states.Add(new StoreNameState(tenant, value.Name, value.Lines, null, false));
                        continue;
                    }

                    var holder = _cache.GetNameHolder(value.Name);
                    var attached = false;

                    if (holder is { } productId)
                    {
                        lock (_lock)
                        {
                            if (TryGetRoot(productId, out var product) && !Knows(product, value.Name, tenant))
                            {
                                var result = AddLogName(productId, value.Name, tenant, InitiatorInfo.AsSystemInfo("log store"), LogNameOrigin.Store);
                                attached = result.Success;
                            }
                        }
                    }

                    states.Add(new StoreNameState(tenant, value.Name, value.Lines, holder, attached));
                }
            }

            return states;
        }


        // === Log-based sensors of product types (#2041) ===

        /// <summary>
        /// The log-based sensors of a type (revision 0 and none while it has none). NotFound for an unknown type; a conflict
        /// naming the row while the type's row or its sensors' row cannot be read.
        /// </summary>
        public ProductLogsResult<LogTypeSensors> GetTypeSensors(string name)
        {
            lock (_lock)
            {
                if (UnreadableTypeSensors<LogTypeSensors>(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.ContainsKey(name))
                    return ProductLogsResult<LogTypeSensors>.NotFound();

                return ProductLogsResult<LogTypeSensors>.Ok(_typeSensors.GetValueOrDefault(name) ?? LogTypeSensors.Empty(name));
            }
        }

        /// <summary>
        /// Replaces the log-based sensors of a type as a whole (owner decision 3): checked here (shapes, filter, names, at
        /// most 20), ids given where missing, written to the type's own sensors row and journaled. The type's row and its
        /// revision are not touched, so no host configuration changes. Pass expectedRevision (of the sensors) to refuse a
        /// change made over a newer one. The store's own check of the filters (the dry run) is the caller's, before this.
        /// </summary>
        public ProductLogsResult<LogTypeSensors> SetTypeSensors(string name, IReadOnlyList<LogSensorDefinition> definitions, long? expectedRevision,
            InitiatorInfo initiator)
        {
            var errors = new ProductLogsValidator.Errors();
            var normalized = LogSensorValidator.Normalize(definitions ?? [], errors);

            if (errors.Any)
                return ProductLogsResult<LogTypeSensors>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableTypeSensors<LogTypeSensors>(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.ContainsKey(name))
                    return ProductLogsResult<LogTypeSensors>.NotFound();

                var current = _typeSensors.GetValueOrDefault(name) ?? LogTypeSensors.Empty(name);

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<LogTypeSensors>.Conflict(
                        $"The log-based sensors of the product type '{name}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read them again.");

                LogSensorValidator.CheckValueKinds(current.Definitions, normalized, errors);

                if (errors.Any)
                    return ProductLogsResult<LogTypeSensors>.Invalid(errors.ToDictionary());

                var changes = new List<JournalAppender.Change>();
                AddRuleChange(changes, "Log-based sensors", current.Definitions, normalized);

                if (changes.Count == 0)
                    return ProductLogsResult<LogTypeSensors>.Ok(current);

                var next = new LogTypeSensors(name, normalized, current.Revision + 1);

                try
                {
                    _database.PutLogTypeSensors(LogSensorEntityMapper.ToEntity(next));
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"The log-based sensors of the product type {name} could not be saved");
                    return ProductLogsResult<LogTypeSensors>.Conflict("The log-based sensors could not be saved: the database refused the change.");
                }

                _typeSensors[name] = next;
                Journal(TypeEntityId(name), null, $"product type {name}", initiator, changes);

                return ProductLogsResult<LogTypeSensors>.Ok(next);
            }
        }

        // === Saved queries of product types (#2043) ===

        /// <summary>
        /// The saved queries of a type (revision 0 and none while it has none). NotFound for an unknown type; a conflict
        /// naming the row while the type's row or its queries' row cannot be read.
        /// </summary>
        public ProductLogsResult<LogTypeQueries> GetTypeQueries(string name)
        {
            lock (_lock)
            {
                if (UnreadableTypeQueries<LogTypeQueries>(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.ContainsKey(name))
                    return ProductLogsResult<LogTypeQueries>.NotFound();

                return ProductLogsResult<LogTypeQueries>.Ok(_typeQueries.GetValueOrDefault(name) ?? LogTypeQueries.Empty(name));
            }
        }

        /// <summary>
        /// Replaces the saved queries of a type as a whole: checked here (at most 50, names, ids, 4 KB, no SECRET[), ids
        /// given where missing, written to the type's own queries row and journaled. The type's row and its revision are not
        /// touched, so no host configuration changes. Pass expectedRevision (of the queries) to refuse a change made over a
        /// newer one. The store's own check of the queries (the dry run) is the caller's, before this.
        /// </summary>
        public ProductLogsResult<LogTypeQueries> SetTypeQueries(string name, IReadOnlyList<LogSavedQuery> queries, long? expectedRevision,
            InitiatorInfo initiator)
        {
            var errors = new ProductLogsValidator.Errors();
            var normalized = LogSavedQueryValidator.Normalize(queries ?? [], errors);

            if (errors.Any)
                return ProductLogsResult<LogTypeQueries>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (UnreadableTypeQueries<LogTypeQueries>(name) is { } unreadable)
                    return unreadable;

                if (name is null || !_types.ContainsKey(name))
                    return ProductLogsResult<LogTypeQueries>.NotFound();

                var current = _typeQueries.GetValueOrDefault(name) ?? LogTypeQueries.Empty(name);

                if (expectedRevision is { } expected && expected != current.Revision)
                    return ProductLogsResult<LogTypeQueries>.Conflict(
                        $"The saved queries of the product type '{name}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read them again.");

                var changes = new List<JournalAppender.Change>();
                AddRuleChange(changes, "Saved queries", current.Queries, normalized);

                if (changes.Count == 0)
                    return ProductLogsResult<LogTypeQueries>.Ok(current);

                var next = new LogTypeQueries(name, normalized, current.Revision + 1);

                try
                {
                    _database.PutLogTypeQueries(LogSavedQueryEntityMapper.ToEntity(next));
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, $"The saved queries of the product type {name} could not be saved");
                    return ProductLogsResult<LogTypeQueries>.Conflict("The saved queries could not be saved: the database refused the change.");
                }

                _typeQueries[name] = next;
                Journal(TypeEntityId(name), null, $"product type {name}", initiator, changes);

                return ProductLogsResult<LogTypeQueries>.Ok(next);
            }
        }

        // Under the lock: the conflict of a type whose row or queries' row cannot be read, null otherwise.
        private ProductLogsResult<T> UnreadableTypeQueries<T>(string name)
        {
            if (name is null)
                return null;

            foreach (var key in new[] { TypeRowKey(name), TypeQueriesRowKey(name) })
                if (_unreadableRows.Contains(key))
                    return ProductLogsResult<T>.Conflict(UnreadableMessage(key));

            return null;
        }

        // Under the lock: the conflict of a type whose row or sensors' row cannot be read, null otherwise.
        private ProductLogsResult<T> UnreadableTypeSensors<T>(string name)
        {
            if (name is null)
                return null;

            foreach (var key in new[] { TypeRowKey(name), TypeSensorsRowKey(name) })
                if (_unreadableRows.Contains(key))
                    return ProductLogsResult<T>.Conflict(UnreadableMessage(key));

            return null;
        }

        /// <summary>
        /// What the sensors from logs run on at a tick (#2041), read under one lock: every root product whose logs are in use
        /// with its log names (each with its tenant), the log-based sensors of every type, the masking rules of all types
        /// and of every type (the credentials check reads their keys, tags and replacements), and the types whose sensors'
        /// row cannot be read (none of their sensors runs).
        /// </summary>
        public LogSensorInputs GetLogSensorInputs()
        {
            lock (_lock)
            {
                var products = new List<LogSensorProduct>();

                foreach (var product in _cache.GetProducts().Where(p => p.IsRoot))
                {
                    if (!_products.TryGetValue(product.Id, out var model) || !model.HasLogs || model.OrphanedAt is not null)
                        continue;

                    var tenant = TenantOf(product);
                    var names = new List<(string Name, LogTenant Tenant)> { (product.DisplayName, tenant) };

                    foreach (var entry in model.Names)
                    {
                        var name = (entry.Name, entry.Tenant ?? tenant);

                        if (!names.Contains(name))
                            names.Add(name);
                    }

                    products.Add(new LogSensorProduct(product.Id, product.DisplayName, model.ProductType, names));
                }

                var masking = _globalMasking.Concat(_types.Values.OrderBy(t => t.Name, StringComparer.Ordinal).SelectMany(t => t.MaskingRules)).ToList();
                var unreadable = _types.Keys.Where(t => _unreadableRows.Contains(TypeSensorsRowKey(t))).Order(StringComparer.Ordinal).ToList();

                return new LogSensorInputs(products, new Dictionary<string, LogTypeSensors>(_typeSensors, StringComparer.Ordinal), masking, unreadable);
            }
        }


        // === What the generation and the agents read ===

        public LogRuleSet GetRuleSet()
        {
            lock (_lock)
                return new LogRuleSet(_globalMasking, [.. _types.Values.OrderBy(t => t.Name, StringComparer.Ordinal)]);
        }

        /// <summary>
        /// The rules a host of the product runs: the masking rules of all types and the product's own type, if any. A
        /// conflict while a stored row they come from cannot be read: a host configuration without its masking rules
        /// would let the credentials they mask leave the host, so none is generated until an administrator has looked.
        /// </summary>
        public ProductLogsResult<LogRuleSet> GetRuleSet(Guid productId)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<LogRuleSet>.NotFound();

                if (_unreadableRows.Contains(LogSettingsRowKey))
                    return ProductLogsResult<LogRuleSet>.Conflict(UnreadableMessage(LogSettingsRowKey));

                if (_unreadableRows.Contains(ProductRowKey(productId)))
                    return ProductLogsResult<LogRuleSet>.Conflict(UnreadableMessage(ProductRowKey(productId)));

                LogProductType type = null;

                if (ModelOf(product).ProductType is { } name && !_types.TryGetValue(name, out type))
                    return ProductLogsResult<LogRuleSet>.Conflict($"The stored product type '{name}' of the product cannot be read ({TypeRowKey(name)}).");

                return ProductLogsResult<LogRuleSet>.Ok(new LogRuleSet(_globalMasking, type is null ? [] : [type]));
            }
        }

        /// <summary>
        /// The rules a preview of a type runs (#2043): the masking of all types and the type's saved masking always (a draft
        /// can add masking, never take the masking in force away from what the preview shows), then the draft's masking rules
        /// that are not among the saved ones; the draft's parsing rules, class routes and default class instead of the saved
        /// ones. Null draft: the saved rules. The draft is checked as a save would check it (Invalid); a conflict while the
        /// masking of all types or the type cannot be read, since a preview without them could show what they mask.
        /// </summary>
        public ProductLogsResult<LogPreviewRules> GetPreviewRules(string name, LogTypeRules draft)
        {
            if (draft is not null)
            {
                var errors = new ProductLogsValidator.Errors();
                draft = WithRuleIds(draft);
                ProductLogsValidator.CheckRules(draft, _store.StorageClasses, errors);

                if (errors.Any)
                    return ProductLogsResult<LogPreviewRules>.Invalid(errors.ToDictionary());
            }

            lock (_lock)
            {
                if (name is not null && _unreadableRows.Contains(TypeRowKey(name)))
                    return ProductLogsResult<LogPreviewRules>.Conflict(UnreadableMessage(TypeRowKey(name)));

                if (_unreadableRows.Contains(LogSettingsRowKey))
                    return ProductLogsResult<LogPreviewRules>.Conflict(UnreadableMessage(LogSettingsRowKey));

                if (name is null || !_types.TryGetValue(name, out var current))
                    return ProductLogsResult<LogPreviewRules>.NotFound();

                var saved = current.MaskingRules ?? [];
                var type = draft is null ? current : current with
                {
                    MaskingRules = [.. saved, .. draft.MaskingRules.Where(r => !saved.Any(s => SameMasking(s, r)))],
                    ParsingRules = draft.ParsingRules,
                    ClassRoutes = draft.ClassRoutes,
                    DefaultClass = draft.DefaultClass,
                };

                var products = _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name).Select(p => p.ProductId).ToList();

                return ProductLogsResult<LogPreviewRules>.Ok(new LogPreviewRules(new LogRuleSet(_globalMasking, [type]), saved.Count, products));
            }
        }

        /// <summary>
        /// Journals a preview of a type's rules (#2043): a read, on file because an administrator may have read lines from the
        /// store with it (ADR-0026 point 4 as amended by D1). Where the lines came from and how many, never a line.
        /// </summary>
        public const string RulesPreviewJournalProperty = "Rules preview";

        public void JournalRulesPreview(string name, string source, int lines, InitiatorInfo initiator)
        {
            lock (_lock)
                Journal(TypeEntityId(name), null, $"product type {name}", initiator, [new(RulesPreviewJournalProperty, "", $"{lines} line(s) {source}")]);
        }

        /// <summary>
        /// Journals a deletion of stored lines by filter (#2043, step 8.7, D4): one record per task, what it deleted with
        /// (class, tenant, task id or the failed call's status, the lines counted at the preview, the filter), never a line.
        /// A product's deletion is on the product's entity; one of a store name on the settings of all products.
        /// </summary>
        public const string LogDeletionJournalProperty = "Log deletion";

        public const string LogDeletionStopJournalProperty = "Log deletion stopped";

        public void JournalLogDeletion(Guid? productId, string property, IReadOnlyList<string> values, InitiatorInfo initiator)
        {
            ArgumentNullException.ThrowIfNull(values);

            lock (_lock)
            {
                var product = productId is { } id && TryGetRoot(id, out var root) ? root : null;

                Journal(product?.Id ?? GlobalSettingsEntityId, product?.Id, product?.DisplayName ?? "product logs", initiator,
                    [.. values.Select(v => new JournalAppender.Change(property, "", v))]);
            }
        }

        private static bool SameMasking(LogMaskingRule a, LogMaskingRule b) =>
            a is not null && b is not null && a.Id == b.Id && a.Kind == b.Kind && a.Pattern == b.Pattern && a.Replacement == b.Replacement
            && (a.Tags ?? []).SequenceEqual(b.Tags ?? []) && (a.Keys ?? []).SequenceEqual(b.Keys ?? [], StringComparer.Ordinal);

        /// <summary>
        /// What the host configuration of the product's agents is composed from (step 3): its name, type, folder tenant,
        /// sources in effect and rules. A conflict while a stored row it needs cannot be read (the masking rules of all
        /// types, the product's own row, its type, its folder's tenant): a configuration without the masking rules would let
        /// the credentials they mask leave the host, and one in the default tenant would write the product's lines where
        /// they can never be moved from. NotFound for an unknown product; Ok with a null value when the product's logs are
        /// not in use (nothing is composed for it).
        /// </summary>
        public ProductLogsResult<Host.HostLogInput> GetHostInput(Guid productId)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<Host.HostLogInput>.NotFound();

                foreach (var key in new[] { LogSettingsRowKey, ProductRowKey(productId) }
                             .Concat(product.FolderId is { } folder ? [FolderTenantRowKey(folder)] : []))
                    if (_unreadableRows.Contains(key))
                        return ProductLogsResult<Host.HostLogInput>.Conflict(UnreadableMessage(key));

                var model = ModelOf(product);

                LogProductType type = null;

                if (model.ProductType is { } name && !_types.TryGetValue(name, out type))
                    return ProductLogsResult<Host.HostLogInput>.Conflict($"The stored product type '{name}' of the product cannot be read ({TypeRowKey(name)}).");

                if (!model.HasLogs)
                    return ProductLogsResult<Host.HostLogInput>.Ok(null);

                // The type's sources the product switched off (#2102) and the sources of the declared kinds the type switched
                // off (#2118 part 5e): still the product's, so the agents keep their read positions.
                var switchedOff = type is null ? [] : type.Sources.Where(s => model.DisabledTypeSourceIds.Contains(s.Id)).Select(s => s.Id)
                    .Concat(SwitchedOffDeclaredSourceIds(model, type)).ToList();

                return ProductLogsResult<Host.HostLogInput>.Ok(new Host.HostLogInput(product.Id, product.DisplayName, model.ProductType, TenantOf(product),
                    EffectiveSources(model), new LogRuleSet(_globalMasking, type is null ? [] : [type]), switchedOff));
            }
        }

        // === Internals ===

        private void Load()
        {
            var products = _database.GetAllProductLogs();
            var types = _database.GetAllLogProductTypes();
            var tenants = _database.GetAllFolderLogTenants();
            var typeSensors = _database.GetAllLogTypeSensors();
            var typeQueries = _database.GetAllLogTypeQueries();

            foreach (var key in products.UnreadableKeys.Concat(types.UnreadableKeys).Concat(tenants.UnreadableKeys).Concat(typeSensors.UnreadableKeys)
                                        .Concat(typeQueries.UnreadableKeys))
                _unreadableRows.Add(key);

            foreach (var row in typeSensors.Rows)
                if (TryParseRow(TypeSensorsRowKey(row.TypeName), () => LogSensorEntityMapper.FromEntity(row), out var sensors))
                    _typeSensors[row.TypeName] = sensors;

            foreach (var row in typeQueries.Rows)
                if (TryParseRow(TypeQueriesRowKey(row.TypeName), () => LogSavedQueryEntityMapper.FromEntity(row), out var queries))
                    _typeQueries[row.TypeName] = queries;

            // A row that reads but does not parse is unreadable like one that does not read: kept, never written over.
            foreach (var row in types.Rows)
                if (TryParseRow(TypeRowKey(row.Name), () => ProductLogsEntityMapper.FromEntity(row), out var type))
                    _types[row.Name] = type;

            foreach (var row in tenants.Rows)
                if (LogTenant.TryParse(row.Tenant, out var tenant))
                    _folderTenants[row.FolderId] = tenant;
                else
                    _unreadableRows.Add(FolderTenantRowKey(row.FolderId));

            try
            {
                if (_database.GetLogSettings() is { } settings)
                {
                    _globalMasking = [.. (settings.MaskingRules ?? []).Where(r => r is not null).Select(ProductLogsEntityMapper.FromEntity)];
                    _globalMaskingRevision = settings.Revision;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "The masking rules of all types cannot be read: none apply until they are saved again");
                _unreadableRows.Add(LogSettingsRowKey);
            }

            foreach (var product in _cache.GetProducts().Where(p => p.IsRoot))
                _lastSeen[product.Id] = (product.DisplayName, product.FolderId);

            foreach (var row in products.Rows)
            {
                if (!TryParseRow(ProductRowKey(row.ProductId), () => ProductLogsEntityMapper.FromEntity(row), out var model))
                    continue;

                var product = _cache.GetProduct(model.ProductId);

                _products[model.ProductId] = model;

                if (product is null || !product.IsRoot)
                {
                    // Deleted while this model did not run (a downgraded server, say): its names stay reserved.
                    if (model.OrphanedAt is null && model.HasLogs)
                        TrySave(model with { OrphanedAt = _clock() }, "a product deleted while the log model was not running");

                    ClaimAll(_products[model.ProductId]);
                    continue;
                }

                ClaimAll(model, product);

                // Renamed while this model did not run: the old name is kept, as a rename here would.
                if (model.LastSeenOwnName is { } lastName && lastName != product.DisplayName)
                    FollowRename(product, lastName, product.FolderId, InitiatorInfo.AsSystemInfo("log model load"));
            }

            _logger.Info($"Product logs loaded: {_products.Count} products, {_types.Count} product types, {_folderTenants.Count} folder tenants");

            foreach (var key in _unreadableRows)
                _logger.Error($"The stored row {key} of the log model cannot be read: it is kept as it is and not overwritten");
        }

        private bool TryParseRow<T>(string key, Func<T> parse, out T value)
        {
            try
            {
                value = parse();
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The stored row {key} of the log model cannot be parsed");
                _unreadableRows.Add(key);
                value = default;
                return false;
            }
        }

        private void ClaimAll(ProductLogs model, ProductModel product = null)
        {
            foreach (var name in NamesOf(model, product))
                if (!_cache.TryClaimLogName(name, model.ProductId, out var holder))
                    _logger.Error($"The log name '{name}' of product {model.ProductId} is held by product {holder}: the name stays with that product " +
                                  "until an administrator resolves it");
        }

        private static IEnumerable<string> NamesOf(ProductLogs model, ProductModel product = null)
        {
            var own = product?.DisplayName ?? model.LastSeenOwnName;

            if (own is not null && (model.HasLogs || model.OrphanedAt is not null))
                yield return own;

            foreach (var name in model.Names.Select(n => n.Name).Distinct(StringComparer.Ordinal))
                if (name != own)
                    yield return name;
        }

        private void ChangeProductHandler(ProductModel product, ActionType action)
        {
            if (product is null || !product.IsRoot && action != ActionType.Delete)
                return;

            try
            {
                lock (_lock)
                {
                    switch (action)
                    {
                        case ActionType.Add:
                            _lastSeen[product.Id] = (product.DisplayName, product.FolderId);
                            break;

                        case ActionType.Update:
                            if (_lastSeen.TryGetValue(product.Id, out var seen) && (seen.Name != product.DisplayName || seen.Folder != product.FolderId))
                                FollowRename(product, seen.Name, seen.Folder, InitiatorInfo.System);

                            _lastSeen[product.Id] = (product.DisplayName, product.FolderId);
                            break;

                        case ActionType.Delete:
                            _lastSeen.Remove(product.Id);

                            if (_products.TryGetValue(product.Id, out var model) && model.OrphanedAt is null)
                            {
                                if (model.HasLogs)
                                {
                                    var orphaned = model with { OrphanedAt = _clock(), LastSeenOwnName = product.DisplayName };

                                    if (TrySave(orphaned, "a deleted product"))
                                        Journal(product.Id, product.Id, product.DisplayName, InitiatorInfo.System,
                                            [.. NamesOf(orphaned).Select(n => new JournalAppender.Change("Orphaned log name", "", n))]);
                                }
                                else
                                {
                                    _products.Remove(product.Id);
                                    TryRemove(product.Id);
                                    _cache.ReleaseLogName(product.DisplayName, product.Id);
                                }
                            }
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The log model could not follow the {action} of product {product.Id}");
            }
        }

        // For a product with logs in use, a rename keeps the old name (in the tenant its lines are in), a move to a folder of
        // another tenant keeps the old tenant: both as names of the product, so a read finds its old lines with its new ones.
        private void FollowRename(ProductModel product, string oldName, Guid? oldFolder, InitiatorInfo initiator)
        {
            var current = ModelOf(product);
            var oldTenant = TenantOfFolder(oldFolder);
            var newTenant = TenantOf(product);
            var names = current.Names.ToList();
            var changes = new List<JournalAppender.Change>();

            if (oldName != product.DisplayName)
            {
                // The new name is the own name again: an entry of it in the product's tenant says nothing more. One kept for
                // another tenant stays, since the lines written under it are there.
                names.RemoveAll(n => n.Name == product.DisplayName && (n.Tenant is null || n.Tenant == newTenant));

                // Only a product with logs in use has lines under the old name; any other product leaves it free, so it can
                // be created again once the product is gone.
                if (current.HasLogs && !names.Any(n => n.Name == oldName && n.Tenant == oldTenant))
                {
                    if (_cache.TryClaimLogName(oldName, product.Id, out var holder))
                    {
                        names.Add(new LogNameEntry(oldName, oldTenant, LogNameOrigin.FormerName, _clock(), initiator.Info ?? initiator.Type.ToString()));
                        changes.Add(new("Log name", "", $"{Describe(oldName, oldTenant)} (former name)"));
                    }
                    else
                        _logger.Error($"The former name '{oldName}' of product {product.Id} is held by product {holder}: it is not kept as a log name");
                }
                else if (!current.HasLogs && !names.Any(n => n.Name == oldName))
                {
                    // The claim of its own name a product keeps from when it had logs in use goes with that name.
                    _cache.ReleaseLogName(oldName, product.Id);
                }
            }
            else if (current.HasLogs && oldTenant != newTenant && !names.Any(n => n.Name == oldName && n.Tenant == oldTenant))
            {
                names.Add(new LogNameEntry(oldName, oldTenant, LogNameOrigin.FormerTenant, _clock(), initiator.Info ?? initiator.Type.ToString()));
                changes.Add(new("Log name", "", $"{Describe(oldName, oldTenant)} (former tenant)"));
            }

            var next = current with { Names = names, LastSeenOwnName = product.DisplayName };

            if (changes.Count == 0 && (!_products.ContainsKey(product.Id) || current.LastSeenOwnName == product.DisplayName))
                return;

            if (Save(product, next, initiator, changes) is { } failure)
                _logger.Error($"The log model could not record the change of product {product.Id}: {failure}");
            else if (next.HasLogs)
                _cache.TryClaimLogName(product.DisplayName, product.Id, out _);
        }

        // Writes a product's model and publishes it; journals the changes. Null when saved, otherwise the reason.
        private string Save(ProductModel product, ProductLogs next, InitiatorInfo initiator, IReadOnlyList<JournalAppender.Change> changes)
        {
            if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                return UnreadableMessage(ProductRowKey(product.Id));

            var hadLogs = _products.TryGetValue(product.Id, out var before) && before.HasLogs;

            next = next with { LastSeenOwnName = product.DisplayName, Revision = (before?.Revision ?? 0) + 1 };

            if (!TrySave(next, "a change"))
                return "The change could not be saved: the database refused it.";

            if (next.HasLogs && !hadLogs)
                _cache.TryClaimLogName(product.DisplayName, product.Id, out _);

            Journal(product.Id, product.Id, product.DisplayName, initiator, changes);

            return null;
        }

        private bool TrySave(ProductLogs model, string what)
        {
            try
            {
                _database.PutProductLogs(ProductLogsEntityMapper.ToEntity(model));
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The log model of product {model.ProductId} could not be saved after {what}");
                return false;
            }

            _products[model.ProductId] = model;
            return true;
        }

        private void TryRemove(Guid productId)
        {
            try
            {
                _database.RemoveProductLogs(productId);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The log model of product {productId} could not be removed");
            }
        }

        private ProductLogsResult<LogProductType> SaveType(LogProductType current, LogProductType next, InitiatorInfo initiator,
            IReadOnlyList<JournalAppender.Change> changes, bool rulesChanged = true)
        {
            if (UnreadableType(next.Name) is { } unreadable)
                return unreadable;

            try
            {
                _database.PutLogProductType(ProductLogsEntityMapper.ToEntity(next));
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"The product type {next.Name} could not be saved");
                return ProductLogsResult<LogProductType>.Conflict("The product type could not be saved: the database refused the change.");
            }

            _types[next.Name] = next;
            Journal(TypeEntityId(next.Name), null, $"product type {next.Name}", initiator, changes);

            if (rulesChanged || current is null)
                RulesChanged?.Invoke();

            return ProductLogsResult<LogProductType>.Ok(next);
        }

        private void Journal(Guid entityId, Guid? productId, string path, InitiatorInfo initiator, IReadOnlyList<JournalAppender.Change> changes)
        {
            if (changes is null || changes.Count == 0)
                return;

            try
            {
                // Successive ticks for the records of one write, so no two share a storage key.
                var now = _clock().Ticks;
                var stamp = _journalTicks = Math.Max(now, _journalTicks + 1);
                _journalTicks += changes.Count - 1;

                for (var i = 0; i < changes.Count; i++)
                    _journal.AddRecord(new JournalRecordModel(entityId, initiator ?? InitiatorInfo.System, stamp + i)
                    {
                        Enviroment = JournalEnviroment,
                        Kind = JournalKinds.ProductLogs,
                        Path = path,
                        PropertyName = changes[i].Property,
                        OldValue = changes[i].OldValue,
                        NewValue = changes[i].NewValue,
                        ProductId = productId?.ToString(),
                    });
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, $"Cannot journal the product-logs change of '{entityId}': the change itself is saved.");
            }
        }

        private bool TryGetRoot(Guid productId, out ProductModel product)
        {
            product = _cache.GetProduct(productId);
            return product is { IsRoot: true };
        }

        private ProductLogs ModelOf(ProductModel product) =>
            _products.TryGetValue(product.Id, out var model) ? model : new ProductLogs { ProductId = product.Id, LastSeenOwnName = product.DisplayName };

        private ProductLogsView ViewOf(ProductModel product)
        {
            var model = ModelOf(product);

            string[] rows =
            [
                ProductRowKey(product.Id),
                .. product.FolderId is { } folder ? [FolderTenantRowKey(folder)] : Array.Empty<string>(),
                .. model.ProductType is { } type ? [TypeRowKey(type)] : Array.Empty<string>(),
            ];

            return new ProductLogsView(product.Id, product.DisplayName, TenantOf(product), model, EffectiveSources(model))
            {
                UnreadableRows = [.. rows.Where(_unreadableRows.Contains)],
                ProductTypeRevision = model.ProductType is { } typeName && _types.TryGetValue(typeName, out var productType) ? productType.Revision : null,
            };
        }

        private IReadOnlyList<EffectiveLogSource> EffectiveSources(ProductLogs model, LogProductType typeOverride = null)
        {
            var result = new List<EffectiveLogSource>();
            var own = model.Sources;

            if (!own.Any(s => s.Id == LogSource.ConventionRootId))
                result.Add(new EffectiveLogSource(new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention }, false, true));

            if (!own.Any(s => s.Id == LogSource.ConventionContainersId))
                result.Add(new EffectiveLogSource(new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention }, false, true));

            result.AddRange(own.Select(s => new EffectiveLogSource(s, false, false)));

            var type = typeOverride ?? (model.ProductType is not null && _types.TryGetValue(model.ProductType, out var t) ? t : null);

            if (type is not null && type.Name == model.ProductType)
            {
                result.AddRange(type.Sources.Where(s => !model.DisabledTypeSourceIds.Contains(s.Id)).Select(s => new EffectiveLogSource(s, true, false)));
                result.AddRange(ModuleSources(model, type));
            }
            else if (model.ProductType is null)
                // No type: the module table is read through the kinds its modules declared (part 5c).
                result.AddRange(ModuleSources(model, null));

            return result;
        }

        /// <summary>
        /// The sources of the module-folder path (#2118): one folder source per row of the product's module table and kind of
        /// that module in its type's tree, reading the kind's mask under the row's folder and stamping the module and the
        /// kind. A module the type has no kind for is not read. Their ids (<see cref="LogSource.ModuleSourceId"/>) follow the
        /// module and kind names, so the hosts keep their read positions while the names stay; they hold a '/', which no
        /// written source id has (<see cref="ProductLogsValidator.SourceIdRegex"/>). An id <paramref name="taken"/> holds
        /// already (a stored row that was never checked) is not generated: the stored source keeps it, as it was. At most
        /// <see cref="ProductLogsValidator.MaxKinds"/> are generated, the first in the table's order (the administrator's rows
        /// come first): a collector's report is kept under it (<see cref="ModuleSourcesProblem"/>), an administrator's write
        /// is not refused for the reported rows (<see cref="AdministratorSourcesProblem"/>), so the total can pass it; the
        /// rows cut are shown as not sent (<see cref="ModuleSourcesOverCap"/>).
        /// </summary>
        public static IEnumerable<EffectiveLogSource> ModuleSources(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null) =>
            SplitModuleSources(model, type, taken).Generated;

        /// <summary>
        /// The ids of the module sources past <see cref="ProductLogsValidator.MaxKinds"/>, not generated (#2118, part 4): the
        /// same enumeration as <see cref="ModuleSources"/>, with the same ids taken, so the page names exactly what the host
        /// configuration left out.
        /// </summary>
        public static IReadOnlySet<string> ModuleSourcesOverCap(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null) =>
            SplitModuleSources(model, type, taken).OverCap.Select(s => s.Source.Id).ToHashSet(StringComparer.Ordinal);

        // The module sources as the composer gets them: the first MaxKinds, in the table's order, and the rest. An id taken
        // (by default, one a source of the product or its type holds: IdsBeforeModuleSources) is skipped by both.
        private static (IReadOnlyList<EffectiveLogSource> Generated, IReadOnlyList<EffectiveLogSource> OverCap) SplitModuleSources(
            ProductLogs model, LogProductType type, IReadOnlySet<string> taken)
        {
            var all = AllModuleSources(model, type, taken ?? IdsBeforeModuleSources(model, type)).ToList();

            return (all.Take(ProductLogsValidator.MaxKinds).ToList(), all.Skip(ProductLogsValidator.MaxKinds).ToList());
        }

        // Every module source the product would generate without the cap: those generated and those cut.
        private static int ModuleSourceCount(ProductLogs model, LogProductType type)
        {
            var (generated, overCap) = SplitModuleSources(model, type, null);

            return generated.Count + overCap.Count;
        }

        // The ids EffectiveSources lists before the module sources: the conventional sources (or the product's own of their
        // ids), the product's own sources and its type's sources the product did not turn off.
        private static HashSet<string> IdsBeforeModuleSources(ProductLogs model, LogProductType type)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal) { LogSource.ConventionRootId, LogSource.ConventionContainersId };

            if (model is null)
                return ids;

            ids.UnionWith(model.Sources.Select(s => s.Id));

            if (type is not null)
                ids.UnionWith(type.Sources.Where(s => !model.DisabledTypeSourceIds.Contains(s.Id)).Select(s => s.Id));

            return ids;
        }

        /// <summary>
        /// Why a collector's report that turns <paramref name="current"/> into <paramref name="next"/> is refused, or null
        /// (#2118, part 4): a product's module sources (one per effective row and kind of its module, after an administrator's
        /// row wins, the kinds the modules declared included, part 5c) are at most <see cref="ProductLogsValidator.MaxKinds"/>,
        /// which keeps its host configuration under the agents' limits however many hosts report. A report that does not add
        /// to them is taken. Counted by the enumeration the composition and the page use (<see cref="SplitModuleSources"/>):
        /// an id a source of the product or its type already holds is not generated, so it is not counted either.
        /// </summary>
        public static string ModuleSourcesProblem(ProductLogs current, LogProductType currentType, ProductLogs next, LogProductType nextType)
        {
            var after = ModuleSourceCount(next, nextType);

            return after > ProductLogsValidator.MaxKinds && after > ModuleSourceCount(current, currentType)
                ? $"the product would get {after} module sources (one per module folder and kind of its module, the declared kinds included), at most {ProductLogsValidator.MaxKinds}"
                : null;
        }

        /// <summary>
        /// Why an administrator's write is refused for its module sources, or null (#2118, part 4): it counts the sources of
        /// the administrator's rows alone. Counting the rows collectors reported would lock an administrator out of a write
        /// (removing their own row of a module, setting the type, adding a kind) until they removed those rows one by one,
        /// and the modules report them again; past the cap the composition cuts the total (<see cref="ModuleSources"/>) and
        /// the rows cut are shown not sent.
        /// </summary>
        public static string AdministratorSourcesProblem(ProductLogs current, LogProductType currentType, ProductLogs next, LogProductType nextType) =>
            ModuleSourcesProblem(AdministratorRowsOf(current), currentType, AdministratorRowsOf(next), nextType);

        private static ProductLogs AdministratorRowsOf(ProductLogs model) =>
            model with { ModuleFolders = model.ModuleFolders.Where(row => !row.IsReported).ToList() };

        private LogProductType TypeOfModel(ProductLogs model) =>
            model.ProductType is not null && _types.TryGetValue(model.ProductType, out var type) ? type : null;

        private static IEnumerable<EffectiveLogSource> AllModuleSources(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null)
        {
            if (!ReadsModules(model, type))
                yield break;

            foreach (var row in model.ModuleFolders)
            {
                // An administrator's row of a module wins over the rows its collectors reported, on every host, with their
                // declared kinds; a module that reports per host is read through those rows only (part 4).
                if (IsOverridden(model, row) || IsSetAsideForHosts(model, row))
                    continue;

                foreach (var kind in KindsOfRow(model, type, row))
                {
                    // A declared kind has the id a type's kind of its name would have: none collides, since the type's
                    // kind wins by name, and the hosts keep their read positions when the type takes a kind over.
                    var id = LogSource.ModuleSourceId(row.Module, kind.Name, row.Host);

                    if (taken?.Contains(id) == true)
                        continue;

                    yield return new EffectiveLogSource(new LogSource
                    {
                        Id = id,
                        Kind = LogSourceKind.Folder,
                        Origin = row.Origin,
                        Module = row.Module,
                        LogKind = kind.Name,
                        Path = row.Folder,
                        Include = [kind.Mask],
                    }, false, false, new ModuleFolderSource(row.Module, kind.Name, kind.Parsing, row.Host, kind.Declared));
                }
            }
        }

        // Whether the product's module table is read with this type: with its type, or with none when the product has none
        // (part 5c: its modules' declared kinds are read). A product whose type cannot be read reads nothing of it.
        private static bool ReadsModules(ProductLogs model, LogProductType type) =>
            model is not null && (type is not null || model.ProductType is null);

        /// <summary>
        /// The kinds <paramref name="row"/> is read through (#2118): the kinds of its module in <paramref name="type"/>'s
        /// tree, then, on a reported row, the kinds its module declared (part 5c) that the tree has no kind of that name for
        /// in the module (names compared ordinally): a type's kind of the same module and kind name wins over the declared
        /// one (the implicit override). A declared kind the type switched off (part 5e) is not read either. An
        /// administrator's row has no declared kinds, so it reads the type's kinds only. Whether the row is read at all (an
        /// administrator's row of its module, the set-aside rule) is not decided here.
        /// </summary>
        public static IReadOnlyList<ModuleRowKind> KindsOfRow(ProductLogs model, LogProductType type, LogModuleFolder row)
        {
            if (row is null || !ReadsModules(model, type))
                return [];

            var typeKinds = type?.Modules.FirstOrDefault(m => m.Name == row.Module)?.Kinds ?? [];
            var kinds = typeKinds
                .Select(k => new ModuleRowKind(k.Name, k.Mask, k.Parsing is null ? null : type.Parsings.FirstOrDefault(p => p.Name == k.Parsing), false))
                .ToList();

            if (!row.IsReported)
                return kinds;

            foreach (var declared in row.DeclaredKinds ?? [])
                if (!IsDeclaredKindOverridden(type, row.Module, declared.Name) && !IsDeclaredKindSwitchedOff(type, row.Module, declared.Name))
                    kinds.Add(new ModuleRowKind(declared.Name, declared.Mask, DeclaredParsing(declared), true));

            return kinds;
        }

        /// <summary>
        /// Whether a kind a module declared is switched off on the type (#2118, part 5e): the type lists the module and kind
        /// name among its switched-off kinds (names compared ordinally) and has no kind of that name in the module. Such a
        /// kind is read on no product of the type. Where the type has a kind of that name, the type's kind wins anyway
        /// (<see cref="IsDeclaredKindOverridden"/>): switching off never affects the type's own kinds.
        /// </summary>
        public static bool IsDeclaredKindSwitchedOff(LogProductType type, string module, string kind) =>
            type?.SwitchedOffKinds.Any(k => k.Module == module && k.Kind == kind) == true && !IsDeclaredKindOverridden(type, module, kind);

        // The ids of the sources of the declared kinds the type switched off (#2118, part 5e), on the rows that would read
        // them otherwise: still the product's, so the agents keep their read positions and a kind switched on again goes on
        // where it was. At most MaxDeclaredKinds per product, well under the configuration's MaxKnownSources.
        private static IEnumerable<string> SwitchedOffDeclaredSourceIds(ProductLogs model, LogProductType type)
        {
            if (type is null || type.SwitchedOffKinds.Count == 0 || !ReadsModules(model, type))
                yield break;

            foreach (var row in model.ModuleFolders.Where(r => r.IsReported && !IsOverridden(model, r) && !IsSetAsideForHosts(model, r)))
                foreach (var declared in row.DeclaredKinds ?? [])
                    if (IsDeclaredKindSwitchedOff(type, row.Module, declared.Name))
                        yield return LogSource.ModuleSourceId(row.Module, declared.Name, row.Host);
        }

        /// <summary>
        /// Whether a kind a module declared is overridden by the type (#2118, part 5c): the type's tree has a kind of the same
        /// name in the same module, which is read instead (its mask and parsing; the declared ones are not read).
        /// </summary>
        public static bool IsDeclaredKindOverridden(LogProductType type, string module, string kind) =>
            type?.Modules.FirstOrDefault(m => m.Name == module)?.Kinds.Any(k => k.Name == kind) == true;

        // A declared kind's start pattern and VRL as the parsing of its source; null when it has neither.
        private static LogParsing DeclaredParsing(LogDeclaredKind kind) =>
            kind.StartPattern is null && string.IsNullOrEmpty(kind.Vrl)
                ? null
                : new LogParsing { Name = $"declared for {kind.Name}", StartPattern = kind.StartPattern, Vrl = kind.Vrl };

        /// <summary>Whether a collector's row of the module table is set aside: an administrator's row names its module (#2118, part 4).</summary>
        public static bool IsOverridden(ProductLogs model, LogModuleFolder row) =>
            row.IsReported && model.ModuleFolders.Any(other => !other.IsReported && other.Module == row.Module);

        /// <summary>
        /// Whether a collector's row for every host is set aside (#2118, part 4): the module also reports from named hosts,
        /// so a host would read the same folder twice and store every line twice. The rows of the named hosts are read; a
        /// host without one reads nothing of the module until it reports with its computer name.
        /// </summary>
        public static bool IsSetAsideForHosts(ProductLogs model, LogModuleFolder row) =>
            row.IsReported && row.Host is null && model.ModuleFolders.Any(other => other.IsReported && other.Host is not null && other.Module == row.Module);

        private LogTenant TenantOf(ProductModel product) => TenantOfFolder(product.FolderId);

        private LogTenant TenantOfFolder(Guid? folderId) =>
            folderId is { } id && _folderTenants.TryGetValue(id, out var tenant) ? tenant : _store.DefaultTenant;

        private bool Knows(ProductModel product, string name, LogTenant tenant)
        {
            var model = ModelOf(product);

            if (model.Names.Any(n => n.Name == name && (n.Tenant ?? TenantOf(product)) == tenant))
                return true;

            // The own name in the product's tenant needs no entry, unless nothing marks the product's logs in use yet.
            return name == product.DisplayName && tenant == TenantOf(product) && model.HasLogs;
        }

        private IReadOnlyList<Guid> ProductsOfTypeUnlocked(string name) =>
            [.. _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name).Select(p => p.ProductId)];

        private string NameOf(ProductLogs model) => _cache.GetProduct(model.ProductId)?.DisplayName ?? model.LastSeenOwnName ?? model.ProductId.ToString();

        private string HolderMessage(string name, Guid holder)
        {
            var other = _cache.GetProduct(holder)?.DisplayName ?? (_products.TryGetValue(holder, out var model) ? $"{model.LastSeenOwnName} (deleted)" : holder.ToString());

            return $"The name '{name}' belongs to the product '{other}': a log name belongs to one product.";
        }

        private static string Describe(string name, LogTenant? tenant) => tenant is { } t ? $"{name} (tenant {t})" : name;

        // The switched-off kinds of a type as the journal names them: "<module>/<kind>", in their order.
        private static string DescribeSwitchedOff(IReadOnlyList<LogSwitchedOffKind> kinds) => string.Join(", ", kinds.Select(k => $"{k.Module}/{k.Kind}"));

        private static Guid TypeEntityId(string name)
        {
            var hash = MD5.HashData(Encoding.UTF8.GetBytes("hsm-log-product-type:" + name));
            hash[6] = (byte)(hash[6] & 0x0F | 0x30);
            hash[8] = (byte)(hash[8] & 0x3F | 0x80);
            return new Guid(hash);
        }

        public static Guid JournalEntityIdOfType(string name) => TypeEntityId(name);

        private static void CheckDescription(string description, ProductLogsValidator.Errors errors)
        {
            if (description is not null && (description.Length > 1000 || description.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')))
                errors.Add("description", "At most 1000 characters, no control characters.");
        }

        private static LogTypeRules WithRuleIds(LogTypeRules rules) => rules with
        {
            ParsingRules = WithIds(rules.ParsingRules ?? [], "rule", r => r.Id, (r, id) => r is null ? null : r with { Id = id }),
            MaskingRules = WithIds(rules.MaskingRules ?? [], "mask"),
            ClassRoutes = rules.ClassRoutes ?? [],
        };

        private static IReadOnlyList<LogMaskingRule> WithIds(IReadOnlyList<LogMaskingRule> rules, string prefix) =>
            WithIds(rules, prefix, r => r.Id, (r, id) => r is null ? null : r with { Id = id });

        private static IReadOnlyList<T> WithIds<T>(IReadOnlyList<T> items, string prefix, Func<T, string> idOf, Func<T, string, T> withId) where T : class
        {
            var used = new HashSet<string>(items.Where(i => i is not null && idOf(i) is not null).Select(idOf), StringComparer.Ordinal);
            var next = 1;
            var result = new List<T>(items.Count);

            foreach (var item in items)
            {
                if (item is null || idOf(item) is not null)
                {
                    result.Add(item);
                    continue;
                }

                string id;
                while (!used.Add(id = $"{prefix}-{next++}")) { }

                result.Add(withId(item, id));
            }

            return result;
        }

        private static void AddRuleChange<T>(List<JournalAppender.Change> changes, string property, IReadOnlyList<T> before, IReadOnlyList<T> after)
        {
            var old = JsonSerializer.Serialize(before ?? []);
            var @new = JsonSerializer.Serialize(after ?? []);

            if (old != @new)
                changes.Add(new(property, old, @new));
        }

        private static List<JournalAppender.Change> SourceChanges(IReadOnlyList<LogSource> before, IReadOnlyList<LogSource> after,
            IReadOnlyList<string> disabledBefore, IReadOnlyList<string> disabledAfter)
        {
            var changes = new List<JournalAppender.Change>();
            var old = before.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var @new = after.ToDictionary(s => s.Id, StringComparer.Ordinal);

            foreach (var source in after)
            {
                var text = JsonSerializer.Serialize(source);

                if (!old.TryGetValue(source.Id, out var previous))
                    changes.Add(new($"Log source {source.Id}", "", text));
                else if (JsonSerializer.Serialize(previous) != text)
                    changes.Add(new($"Log source {source.Id}", JsonSerializer.Serialize(previous), text));
            }

            foreach (var source in before.Where(s => !@new.ContainsKey(s.Id)))
                changes.Add(new($"Log source {source.Id}", JsonSerializer.Serialize(source), ""));

            if (!disabledBefore.SequenceEqual(disabledAfter))
                changes.Add(new("Type sources switched off", string.Join(", ", disabledBefore), string.Join(", ", disabledAfter)));

            return changes;
        }
    }
}
