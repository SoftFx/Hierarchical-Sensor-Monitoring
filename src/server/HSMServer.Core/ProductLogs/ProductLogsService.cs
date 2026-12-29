using HSMCommon.Extensions;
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

        public static ProductLogsResult<T> Invalid(string key, params string[] messages) => Invalid(new Dictionary<string, string[]> { [key] = messages });

        public static ProductLogsResult<T> Conflict(string message) => new(default, ProductLogsOutcome.Conflict, null, message);
    }


    /// <summary>
    /// A source in effect for a product: its own, its type's, or a convention source it did not list.
    /// <see cref="ModuleFolder"/> is set only on the sources the server generates from the product's module table and its
    /// type's tree (#2118): the composer knows them by it, never by their id, so no source an administrator wrote or a
    /// stored row holds is taken for one. <see cref="ModuleContainer"/> is set only on the sources the server generates from
    /// the product's module containers and its type's container categories (#2118, server 3.46.19), known by it in the same way.
    /// <see cref="SystemLog"/> is set only on the source of the type's module that reads the computer's own log.
    /// </summary>
    public sealed record EffectiveLogSource(LogSource Source, bool FromProductType, bool Implicit, ModuleFolderSource ModuleFolder = null,
        ModuleContainerSource ModuleContainer = null, bool SystemLog = false);


    /// <summary>
    /// The module and container category a generated <c>docker_logs</c> source reads (#2118, server 3.46.19), the parsing
    /// the category chose (null: none), and the product's entries of the module split by how they match:
    /// <see cref="ExactNames"/> name one container each, <see cref="Prefixes"/> every container whose name starts with
    /// one. Vector includes containers by prefix only, so the source's stamp drops the lines of a container whose name is
    /// neither one of the exact names nor starts with a prefix (a longer name that shares an exact name's start). Both
    /// lists are sorted ordinally, so reordering the product's entries changes nothing on the hosts. <see cref="Listed"/>: each
    /// name once, sorted ordinally, as the Linux agent 0.18.18 takes them for its claims (<c>module.containers</c>): whether
    /// it is a prefix and since when the product lists it (a type's default container: since when the product uses it).
    /// </summary>
    public sealed record ModuleContainerSource(string Module, string Kind, LogParsing Parsing, IReadOnlyList<string> ExactNames, IReadOnlyList<string> Prefixes,
        IReadOnlyList<ListedModuleContainer> Listed = null);


    /// <summary>
    /// A name a module container source lists for the Linux agent's claims (#2118, agent 0.18.18): the container itself, or
    /// with <see cref="Prefix"/> every container whose name starts with it, and since when the product lists it (UTC).
    /// </summary>
    public sealed record ListedModuleContainer(string Name, bool Prefix, DateTime EnteredAt);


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
    /// type's parsing the kind chose, or the declaration's start pattern and VRL (null: none). <see cref="Host"/>: the host
    /// that alone reads it (the one the folder, or the declaration, was reported from); null: every host.
    /// </summary>
    public sealed record ModuleRowKind(string Name, string Mask, LogParsing Parsing, bool Declared, string Host = null);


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
    public sealed partial class ProductLogsService : IDisposable, ILogReadableNames, IModuleFolderReports
    {
        public const string JournalEnviroment = "Product logs";

        // The keys of the stored rows, as the database reports a row it cannot read. A row that failed to read or parse is
        // in _unreadableRows: no write path replaces or removes it, and every view built from it says so.
        public const string LogSettingsRowKey = "LogSettings_";

        public static string ProductRowKey(Guid productId) => "ProductLogs_" + productId;

        public static string TypeRowKey(string name) => "LogProductType_" + name;

        public static string FolderTenantRowKey(Guid folderId) => "FolderLogTenant_" + folderId;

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

        private readonly Dictionary<Guid, ProductLogs> _products = [];
        private readonly Dictionary<string, LogProductType> _types = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, LogTenant> _folderTenants = [];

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


        public ProductLogsService(IDatabaseCore database, ITreeValuesCache cache, IJournalService journal, ILogStoreSettings store)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _journal = journal ?? throw new ArgumentNullException(nameof(journal));
            _store = store ?? new UnconfiguredLogStore();

            Load();
            CreateAgentTemplate();
            CreateServerTemplate();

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

                var nextType = typeName is null ? null : _types[typeName];
                // The product starts to use the new type's default containers now (#2118, server 3.46.20).
                var next = current with { ProductType = typeName, DefaultContainersSince = SinceOnType(current, nextType, DateTime.UtcNow) };

                if (ProductLogsValidator.ChannelConflicts(EffectiveSources(next).Select(s => s.Source)) is { Count: > 0 } conflicts)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType", [.. conflicts]);

                // Only a collision the new type adds: one the product already has with its current type, the same entries,
                // does not block the change.
                var collisionsBefore = DefaultContainerCollisions(current, TypeOfModel(current)).Select(CollisionKey).ToHashSet();

                if (DefaultContainerCollisions(next, nextType).Where(c => !collisionsBefore.Contains(CollisionKey(c))).ToList() is { Count: > 0 } collisions)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType",
                        [.. collisions.Select(c => $"The product type is refused: {DescribeCollision(product.DisplayName, typeName, c.Own, c.Default)}")]);

                if (AdministratorSourcesProblem(current, TypeOfModel(current), next, TypeOfModel(next)) is { } tooMany)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType", $"The product type is refused: {tooMany}.");

                return SaveSources(product, next, initiator, [new("Product type", current.ProductType ?? "", typeName ?? "")]);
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

                if (current.Names.FirstOrDefault(n => n.Name == name && n.Tenant == tenant) is { } entry)
                {
                    // A name the server added by itself becomes the administrator's who adds it: it then sets up the collection.
                    if (origin != LogNameOrigin.Administrator || entry.Origin == origin)
                        return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                    var taken = current with { Names = [.. current.Names.Select(n => n == entry ? n with { Origin = origin, AddedAt = DateTime.UtcNow, AddedBy = AddedBy(initiator) } : n)] };

                    return Save(product, taken, initiator, [new("Log name added by", entry.Origin.ToString(), origin.ToString())]) is { } refused
                        ? ProductLogsResult<ProductLogsView>.Conflict(refused)
                        : ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
                }

                if (!_cache.TryClaimLogName(name, productId, out var holder))
                    return ProductLogsResult<ProductLogsView>.Conflict(HolderMessage(name, holder));

                var next = current with { Names = [.. current.Names, new LogNameEntry(name, tenant, origin, DateTime.UtcNow, AddedBy(initiator))] };

                if (Save(product, next, initiator, [new("Log name", "", Describe(name, tenant))]) is { } failure)
                {
                    if (!current.Names.Any(n => n.Name == name) && name != product.DisplayName)
                        _cache.ReleaseLogName(name, productId);

                    return ProductLogsResult<ProductLogsView>.Conflict(failure);
                }

                return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
            }
        }

        private static string AddedBy(InitiatorInfo initiator) => initiator?.Info ?? initiator?.Type.ToString();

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

                if (RefusedWrite(product, current, expectedRevision) is { } refused)
                    return refused;

                // The disabled ids name sources of the product's type: a change of the type since the read would make them
                // switch off a source the caller never saw. A product without a type has no type revision to expect.
                if (expectedTypeRevision is { } expectedType)
                {
                    var typeRevision = TypeOfModel(current)?.Revision;

                    if (typeRevision != expectedType)
                        return ProductLogsResult<ProductLogsView>.Conflict(typeRevision is null
                            ? $"The product type of product '{product.DisplayName}' changed meanwhile (it has none, the request expected revision {expectedType} of one): read it again."
                            : $"The product type '{current.ProductType}' of product '{product.DisplayName}' changed meanwhile (revision {typeRevision}, the request expected {expectedType}): read it again.");
                }

                var next = current with { Sources = normalized, DisabledTypeSourceIds = disabled };

                if (ProductLogsValidator.ChannelConflicts(EffectiveSources(next).Select(s => s.Source)) is { Count: > 0 } conflicts)
                    return ProductLogsResult<ProductLogsView>.Invalid("sources", [.. conflicts]);

                if (ContainerSourcesProblem(current, TypeOfModel(current), next, TypeOfModel(next)) is { } tooManyContainers)
                    return ProductLogsResult<ProductLogsView>.Invalid("sources", $"The sources are refused: {tooManyContainers}.");

                return SaveSources(product, next, initiator, SourceChanges(current.Sources, normalized, current.DisabledTypeSourceIds, disabled));
            }
        }


        /// <summary>
        /// Moves the product's own sources (the convention entries excepted) into the source list of its product type,
        /// under the same ids, first in the list, and takes them off the product, in one write (#2118): what to read has
        /// one owner, the type when the product has one. The ids are the hosts' read positions and the effective order
        /// stays, so the product's host configuration stays byte for byte. Nothing to move is a success that changes
        /// nothing. A type that other products have refuses the move (they would read the sources too, and a host shipping
        /// two of them would store each line twice), and so does a source id the type has already. Pass expectedRevision
        /// (of the product's log model) and expectedTypeRevision (of its type) to refuse a move over a newer one.
        /// </summary>
        public ProductLogsResult<ProductLogsView> MoveSourcesToType(Guid productId, InitiatorInfo initiator, long? expectedRevision = null,
            long? expectedTypeRevision = null)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                var current = ModelOf(product);

                if (RefusedWrite(product, current, expectedRevision) is { } refused)
                    return refused;

                if (current.ProductType is null)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType",
                        $"Product '{product.DisplayName}' has no product type: make a type from it instead.");

                if (RefusedType(current.ProductType, expectedTypeRevision, out var type) is { } refusedType)
                    return ProductLogsResult<ProductLogsView>.Conflict(refusedType.Outcome == ProductLogsOutcome.NotFound
                        ? $"The product type '{current.ProductType}' of product '{product.DisplayName}' cannot be read."
                        : refusedType.Message);

                if (!current.Sources.Any(s => !LogSource.IsConventionId(s.Id)))
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                // A journal, /var/log or the containers cover a whole host: moved into a type that other products have, they
                // would be read for each of them, and a host that ships two of them would store every line once per product.
                if (ModelsOfType(type.Name).Where(p => p.ProductId != product.Id).Select(NameOf).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } others)
                    return ProductLogsResult<ProductLogsView>.Conflict(
                        $"The product type '{type.Name}' is the type of other products too ({string.Join(", ", others.Take(10))}): they would read these sources as well, " +
                        "and a host that ships two of them would store each line once per product. Move them while the product is the type's only product.");

                return MoveOwnSources(product, current, type, typeIsNew: false, initiator);
            }
        }

        /// <summary>
        /// Makes a product type from a product without one (#2118): a new type of the given name (checked as
        /// <see cref="CreateType"/> checks it), the product's own sources moved into its source list as
        /// <see cref="MoveSourcesToType"/> moves them, and the type set on the product, in one write. A product write the
        /// database refuses removes the new type again. Pass expectedRevision (of the product's log model) to refuse a
        /// change made over a newer one.
        /// </summary>
        public ProductLogsResult<ProductLogsView> MakeTypeFromProduct(Guid productId, string typeName, string description, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            var errors = new ProductLogsValidator.Errors();

            if (ProductLogsValidator.CheckTypeName(typeName) is { } problem)
                errors.Add("name", problem);

            CheckDescription(description, errors);

            if (errors.Any)
                return ProductLogsResult<ProductLogsView>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                var current = ModelOf(product);

                if (RefusedWrite(product, current, expectedRevision) is { } refused)
                    return refused;

                if (current.ProductType is not null)
                    return ProductLogsResult<ProductLogsView>.Invalid("productType",
                        $"Product '{product.DisplayName}' has the product type '{current.ProductType}' already: a type is made from a product without one.");

                if (UnreadableType(typeName) is { } unreadable)
                    return ProductLogsResult<ProductLogsView>.Conflict(unreadable.Message);

                if (_types.ContainsKey(typeName))
                    return ProductLogsResult<ProductLogsView>.Conflict($"The product type '{typeName}' exists already.");

                return MoveOwnSources(product, current, new LogProductType { Name = typeName, Description = description }, typeIsNew: true, initiator);
            }
        }

        // Under the lock: the type with the product's own sources first in its list (same ids), and the product of that type
        // with its convention entries only; the type is written first, and put back as it was (a new one removed) when the
        // product's write is refused.
        private ProductLogsResult<ProductLogsView> MoveOwnSources(ProductModel product, ProductLogs current, LogProductType type, bool typeIsNew,
            InitiatorInfo initiator)
        {
            var moved = current.Sources.Where(s => !LogSource.IsConventionId(s.Id)).ToList();
            var movedIds = moved.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

            if (type.Sources.FirstOrDefault(s => movedIds.Contains(s.Id)) is { } clash)
                return ProductLogsResult<ProductLogsView>.Invalid("sources",
                    $"The product type '{type.Name}' has a source with the id '{clash.Id}' already: change one of them first.");

            var errors = new ProductLogsValidator.Errors();
            var typeSources = ProductLogsValidator.NormalizeSources([.. moved, .. type.Sources], ofType: true, errors);

            if (errors.Any)
                return ProductLogsResult<ProductLogsView>.Invalid(errors.ToDictionary());

            var nextType = type with { Sources = typeSources };
            var kept = current.Sources.Where(s => LogSource.IsConventionId(s.Id)).ToList();
            var disabled = current.DisabledTypeSourceIds.Where(id => !movedIds.Contains(id)).ToList();
            var next = current with { ProductType = type.Name, Sources = kept, DisabledTypeSourceIds = disabled };

            if (ProductLogsValidator.ChannelConflicts(EffectiveSources(next, nextType).Select(s => s.Source)) is { Count: > 0 } conflicts)
                return ProductLogsResult<ProductLogsView>.Invalid("sources", [.. conflicts]);

            List<JournalAppender.Change> typeChanges = typeIsNew
                ? [new("Product type", "", type.Name), .. SourceChanges([], typeSources, [], [])]
                : SourceChanges(type.Sources, typeSources, [], []);

            var saved = SaveType(nextType, initiator, typeChanges, rulesChanged: typeIsNew);

            if (!saved.Success)
                return ProductLogsResult<ProductLogsView>.Conflict(saved.Message);

            var changes = new List<JournalAppender.Change>();

            if (typeIsNew)
                changes.Add(new("Product type", "", type.Name));

            changes.AddRange(SourceChanges(current.Sources, kept, current.DisabledTypeSourceIds, disabled));

            if (Save(product, next, initiator, changes) is { } failure)
            {
                var typeId = TypeEntityId(type.Name);
                var path = $"product type {type.Name}";
                bool restored;

                if (typeIsNew)
                {
                    if (restored = TryWrite(() => _database.RemoveLogProductType(type.Name), $"The product type {type.Name} could not be removed after a refused product write"))
                    {
                        _types.Remove(type.Name);
                        Journal(typeId, null, path, initiator, [new("Product type", type.Name, "")]);
                    }
                }
                else if (restored = TryWrite(() => _database.PutLogProductType(ProductLogsEntityMapper.ToEntity(type)), $"The product type {type.Name} could not be put back after a refused product write"))
                {
                    _types[type.Name] = type;
                    Journal(typeId, null, path, initiator, SourceChanges(typeSources, type.Sources, [], []));
                }

                if (restored)
                    return ProductLogsResult<ProductLogsView>.Conflict(failure);

                // The type keeps the copies (stored and journaled as written); the product keeps its own sources under the
                // same ids, which the composition reads once, from the product (EffectiveSources).
                foreach (var productId in ProductsOfType(type.Name))
                    SourcesChanged?.Invoke(productId);

                var ids = string.Join(", ", movedIds.Order(StringComparer.Ordinal));

                return ProductLogsResult<ProductLogsView>.Conflict(typeIsNew
                    ? $"{failure} The product type '{type.Name}' made for it could not be removed again: it is left with copies of the product's sources ({ids}), and the product is not of that type. Remove the type, or delete these sources from it."
                    : $"{failure} The product type '{type.Name}' could not be put back: it is left with copies of the product's own sources ({ids}) under the same ids. The product's hosts read each of them once, from the product; delete them from the type or from the product to finish.");
            }

            foreach (var productId in ProductsOfType(type.Name))
                SourcesChanged?.Invoke(productId);

            return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
        }


        /// <summary>
        /// Replaces the product's module table (#2118): module to log folder, rows an administrator enters. Pass
        /// expectedRevision (of the product's log model) to refuse a change made over a newer one. Each row is read through
        /// the kinds its module has in the product's type (one folder source per kind); a module without kinds is not read.
        /// <paramref name="containers"/> (#2118, server 3.46.18) are the containers of the product's modules, written in the
        /// same row, revision and journal as the table; null keeps the product's list as it is (a caller that predates it),
        /// an empty list removes every one (<see cref="ProductLogsValidator.NormalizeModuleContainers"/>). An entry keeps the
        /// time the product first listed its name (<see cref="LogModuleContainer.EnteredAt"/>; switching to or from a prefix
        /// alone keeps it); a name added or changed is entered now. From server 3.46.19 they are read through the container
        /// category of their module in the product's type (<see cref="ModuleContainerSources"/>), and count toward the cap of
        /// module sources as the administrator's rows do. A row added for a module that reports from named hosts is read by
        /// those hosts, under the source ids their reported folders have (<see cref="LogModuleFolder.OfReportingHosts"/>); the
        /// server decides it when the row is added, and a row the product had already keeps what it was.
        /// </summary>
        public ProductLogsResult<ProductLogsView> SetModuleFolders(Guid productId, IReadOnlyList<LogModuleFolder> rows, InitiatorInfo initiator,
            long? expectedRevision = null, IReadOnlyList<LogModuleContainer> containers = null)
        {
            var errors = new ProductLogsValidator.Errors();
            var normalized = ProductLogsValidator.NormalizeModuleFolders(rows, errors);
            var normalizedContainers = containers is null ? null : ProductLogsValidator.NormalizeModuleContainers(containers, errors);

            if (errors.Any)
                return ProductLogsResult<ProductLogsView>.Invalid(errors.ToDictionary());

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                var current = ModelOf(product);

                if (RefusedWrite(product, current, expectedRevision) is { } refused)
                    return refused;

                static string Describe(LogModuleFolder row) => $"{row.Module}: {row.Folder}";

                // The rows the collectors reported (part 4) are theirs: kept as they are, after the administrator's.
                var reported = current.ModuleFolders.Where(row => row.IsReported).ToList();
                normalized = [.. normalized.Select(row => row with
                {
                    OfReportingHosts = current.ModuleFolders.FirstOrDefault(r => !r.IsReported && r.Module == row.Module) is { } entered
                        ? entered.OfReportingHosts
                        : ReportsPerHost(current, row.Module),
                })];
                var before = current.ModuleFolders.Where(row => !row.IsReported).Select(Describe).ToList();
                var after = normalized.Select(Describe).ToList();
                var changes = before.Except(after, StringComparer.Ordinal).Select(r => new JournalAppender.Change("Module folder", r, ""))
                    .Concat(after.Except(before, StringComparer.Ordinal).Select(r => new JournalAppender.Change("Module folder", "", r)))
                    .ToList();

                var now = DateTime.UtcNow;
                var nextContainers = normalizedContainers is null ? current.ModuleContainers : EnteredContainers(current.ModuleContainers, normalizedContainers, now);
                var containersBefore = current.ModuleContainers.Select(DescribeContainer).ToList();
                var containersAfter = nextContainers.Select(DescribeContainer).ToList();

                var containerChanges = containersBefore.Except(containersAfter, StringComparer.Ordinal).Select(c => new JournalAppender.Change("Module container", c, ""))
                    .Concat(containersAfter.Except(containersBefore, StringComparer.Ordinal).Select(c => new JournalAppender.Change("Module container", "", c)))
                    .ToList();

                // The same entries in another order change the row, though not what any module lists: journaled as the list,
                // with a change of the folders or without.
                if (containerChanges.Count == 0 && !containersBefore.SequenceEqual(containersAfter, StringComparer.Ordinal))
                    containerChanges.Add(new("Module containers", string.Join(", ", containersBefore), string.Join(", ", containersAfter)));

                changes.AddRange(containerChanges);

                if (changes.Count == 0)
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                var next = current with
                {
                    ModuleFolders = [.. normalized, .. reported],
                    ModuleContainers = nextContainers,
                    DefaultContainersSince = normalizedContainers is null ? current.DefaultContainersSince : SinceAfterWrite(current, TypeOfModel(current), nextContainers, now),
                };

                // One container, one module, on what the product reads (#2118, server 3.46.20): its own entries and its type's
                // default containers of the modules it lists none for. Only a collision this write adds is refused: one the
                // product already had (stored by an earlier server, say) does not block an edit that leaves it as it was.
                if (normalizedContainers is not null)
                {
                    var collisionErrors = new ProductLogsValidator.Errors();
                    var collisionsBefore = DefaultContainerCollisions(current, TypeOfModel(current)).Select(CollisionKey).ToHashSet();

                    foreach (var collision in DefaultContainerCollisions(next, TypeOfModel(next)))
                        if (!collisionsBefore.Contains(CollisionKey(collision)))
                            collisionErrors.Add($"containers[{IndexOfEntry(nextContainers, collision.Own)}].name",
                                DescribeCollision(product.DisplayName, next.ProductType, collision.Own, collision.Default));

                    if (collisionErrors.Any)
                        return ProductLogsResult<ProductLogsView>.Invalid(collisionErrors.ToDictionary());
                }

                if (AdministratorSourcesProblem(current, TypeOfModel(current), next, TypeOfModel(next)) is { } tooMany)
                    return ProductLogsResult<ProductLogsView>.Invalid("modules", $"The module table is refused: {tooMany}.");

                return SaveSources(product, next, initiator, changes);
            }
        }


        // The entries written, each with the time the product first listed its name: an entry of a name the product listed
        // keeps that time (a change of the module or of the prefix flag alone included), a new or changed name is entered now.
        private static IReadOnlyList<LogModuleContainer> EnteredContainers(IReadOnlyList<LogModuleContainer> current, IReadOnlyList<LogModuleContainer> written,
            DateTime now) =>
            [.. written.Select(c => c with
            {
                EnteredAt = current.FirstOrDefault(e => e.Name == c.Name) is { } listed ? listed.EnteredAt : now,
            })];

        private static int IndexOfEntry(IReadOnlyList<LogModuleContainer> entries, LogModuleContainer entry)
        {
            for (var i = 0; i < entries.Count; i++)
                if (ReferenceEquals(entries[i], entry) || entries[i].Module == entry.Module && entries[i].Name == entry.Name && entries[i].Prefix == entry.Prefix)
                    return i;

            return -1;
        }

        // When the product started to use its type's default containers, after a write of its module containers (#2118, server
        // 3.46.20): a module of the type with a default whose own entries the write removed uses the default from now ("Reset
        // to default"); a module with entries of its own, or without a default, keeps no time; the others keep theirs. So a
        // time is kept only where a default is in effect, and a product whose type has no default keeps none.
        private static IReadOnlyList<LogModuleSince> SinceAfterWrite(ProductLogs current, LogProductType type, IReadOnlyList<LogModuleContainer> next, DateTime now)
        {
            bool HasDefault(string module) => type?.Modules.Any(m => m.Name == module && m.DefaultContainer is not null) == true;

            var listed = next.Select(c => c.Module).ToHashSet(StringComparer.Ordinal);
            var reset = current.ModuleContainers.Select(c => c.Module).Where(m => !listed.Contains(m) && HasDefault(m)).Distinct(StringComparer.Ordinal).ToList();

            return [.. current.DefaultContainersSince.Where(s => !listed.Contains(s.Module) && !reset.Contains(s.Module) && HasDefault(s.Module)),
                    .. reset.Select(m => new LogModuleSince { Module = m, Since = now })];
        }

        private static (string, string, bool, string, string, bool) CollisionKey((LogModuleContainer Own, LogModuleContainer Default) c) =>
            (c.Own.Module, c.Own.Name, c.Own.Prefix, c.Default.Module, c.Default.Name, c.Default.Prefix);

        // When the product started to use the default containers of the type it gets (#2118, server 3.46.20): now, for every
        // module of the type with a default container the product lists no containers for.
        private static IReadOnlyList<LogModuleSince> SinceOnType(ProductLogs current, LogProductType type, DateTime now) =>
            [.. (type?.Modules ?? []).Where(m => m.DefaultContainer is not null && !current.ModuleContainers.Any(c => c.Module == m.Name))
                .Select(m => new LogModuleSince { Module = m.Name, Since = now })];

        // A collision of a product's own module container with its type's default container of another module (#2118, server 3.46.20).
        private static string DescribeCollision(string product, string type, LogModuleContainer own, LogModuleContainer @default)
        {
            static string Entry(LogModuleContainer c) => c.Prefix ? $"names starting with '{c.Name}'" : $"'{c.Name}'";

            return $"On the product '{product}', the module '{own.Module}' lists {Entry(own)}, and the type '{type}' gives the module '{@default.Module}' " +
                   $"the default container {Entry(@default)}, read while the product lists no containers of '{@default.Module}': both name the same " +
                   $"containers, and a container is read for one module. List the containers of '{@default.Module}' on the product, or change one of the two.";
        }

        // A module container as the journal names it: the module, then the name or the prefix.
        private static string DescribeContainer(LogModuleContainer c) => c.Prefix ? $"{c.Module}: names starting with {c.Name}" : $"{c.Module}: {c.Name}";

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
        /// cap. A folder that passes <see cref="ProductLogsValidator.MaxKinds"/> without its kinds is refused.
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
            IReadOnlyList<LogDeclaredKind> takenKinds = [];

            // Why all the report's kinds are left out, and the row has none.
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
                var index = IndexOfReported(rows, module, host);
                var previousKinds = index >= 0 ? rows[index].DeclaredKinds : [];

                // The product-wide caps, over the kinds of the product's other reported rows and this row's as reported now.
                if (takenKinds.Count > 0)
                {
                    var others = rows.Where((row, i) => row.IsReported && i != index).SelectMany(row => row.DeclaredKinds).ToList();
                    var kindCount = others.Count + takenKinds.Count;
                    var kindBytes = others.Concat(takenKinds).Sum(ProductLogsValidator.DeclaredKindBytes);

                    if (kindCount > ProductLogsValidator.MaxDeclaredKinds)
                        capProblem = $"the product's declared-kind cap is reached: its reported rows would hold {kindCount} declared kinds, at most {ProductLogsValidator.MaxDeclaredKinds}";
                    else if (kindBytes > ProductLogsValidator.MaxDeclaredKindBytes)
                        capProblem = $"the product's declared-kind cap is reached: their text would take about {kindBytes} bytes, at most {ProductLogsValidator.MaxDeclaredKindBytes}";

                    if (capProblem is not null)
                        takenKinds = [];
                }

                if (index < 0 && rows.Count(row => row.IsReported) >= ProductLogsValidator.MaxReportedModuleFolders)
                    return $"The log folder report is refused: the product has {ProductLogsValidator.MaxReportedModuleFolders} module folders reported by collectors, the most it takes.";

                // A cap clears the row's kinds (part 5c): kinds kept from an earlier report would go on being read as if the
                // module still declared them.
                var next = new LogModuleFolder { Module = module, Folder = folder, Origin = LogSourceOrigin.Collector, Host = host, DeclaredKinds = takenKinds };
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
                // refused.
                var nextModel = With(next);

                if (ModuleSourcesProblem(current, type, nextModel, type) is { } tooMany)
                {
                    if (next.DeclaredKinds.Count == 0)
                        return $"The log folder report is refused: {tooMany}.";

                    next = next with { DeclaredKinds = [] };
                    nextModel = With(next);

                    if (ModuleSourcesProblem(current, type, nextModel, type) is { } bareTooMany)
                        return $"The log folder report is refused: {bareTooMany}.";

                    capProblem = tooMany;
                }

                // What is answered once the folder was taken: the kinds left out for a cap, or each kind refused by its index.
                var partial = capProblem is not null
                    ? $"The log folder is taken; its {declaredKinds.Count} declared kinds are not stored and the row has none" +
                      (previousKinds.Count == 0 ? "" : $" (the {previousKinds.Count} it had are cleared)") + $": {capProblem}." +
                      (refusedKinds.Any ? $" Refused besides: {refusedKinds}" : "")
                    : refusedKinds.Any
                        ? $"The log folder is taken; {declaredKinds.Count - takenKinds.Count} of its {declaredKinds.Count} declared kinds are refused and not stored: {refusedKinds}"
                        : null;

                // The first report of the product's agent decides whether the product takes the agent's template: also one
                // a server before 3.46.26 already stored.
                var decides = module == AgentModuleName && !current.AgentTemplateDecided;
                var same = index >= 0 && rows[index] == next;

                // The same report again changes nothing (a collector reports at every start); the answer is the same.
                if (same && !decides)
                    return partial;

                var change = new JournalAppender.Change("Reported module folder", index < 0 ? "" : DescribeReported(rows[index]), DescribeReported(next));

                if (decides)
                    nextModel = nextModel with { AgentTemplateDecided = true };

                // A failure of the database is the server's own: thrown, so that the collector sends the report again.
                if (Save(product, nextModel, initiator, same ? [] : [change]) is { } failure)
                    throw new InvalidOperationException(failure);

                if (decides && TakesAgentTemplate(current))
                    GiveAgentTemplate(product);

                SourcesChanged?.Invoke(productId);
                return partial;
            }
        }

        // The row a module reported from the host (null: for every host); -1 when there is none.
        private static int IndexOfReported(List<LogModuleFolder> rows, string module, string host) =>
            rows.FindIndex(row => row.IsReported && row.Module == module && string.Equals(row.Host, host, StringComparison.OrdinalIgnoreCase));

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

                var current = ModelOf(product);

                if (RefusedWrite(product, current, expectedRevision) is { } refused)
                    return refused;

                var rows = current.ModuleFolders.ToList();
                var index = IndexOfReported(rows, module, host);

                if (index < 0)
                    return ProductLogsResult<ProductLogsView>.NotFound(
                        $"Product '{product.DisplayName}' has no folder reported by module '{module}' {(host is null ? "for every host" : $"from host '{host}'")}.");

                var removed = rows[index];
                rows.RemoveAt(index);

                return SaveSources(product, current with { ModuleFolders = rows }, initiator,
                    [new("Reported module folder", DescribeReported(removed), "")]);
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
                    if (!string.IsNullOrEmpty(name))
                        names.GetOrAdd(tenant, () => new SortedSet<string>(StringComparer.Ordinal)).Add(name);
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

                if (!TryWrite(() => _database.RemoveProductLogs(deletedProductId),
                        $"The log model of the deleted product {deletedProductId} could not be removed"))
                    return ProductLogsResult<IReadOnlyList<string>>.Conflict("The names could not be released: the database refused the change.");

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
                return RefusedType(name, null, out var type) ?? ProductLogsResult<LogProductType>.Ok(type);
        }

        // Under the lock: the conflict of a type whose stored row cannot be read, null otherwise.
        private ProductLogsResult<LogProductType> UnreadableType(string name) =>
            name is not null && _unreadableRows.Contains(TypeRowKey(name)) ? ProductLogsResult<LogProductType>.Conflict(UnreadableMessage(TypeRowKey(name))) : null;

        // Under the lock: why the type cannot be given or changed (its stored row cannot be read, there is none, or it is not
        // of the revision the caller read); null, with the type, otherwise.
        private ProductLogsResult<LogProductType> RefusedType(string name, long? expectedRevision, out LogProductType type)
        {
            type = null;

            if (UnreadableType(name) is { } unreadable)
                return unreadable;

            if (name is null || !_types.TryGetValue(name, out type))
                return ProductLogsResult<LogProductType>.NotFound();

            return expectedRevision is { } expected && expected != type.Revision
                ? ProductLogsResult<LogProductType>.Conflict(
                    $"The product type '{name}' changed meanwhile (revision {type.Revision}, the request expected {expected}): read it again.")
                : null;
        }

        public IReadOnlyList<Guid> ProductsOfType(string name)
        {
            lock (_lock)
                return [.. ModelsOfType(name).Select(p => p.ProductId)];
        }

        // A deleted product's model keeps its type but cannot be given another: it does not hold the type.
        private IEnumerable<ProductLogs> ModelsOfType(string name) => _products.Values.Where(p => p.OrphanedAt is null && p.ProductType == name);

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

                return SaveType(new LogProductType { Name = name, Description = description }, initiator, [new("Product type", "", name)]);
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
                if (RefusedType(name, null, out var current) is { } refused)
                    return refused;

                if (current.Description == description)
                    return ProductLogsResult<LogProductType>.Ok(current);

                return SaveType(current with { Description = description }, initiator,
                    [new("Description", current.Description ?? "", description ?? "")]);
            }
        }

        public ProductLogsResult<LogProductType> DeleteType(string name, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (RefusedType(name, null, out var current) is { } refused)
                    return refused;

                var users = ModelsOfType(name).ToList();

                if (users.Count > 0)
                    return ProductLogsResult<LogProductType>.Conflict(
                        $"The product type '{name}' is the type of {users.Count} product(s) ({string.Join(", ", users.Take(10).Select(p => NameOf(p)))}): set another type on them first.");

                if (!TryWrite(() => _database.RemoveLogProductType(name), $"The product type {name} could not be removed"))
                    return ProductLogsResult<LogProductType>.Conflict("The product type could not be removed: the database refused the change.");

                _types.Remove(name);
                Journal(TypeEntityId(name), null, $"product type {name}", initiator, [new("Product type", name, "")]);
                RulesChanged?.Invoke();

                return ProductLogsResult<LogProductType>.Ok(current);
            }
        }

        /// <summary>Replaces the sources of a type. Pass expectedRevision (of the type) to refuse a change made over a newer one.</summary>
        public ProductLogsResult<LogProductType> SetTypeSources(string name, IReadOnlyList<LogSource> sources, InitiatorInfo initiator,
            long? expectedRevision = null)
        {
            lock (_lock)
            {
                if (RefusedType(name, expectedRevision, out var current) is { } refused)
                    return refused;

                var errors = new ProductLogsValidator.Errors();
                var normalized = ProductLogsValidator.NormalizeSources(sources, ofType: true, errors, existing: current.Sources);

                if (errors.Any)
                    return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

                var next = current with { Sources = normalized };

                if (ProductLogsValidator.ChannelConflicts(normalized) is { Count: > 0 } own)
                    return ProductLogsResult<LogProductType>.Invalid("sources", [.. own]);

                // A channel the type takes must not be one a product of the type reads already.
                var conflicts = new List<string>();

                foreach (var product in ModelsOfType(name))
                    foreach (var conflict in ProductLogsValidator.ChannelConflicts(EffectiveSources(product, next).Select(s => s.Source)))
                        conflicts.Add($"Product '{NameOf(product)}': {conflict}");

                if (conflicts.Count > 0)
                    return ProductLogsResult<LogProductType>.Invalid("sources", [.. conflicts.Take(20)]);

                var tooManyContainers = ModelsOfType(name).Select(product => ContainerSourcesProblem(product, current, product, next) is { } problem
                    ? $"Product '{NameOf(product)}': {problem}." : null).Where(p => p is not null).Take(20).ToList();

                if (tooManyContainers.Count > 0)
                    return ProductLogsResult<LogProductType>.Invalid("sources", [.. tooManyContainers]);

                return SaveTypeSources(next, initiator, SourceChanges(current.Sources, normalized, [], []), rulesChanged: false);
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
                if (RefusedType(name, expectedRevision, out var current) is { } refused)
                    return refused;

                var next = current with
                {
                    ParsingRules = rules.ParsingRules,
                    MaskingRules = rules.MaskingRules,
                    ClassRoutes = rules.ClassRoutes,
                    DefaultClass = rules.DefaultClass,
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

                return SaveType(next, initiator, changes);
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
        /// A module's <see cref="LogTypeModule.DefaultContainer"/> (#2118, server 3.46.20): null keeps the default the stored
        /// module of that name has (a caller that predates it, as an older page or client), unless the module no longer has a
        /// container category; one without a name (<see cref="LogDefaultContainer.Name"/> null) removes it.
        /// </summary>
        public ProductLogsResult<LogProductType> SetTypeModules(string name, IReadOnlyList<LogTypeModule> modules, IReadOnlyList<LogParsing> parsings,
            long? expectedRevision, InitiatorInfo initiator, IReadOnlyList<LogSwitchedOffKind> switchedOffKinds = null)
        {
            var errors = new ProductLogsValidator.Errors();
            modules = [.. (modules ?? []).Select(m => m is null ? null : m with { Kinds = m.Kinds ?? [] })];
            parsings ??= [];
            // A default left out is resolved against the stored tree inside the write's lock (below); a removed one is none.
            ProductLogsValidator.CheckTypeModules(WithoutRemovedDefaults(modules), parsings, errors);
            ProductLogsValidator.CheckSwitchedOffKinds(switchedOffKinds, errors);

            if (errors.Any)
                return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

            // Checked in the order given (the keys of the errors index the request). Kept as stored: a module's file
            // categories first, then its container category (stored apart, so that a server before 3.46.18 ignores it),
            // whose mask is not read and not kept.
            modules = [.. modules.Select(m => m with
            {
                Kinds = [.. m.Kinds.Where(k => k.ReadsFiles), .. m.Kinds.Where(k => !k.ReadsFiles).Select(k => k with { Mask = null })],
            })];

            BeforeTypeModulesLock?.Invoke();

            lock (_lock)
            {
                if (RefusedType(name, expectedRevision, out var current) is { } refused)
                    return refused;

                // A default left out keeps the one the module has in the tree this write replaces (#2118, server 3.46.20), so
                // a write that predates defaults never brings back one another write removed or changed meanwhile. A kept
                // default is checked with the others (two defaults naming the same containers).
                (modules, var kept) = WithKeptDefaults(current, modules);
                modules = WithKeptFolders(current, modules);

                if (kept)
                {
                    var keptErrors = new ProductLogsValidator.Errors();
                    ProductLogsValidator.CheckTypeModules(modules, parsings, keptErrors);

                    if (keptErrors.Any)
                        return ProductLogsResult<LogProductType>.Invalid(keptErrors.ToDictionary());
                }

                // A default container keeps the time the module got its name (#2118, server 3.46.20; switching to or from a
                // prefix alone keeps it, as a product's entry does); a name added or changed, or moved from another module, is
                // entered now: it is a new value for every product that reads the module's default.
                var now = DateTime.UtcNow;

                modules = [.. modules.Select(m => m.DefaultContainer is not { } given ? m : m with
                {
                    DefaultContainer = given with
                    {
                        EnteredAt = current.Modules.FirstOrDefault(c => c.Name == m.Name)?.DefaultContainer is { } was && was.Name == given.Name ? was.EnteredAt : now,
                    },
                })];

                // Each parsing is a program of its own on the hosts (a remap in the file of each kind that chose it), checked
                // above as the agents check it; the type's shared pipeline does not change with the tree.
                var next = current with
                {
                    Modules = modules,
                    Parsings = parsings,
                    SwitchedOffKinds = switchedOffKinds ?? current.SwitchedOffKinds,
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

                foreach (var product in ModelsOfType(name))
                    if (AdministratorSourcesProblem(product, current, product, next) is { } problem)
                        tooMany.Add($"Product '{NameOf(product)}': {problem}.");

                if (tooMany.Count > 0)
                    return ProductLogsResult<LogProductType>.Invalid("modules", [.. tooMany.Take(20)]);

                // A changed default container reaches every product of the type at once (#2118, server 3.46.20): refused when,
                // on a product that reads it, it names a container one of the product's own entries names too.
                var collisionErrors = new ProductLogsValidator.Errors();

                foreach (var product in ModelsOfType(name))
                {
                    var before = DefaultContainerCollisions(product, current).Select(CollisionKey).ToHashSet();

                    foreach (var (own, @default) in DefaultContainerCollisions(product, next))
                        if (!before.Contains(CollisionKey((own, @default))))
                            collisionErrors.Add($"modules[{IndexOfModule(modules, @default.Module)}].defaultContainer.name", DescribeCollision(NameOf(product), name, own, @default));
                }

                if (collisionErrors.Any)
                    return ProductLogsResult<LogProductType>.Invalid(collisionErrors.ToDictionary());

                return SaveTypeSources(next, initiator, changes);
            }
        }

        /// <summary>Called right before <see cref="SetTypeModules"/> takes the service's lock (tests: a write in between).</summary>
        internal Action BeforeTypeModulesLock { get; set; }

        // The modules written with a default container that has no name (a removal) as none.
        private static IReadOnlyList<LogTypeModule> WithoutRemovedDefaults(IReadOnlyList<LogTypeModule> modules) =>
            [.. modules.Select(m => m is { DefaultContainer: { Name: null } } ? m with { DefaultContainer = null } : m)];

        // The modules written, a default container left out (null) taken from the stored module of the same name (#2118,
        // server 3.46.20; a caller that predates it keeps the defaults), unless the module has no container category any more;
        // a default without a name removed. Kept: whether a default was taken from the stored tree.
        private static (IReadOnlyList<LogTypeModule> Modules, bool Kept) WithKeptDefaults(LogProductType stored, IReadOnlyList<LogTypeModule> modules)
        {
            var kept = false;

            IReadOnlyList<LogTypeModule> result = [.. WithoutRemovedDefaults(modules).Zip(modules, (m, given) =>
            {
                if (m is not { DefaultContainer: null } || given.DefaultContainer is not null || !m.Kinds.Any(k => k is not null && k.ReadsContainer) ||
                    stored?.Modules.FirstOrDefault(s => s.Name == m.Name)?.DefaultContainer is not { } stays)
                    return m;

                kept = true;
                return m with { DefaultContainer = stays };
            })];

            return (result, kept);
        }

        // The modules written, a folder left out (null) taken from the stored module of the same name (#2118, server 3.46.23; a
        // caller that predates it keeps the folders), unless the module reads a container now; an empty one is none: the
        // folder the module reports itself.
        private static IReadOnlyList<LogTypeModule> WithKeptFolders(LogProductType stored, IReadOnlyList<LogTypeModule> modules) =>
            [.. modules.Select(m => m with
            {
                Folder = m.Folder is { } given ? (given.Length == 0 ? null : given)
                    : m.Kinds.Any(k => !k.ReadsFiles) ? null
                    : stored.Modules.FirstOrDefault(s => s.Name == m.Name)?.Folder,
            })];

        private static int IndexOfModule(IReadOnlyList<LogTypeModule> modules, string module)
        {
            for (var i = 0; i < modules.Count; i++)
                if (modules[i]?.Name == module)
                    return i;

            return -1;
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
            rules = WithIds(rules ?? []);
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

                var saved = TryWrite(() => _database.PutLogSettings(LogSettings(rules, _globalMaskingRevision + 1, _agentTemplateCreated, _serverTemplateCreated)), "The masking rules of all types could not be saved");

                if (!saved)
                    return ProductLogsResult<IReadOnlyList<LogMaskingRule>>.Conflict("The masking rules could not be saved: the database refused the change.");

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
                                attached = AddLogName(productId, value.Name, tenant, InitiatorInfo.AsSystemInfo("log store"), LogNameOrigin.Store).Success;
                        }
                    }

                    states.Add(new StoreNameState(tenant, value.Name, value.Lines, holder, attached));
                }
            }

            return states;
        }


        // === What the sensors from logs, the generation and the agents read ===

        /// <summary>
        /// What the sensors from logs run on at a tick (#2041), read under one lock: every root product whose logs are in use
        /// with its log names, each with its tenant.
        /// </summary>
        public IReadOnlyList<LogSensorProduct> GetLogSensorProducts()
        {
            lock (_lock)
            {
                var products = new List<LogSensorProduct>();

                foreach (var product in _cache.GetProducts().Where(p => p.IsRoot))
                {
                    if (!_products.TryGetValue(product.Id, out var model) || !model.HasLogs || model.OrphanedAt is not null)
                        continue;

                    var tenant = TenantOf(product);
                    var names = model.Names.Select(entry => (entry.Name, entry.Tenant ?? tenant))
                        .Prepend((product.DisplayName, tenant)).Distinct();

                    products.Add(new LogSensorProduct(product.Id, product.DisplayName, [.. names]));
                }

                return products;
            }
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
        /// What the host configuration of the product's agents is composed from (step 3): its name, type, folder tenant,
        /// sources in effect and rules. A conflict while a stored row it needs cannot be read (the masking rules of all
        /// types, the product's own row, its type, its folder's tenant): a configuration without the masking rules would let
        /// the credentials they mask leave the host, and one in the default tenant would write the product's lines where
        /// they can never be moved from. NotFound for an unknown product; Ok with a null value when nobody set up the
        /// collection of the product's logs (<see cref="ProductLogs.CollectsLogs"/>: nothing is composed for it, though its
        /// old lines may be in the store).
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

                // The folders of the template's modules are read as rows of the product's own (#2118, mockup v4).
                model = WithTemplateFolders(model, type);

                if (!model.CollectsLogs)
                    return ProductLogsResult<Host.HostLogInput>.Ok(null);

                // The type's sources the product switched off (#2102) and the sources of the declared kinds the type switched
                // off (#2118 part 5e), and what a host reads under its short name: still the product's, so the agents keep their
                // read positions.
                var switchedOff = (type?.Sources ?? []).Where(s => model.DisabledTypeSourceIds.Contains(s.Id)).Select(s => s.Id)
                    .Concat(SwitchedOffDeclaredSourceIds(model, type)).Concat(SourceIdsReadUnderShortName(model, type)).ToList();

                // The sources of an agent that does not take module containers (#2118, server 3.46.19): those of 3.46.18.
                var sources = EffectiveSources(model);
                var older = sources.Any(s => s.ModuleContainer is not null) ? EffectiveSources(model, moduleContainers: false) : null;

                return ProductLogsResult<Host.HostLogInput>.Ok(new Host.HostLogInput(product.Id, product.DisplayName, model.ProductType, TenantOf(product),
                    sources, new LogRuleSet(_globalMasking, type is null ? [] : [type]), switchedOff) { SourcesForOlderAgents = older });
            }
        }

        // === Internals ===

        private void Load()
        {
            var products = _database.GetAllProductLogs();
            var types = _database.GetAllLogProductTypes();
            var tenants = _database.GetAllFolderLogTenants();

            foreach (var key in products.UnreadableKeys.Concat(types.UnreadableKeys).Concat(tenants.UnreadableKeys))
                _unreadableRows.Add(key);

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
                    _agentTemplateCreated = settings.AgentTemplateCreated;
                    _serverTemplateCreated = settings.ServerTemplateCreated;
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
                        TrySave(model with { OrphanedAt = DateTime.UtcNow }, "a product deleted while the log model was not running");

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

                            // Refused: the next start tries again.
                            if (_serverTemplateCreated && IsSelfMonitoring(product) && !GiveServerTemplate(product))
                                _serverTemplateCreated = !TryWrite(() => _database.PutLogSettings(LogSettings(_globalMasking, _globalMaskingRevision, _agentTemplateCreated, false)),
                                    "The refused assignment of the server's template could not be recorded");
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
                                    var orphaned = model with { OrphanedAt = DateTime.UtcNow, LastSeenOwnName = product.DisplayName };

                                    if (TrySave(orphaned, "a deleted product"))
                                        Journal(product.Id, product.Id, product.DisplayName, InitiatorInfo.System,
                                            [.. NamesOf(orphaned).Select(n => new JournalAppender.Change("Orphaned log name", "", n))]);
                                }
                                else
                                {
                                    _products.Remove(product.Id);
                                    TryWrite(() => _database.RemoveProductLogs(product.Id), $"The log model of product {product.Id} could not be removed");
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
                // another tenant stays, since the lines written under it are there; so does one an administrator added that
                // alone sets up the collection of the product's logs (CollectsLogs): a rename must not stop its agents.
                var others = names.Where(n => n.Name != product.DisplayName || n.Tenant is not null && n.Tenant != newTenant).ToList();

                if ((current with { Names = others }).CollectsLogs == current.CollectsLogs)
                    names = others;

                // Only a product with logs in use has lines under the old name; any other product leaves it free, so it can
                // be created again once the product is gone.
                if (current.HasLogs && !names.Any(n => n.Name == oldName && n.Tenant == oldTenant))
                {
                    if (_cache.TryClaimLogName(oldName, product.Id, out var holder))
                    {
                        names.Add(new LogNameEntry(oldName, oldTenant, LogNameOrigin.FormerName, DateTime.UtcNow, initiator.Info ?? initiator.Type.ToString()));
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
                names.Add(new LogNameEntry(oldName, oldTenant, LogNameOrigin.FormerTenant, DateTime.UtcNow, initiator.Info ?? initiator.Type.ToString()));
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

        // Under the lock: the conflict of a write over a stored row that cannot be read, or over another revision of the
        // product's log model than the one the caller read; null otherwise.
        private ProductLogsResult<ProductLogsView> RefusedWrite(ProductModel product, ProductLogs current, long? expectedRevision)
        {
            if (_unreadableRows.Contains(ProductRowKey(product.Id)))
                return ProductLogsResult<ProductLogsView>.Conflict(UnreadableMessage(ProductRowKey(product.Id)));

            return expectedRevision is { } expected && expected != current.Revision
                ? ProductLogsResult<ProductLogsView>.Conflict(
                    $"The log model of product '{product.DisplayName}' changed meanwhile (revision {current.Revision}, the request expected {expected}): read it again.")
                : null;
        }

        // Saves a change of what the product's agents read, and tells them.
        private ProductLogsResult<ProductLogsView> SaveSources(ProductModel product, ProductLogs next, InitiatorInfo initiator,
            IReadOnlyList<JournalAppender.Change> changes)
        {
            if (Save(product, next, initiator, changes) is { } failure)
                return ProductLogsResult<ProductLogsView>.Conflict(failure);

            SourcesChanged?.Invoke(product.Id);
            return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));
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

            // Any change may start or stop the collection, an added or removed name too: its hosts are told at once.
            if (next.CollectsLogs != (before?.CollectsLogs ?? false))
                SourcesChanged?.Invoke(product.Id);

            return null;
        }

        private bool TrySave(ProductLogs model, string what)
        {
            if (!TryWrite(() => _database.PutProductLogs(ProductLogsEntityMapper.ToEntity(model)),
                    $"The log model of product {model.ProductId} could not be saved after {what}"))
                return false;

            _products[model.ProductId] = model;
            return true;
        }

        // A change of the database; a failure is logged as the given text, and the caller answers it.
        private static bool TryWrite(Action write, string failure)
        {
            try
            {
                write();
                return true;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, failure);
                return false;
            }
        }

        // Saves a change of what the agents of the type's products read, and tells them.
        private ProductLogsResult<LogProductType> SaveTypeSources(LogProductType next, InitiatorInfo initiator,
            IReadOnlyList<JournalAppender.Change> changes, bool rulesChanged = true)
        {
            var result = SaveType(next, initiator, changes, rulesChanged);

            if (result.Success)
                foreach (var productId in ProductsOfType(next.Name))
                    SourcesChanged?.Invoke(productId);

            return result;
        }

        // Writes a type as its next revision and publishes it; journals the changes.
        private ProductLogsResult<LogProductType> SaveType(LogProductType next, InitiatorInfo initiator,
            IReadOnlyList<JournalAppender.Change> changes, bool rulesChanged = true)
        {
            if (UnreadableType(next.Name) is { } unreadable)
                return unreadable;

            next = next with { Revision = next.Revision + 1 };

            if (!TryWrite(() => _database.PutLogProductType(ProductLogsEntityMapper.ToEntity(next)),
                    $"The product type {next.Name} could not be saved"))
                return ProductLogsResult<LogProductType>.Conflict("The product type could not be saved: the database refused the change.");

            _types[next.Name] = next;
            Journal(TypeEntityId(next.Name), null, $"product type {next.Name}", initiator, changes);

            if (rulesChanged)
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
                var now = DateTime.UtcNow.Ticks;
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
                ProductTypeRevision = TypeOfModel(model)?.Revision,
            };
        }

        private IReadOnlyList<EffectiveLogSource> EffectiveSources(ProductLogs model, LogProductType typeOverride = null, bool moduleContainers = true)
        {
            var result = new List<EffectiveLogSource>();
            var own = model.Sources;

            if (!own.Any(s => s.Id == LogSource.ConventionRootId))
                result.Add(new EffectiveLogSource(new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention }, false, true));

            if (!own.Any(s => s.Id == LogSource.ConventionContainersId))
                result.Add(new EffectiveLogSource(new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention }, false, true));

            result.AddRange(own.Select(s => new EffectiveLogSource(s, false, false)));

            var type = typeOverride ?? TypeOfModel(model);

            // A type source under an id the product's own sources hold is read once, from the product: a write refuses such an
            // id, and a move whose product write failed and whose type could not be put back leaves one (MoveOwnSources).
            if (type is not null)
                result.AddRange(type.Sources.Where(s => !model.DisabledTypeSourceIds.Contains(s.Id) && !own.Any(o => o.Id == s.Id))
                    .Select(s => new EffectiveLogSource(s, true, false)));

            result.AddRange(ModuleSources(model, type, containers: moduleContainers));

            // Last, and past no cap: at most one of a type.
            if (SystemLogSource(type) is { } system)
                result.Add(system);

            return result;
        }

        /// <summary>The source of the type's module that reads the computer's own log; null when it has none.</summary>
        internal static EffectiveLogSource SystemLogSource(LogProductType type) => SystemLogModuleOf(type) is not var (module, kind) ? null :
            new(new LogSource
            {
                Id = LogSource.SystemLogSourceId(module, kind),
                Kind = LogSourceKind.Journal,
                Origin = LogSourceOrigin.Administrator,
                Module = module,
                LogKind = kind,
            }, false, false, SystemLog: true);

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
        /// <paramref name="containers"/>: false for the sources an agent that does not take module containers gets
        /// (<see cref="Host.HostConfiguration.TakesModuleContainers"/>): the enumeration of server 3.46.18, the cap included.
        /// The module containers are the product's effective ones (#2118, server 3.46.20, <see cref="EffectiveModel"/>): its
        /// own entries of a module, else its type's default container.
        public static IEnumerable<EffectiveLogSource> ModuleSources(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null, bool containers = true) =>
            AllModuleSources(model, type, taken, containers).Take(ProductLogsValidator.MaxKinds).ToList();

        /// <summary>
        /// The ids of the module sources past <see cref="ProductLogsValidator.MaxKinds"/>, not generated (#2118, part 4): the
        /// same enumeration as <see cref="ModuleSources"/>, with the same ids taken, so the page names exactly what the host
        /// configuration left out.
        /// </summary>
        /// <paramref name="containers"/>: false for the enumeration of the agents that do not take module containers, as in
        /// <see cref="ModuleSources"/>.
        public static IReadOnlySet<string> ModuleSourcesOverCap(ProductLogs model, LogProductType type, bool containers = true) =>
            AllModuleSources(model, type, containers: containers).Skip(ProductLogsValidator.MaxKinds).Select(s => s.Source.Id).ToHashSet(StringComparer.Ordinal);

        // The ids EffectiveSources lists before the module sources: the conventional sources (or the product's own of their
        // ids), the product's own sources and its type's sources the product did not turn off.
        private static HashSet<string> IdsBeforeModuleSources(ProductLogs model, LogProductType type)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal) { LogSource.ConventionRootId, LogSource.ConventionContainersId };

            ids.UnionWith(model.Sources.Select(s => s.Id));

            if (type is not null)
                ids.UnionWith(type.Sources.Where(s => !model.DisabledTypeSourceIds.Contains(s.Id)).Select(s => s.Id));

            return ids;
        }

        /// <summary>
        /// Why a collector's report that turns <paramref name="current"/> into <paramref name="next"/> is refused, or null
        /// (#2118, part 4): a product's module sources (one per effective row and kind of its module, after an administrator's
        /// folder wins, the kinds the modules declared included, part 5c, in an entered folder too) are at most <see cref="ProductLogsValidator.MaxKinds"/>,
        /// which keeps its host configuration under the agents' limits however many hosts report. A report that does not add
        /// to them is taken. Counted by the enumeration the composition and the page use (<see cref="AllModuleSources"/>):
        /// an id a source of the product or its type already holds is not generated, so it is not counted either.
        /// </summary>
        public static string ModuleSourcesProblem(ProductLogs current, LogProductType currentType, ProductLogs next, LogProductType nextType)
        {
            var after = AllModuleSources(next, nextType).Count();

            return after > ProductLogsValidator.MaxKinds && after > AllModuleSources(current, currentType).Count()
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
            ModuleSourcesProblem(AdministratorRowsOf(current), currentType, AdministratorRowsOf(next), nextType) ??
            ContainerSourcesProblem(current, currentType, next, nextType);

        /// <summary>
        /// Why a write is refused for the product's container sources, or null (#2118, server 3.46.19): every container
        /// source of a host configuration feeds one transform, which takes at most
        /// <see cref="Host.HostConfigurationSchema.MaxComponents"/> inputs, so the product's own container sources, its
        /// type's, the containers convention and one per module's containers are at most that many together. A write that
        /// does not add to them is taken; past it (a write before this check) the composition leaves out the module
        /// container sources past it and shows them as a problem.
        /// </summary>
        public static string ContainerSourcesProblem(ProductLogs current, LogProductType currentType, ProductLogs next, LogProductType nextType)
        {
            var after = ContainerSourceCount(next, nextType);

            return after > Host.HostConfigurationSchema.MaxComponents && after > ContainerSourceCount(current, currentType)
                ? $"the product would read {after} container sources (its own, its type's, the containers convention and one per module's containers together), at most {Host.HostConfigurationSchema.MaxComponents}"
                : null;
        }

        // The container sources that feed the containers' transform of the product's composition: its own and its type's
        // it did not switch off that name containers (one without names is skipped, the containers convention as it
        // comes included), and its module container sources under the cap.
        internal static int ContainerSourceCount(ProductLogs model, LogProductType type)
        {
            static bool Feeds(LogSource s) => s.Kind == LogSourceKind.Containers && s.Enabled && s.IncludeNames is { Count: > 0 };

            var own = model.Sources;
            var count = own.Count(Feeds);

            if (type is not null)
                count += type.Sources.Count(s => Feeds(s) && !model.DisabledTypeSourceIds.Contains(s.Id) && !own.Any(o => o.Id == s.Id));

            return count + ModuleSources(model, type).Count(s => s.ModuleContainer is not null);
        }

        private static ProductLogs AdministratorRowsOf(ProductLogs model) =>
            model with { ModuleFolders = model.ModuleFolders.Where(row => !row.IsReported).ToList() };

        private LogProductType TypeOfModel(ProductLogs model) =>
            model.ProductType is not null && _types.TryGetValue(model.ProductType, out var type) ? type : null;

        // Every module source the product has, in the table's order: those generated (the first MaxKinds) and those cut. An
        // id taken (by default, one a source of the product or its type holds) is left out.
        private static IEnumerable<EffectiveLogSource> AllModuleSources(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null,
            bool containers = true)
        {
            if (!ReadsModules(model, type))
                yield break;

            model = WithTemplateFolders(model, type);
            taken ??= IdsBeforeModuleSources(model, type);

            // The module containers (#2118, server 3.46.19) are an administrator's entries: their sources come after the
            // administrator's rows of the table and before the rows collectors reported, so under the cap they are cut only
            // after those. A product without module containers enumerates exactly as before.
            var containersListed = !containers;

            foreach (var row in RowsRead(model))
            {
                // The declared kinds a module reads in an entered folder come where its reported rows are, so under the cap
                // they are cut before anything an administrator entered.
                if (!containersListed && row.IsReported)
                {
                    containersListed = true;

                    foreach (var source in ModuleContainerSources(model, type, taken))
                        yield return source;
                }

                // Where the row's kinds are read: in its folder, or in the one an administrator entered for the module.
                var place = EnteredFolderOf(model, row) ?? row;

                foreach (var kind in KindsReadFor(model, type, row))
                {
                    // A declared kind has the id a type's kind of its name would have: none collides, since the type's
                    // kind wins by name, and the hosts keep their read positions when the type takes a kind over. The id
                    // is the same in an entered folder and in the reported one.
                    var id = LogSource.ModuleSourceId(row.Module, kind.Name, kind.Host);

                    if (taken.Contains(id))
                        continue;

                    yield return new EffectiveLogSource(new LogSource
                    {
                        Id = id,
                        Kind = LogSourceKind.Folder,
                        Origin = place.Origin,
                        Module = row.Module,
                        LogKind = kind.Name,
                        Path = place.Folder,
                        Include = [kind.Mask],
                    }, false, false, new ModuleFolderSource(row.Module, kind.Name, kind.Parsing, kind.Host, kind.Declared));
                }
            }

            if (!containersListed)
                foreach (var source in ModuleContainerSources(model, type, taken))
                    yield return source;
        }

        /// <summary>
        /// The sources that read the product's module containers (#2118, server 3.46.19): one <c>docker_logs</c> source per
        /// module of the type (in the type's order) that has a container category (<see cref="ContainerCategoryOf"/>) and
        /// for which the product lists containers, holding every name the product lists for the module: as Vector's
        /// <c>includeContainers</c> (which matches by prefix) all of them, and in <see cref="ModuleContainerSource"/> which
        /// are exact names and which prefixes, for the stamp's filter. Its lines are stamped with the module and the
        /// category's name and parsed by the category's parsing. Id <see cref="LogSource.ModuleContainerSourceId"/>,
        /// origin administrator, not <c>fromProductType</c>. A module listed on the product without a container category in
        /// the type, and a category without listed containers, give none (their states say so). An id
        /// <paramref name="taken"/> holds is not generated.
        /// </summary>
        public static IEnumerable<EffectiveLogSource> ModuleContainerSources(ProductLogs model, LogProductType type, IReadOnlySet<string> taken = null)
        {
            // The effective entries (#2118, server 3.46.20): the product's own of a module, else its type's default container.
            model = EffectiveModel(model, type);

            if (!ReadsModules(model, type) || type is null || model.ModuleContainers.Count == 0)
                yield break;

            taken ??= IdsBeforeModuleSources(model, type);

            foreach (var module in type.Modules)
            {
                if (ContainerCategoryOf(type, module.Name) is not { } kind)
                    continue;

                var entries = model.ModuleContainers.Where(c => c.Module == module.Name).ToList();

                if (entries.Count == 0)
                    continue;

                var id = LogSource.ModuleContainerSourceId(module.Name, kind.Name);

                if (taken.Contains(id))
                    continue;

                List<string> Names(bool prefix) => [.. entries.Where(e => e.Prefix == prefix).Select(e => e.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

                var exact = Names(false);
                var prefixes = Names(true);
                var parsing = kind.Parsing is null ? null : type.Parsings.FirstOrDefault(p => p.Name == kind.Parsing);

                // Each name once: a name listed both ways is a prefix (it covers the exact one), since the first time the
                // product listed it that way.
                List<ListedModuleContainer> listed = [.. entries
                    .GroupBy(e => e.Name, StringComparer.Ordinal)
                    .Select(g =>
                    {
                        var prefix = g.Any(e => e.Prefix);

                        return new ListedModuleContainer(g.Key, prefix, g.Where(e => e.Prefix == prefix).Min(e => e.EnteredAt));
                    })
                    .OrderBy(c => c.Name, StringComparer.Ordinal)];

                yield return new EffectiveLogSource(new LogSource
                {
                    Id = id,
                    Kind = LogSourceKind.Containers,
                    Origin = LogSourceOrigin.Administrator,
                    Module = module.Name,
                    LogKind = kind.Name,
                    IncludeNames = [.. exact.Concat(prefixes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                }, false, false, null, new ModuleContainerSource(module.Name, kind.Name, parsing, exact, prefixes, listed));
            }
        }

        /// <summary>
        /// The product's effective module containers (#2118, server 3.46.20): what its hosts read, per module its own entries if
        /// it lists any, else its type's default container of the module (<see cref="LogModuleContainer.FromType"/>, its
        /// <see cref="LogModuleContainer.EnteredAt"/> the time the product has used it since, <see cref="UsingDefaultSince"/>).
        /// An entry of the product replaces the default; it is not added to it. Without a default that applies, the model
        /// itself is answered, so what a product reads without type defaults is composed exactly as before.
        /// </summary>
        /// <summary>
        /// The product's model with the folders its template's Folder modules read (#2118, owner decision 2026-12-18): every
        /// module reports its folder through its collector, and a template's module names a folder inside it
        /// (<see cref="LogTypeModule.Folder"/>, relative; none is the reported folder itself). Each row a collector reported
        /// for such a module is read in <see cref="ModuleFolderIn"/> of its folder and the template's, through the template's
        /// file sources only: the kinds the module declared name files of the reported folder, so they are not read there. A
        /// module that has reported no folder is read nowhere. A product's own administrator's row of the module (stored
        /// before templates) still wins, as before. The rows are marked <see cref="LogModuleFolder.FromType"/>. Never stored.
        /// </summary>
        public static ProductLogs WithTemplateFolders(ProductLogs model, LogProductType type)
        {
            if (model is null || type is null || model.ProductType != type.Name || model.ModuleFolders.Any(r => r.FromType))
                return model;

            string SubFolderOf(LogModuleFolder row) =>
                row.IsReported && !string.IsNullOrEmpty(type.Modules.FirstOrDefault(m => m.Name == row.Module)?.Folder) &&
                !model.ModuleFolders.Any(r => r.Module == row.Module && !r.IsReported)
                    ? type.Modules.First(m => m.Name == row.Module).Folder
                    : null;

            if (!model.ModuleFolders.Any(r => SubFolderOf(r) is not null))
                return model;

            return model with
            {
                ModuleFolders = [.. model.ModuleFolders.Select(r => SubFolderOf(r) is { } sub
                    ? r with { Folder = ModuleFolderIn(r.Folder, sub), DeclaredKinds = [], FromType = true }
                    : r)],
            };
        }

        /// <summary>
        /// The folder a template's module reads on a host (#2118, owner decision 2026-12-18): <paramref name="sub"/> (parts
        /// joined by '/') inside the folder the module reported, with that folder's separator; the reported folder itself when
        /// <paramref name="sub"/> is empty.
        /// </summary>
        public static string ModuleFolderIn(string reported, string sub)
        {
            if (string.IsNullOrEmpty(sub) || string.IsNullOrEmpty(reported))
                return reported;

            var windows = Host.WindowsPaths.LooksLikeWindows(reported);
            var separator = windows ? '\\' : '/';
            var root = reported.TrimEnd('/', '\\');

            return root + separator + (windows ? sub.Replace('/', '\\') : sub);
        }

        public static ProductLogs EffectiveModel(ProductLogs model, LogProductType type)
        {
            if (model is null || type is null || model.ProductType != type.Name || !type.Modules.Any(m => m.DefaultContainer is not null))
                return model;

            var defaults = type.Modules
                .Where(m => m.DefaultContainer is not null && !model.ModuleContainers.Any(c => c.Module == m.Name))
                .Select(m => new LogModuleContainer
                {
                    Module = m.Name,
                    Name = m.DefaultContainer.Name,
                    Prefix = m.DefaultContainer.Prefix,
                    EnteredAt = UsingDefaultSince(model, type, m.Name),
                    FromType = true,
                })
                .ToList();

            return defaults.Count == 0 ? model : model with { ModuleContainers = [.. model.ModuleContainers, .. defaults] };
        }

        /// <summary>
        /// Since when the product has read its type's default container of <paramref name="module"/> (#2118, server 3.46.20):
        /// the later of the time the type gave the default its name (<see cref="LogDefaultContainer.EnteredAt"/>) and the time
        /// the product started to use the module's default (it got the type, or removed its own entries of the module,
        /// <see cref="ProductLogs.DefaultContainersSince"/>). So it counts from when the product started using that value: a
        /// renamed default counts from the rename on every product, and a product that resets to the default counts from the
        /// reset. Which of two products naming one container reads it is decided by this time, as by a product entry's
        /// <see cref="LogModuleContainer.EnteredAt"/> (the Linux agent of a later step).
        /// </summary>
        public static DateTime UsingDefaultSince(ProductLogs model, LogProductType type, string module)
        {
            var entered = type?.Modules.FirstOrDefault(m => m.Name == module)?.DefaultContainer?.EnteredAt ?? DateTime.MinValue;
            var since = model?.DefaultContainersSince.FirstOrDefault(s => s.Module == module)?.Since ?? DateTime.MinValue;

            return since > entered ? since : entered;
        }

        /// <summary>
        /// The pairs of the product's own module container and its type's default container of another module that name a
        /// container in common (#2118, server 3.46.20; the rule of one container, one module, on the effective entries). The
        /// defaults among themselves are checked on the type's tree (<see cref="ProductLogsValidator.CheckTypeModules"/>).
        /// </summary>
        public static IReadOnlyList<(LogModuleContainer Own, LogModuleContainer Default)> DefaultContainerCollisions(ProductLogs model, LogProductType type)
        {
            var effective = EffectiveModel(model, type)?.ModuleContainers ?? [];
            var defaults = effective.Where(c => c.FromType).ToList();

            return [.. from own in effective where !own.FromType from d in defaults where own.Overlaps(d) select (own, d)];
        }

        /// <summary>The module of a type that reads the computer's own log, and its category; null when none does.</summary>
        public static (string Module, string Kind)? SystemLogModuleOf(LogProductType type) =>
            type?.Modules.FirstOrDefault(m => m.Kinds.Any(k => k.ReadsSystemLog)) is { } module ? (module.Name, module.Kinds.First(k => k.ReadsSystemLog).Name) : null;

        /// <summary>The container category of <paramref name="module"/> in <paramref name="type"/>'s tree (#2118): at most one; null when none.</summary>
        public static LogTypeKind ContainerCategoryOf(LogProductType type, string module) =>
            type?.Modules.FirstOrDefault(m => m.Name == module)?.Kinds.FirstOrDefault(k => k.ReadsContainer);

        // The rows of the module table that are read. An administrator's row of a module moves the place (owner decision
        // 2026-12-16): the folders its collectors reported are not read, and the kinds they declared are read in the entered
        // one (EnteredFolderOf); a module that reports per host is read through those rows only (part 4).
        private static IEnumerable<LogModuleFolder> RowsRead(ProductLogs model) =>
            model.ModuleFolders.Where(row => !IsSetAsideForHosts(model, row));

        // A refused row (ConventionalFolder) is read by nobody, so its declared kinds do not move to an entered folder either:
        // as it sets nothing aside, they would be read beside those of the module's row for every host.
        private static bool DeclaresNothingThere(ProductLogs model, LogModuleFolder row) => IsOverridden(model, row) && Host.ConventionalFolder.IsRefused(row);

        /// <summary>
        /// The hosts that alone read the folder of <paramref name="row"/>, in the table's order, or null when every host does
        /// (#2118). A collector's row: the host it was reported from. An administrator's row entered for a module that
        /// reported from named hosts (<see cref="LogModuleFolder.OfReportingHosts"/>, server 3.46.21): every host with a
        /// reported row of the module, one that reported later and one whose report is refused (its folder, not this one)
        /// included; once none of them has a report that is not refused, every host, as any other administrator's row.
        /// </summary>
        public static IReadOnlyList<string> HostsReading(ProductLogs model, LogModuleFolder row)
        {
            if (row.IsReported)
                return row.Host is null ? null : [row.Host];

            return row.OfReportingHosts && ReportsPerHost(model, row.Module)
                ? [.. model.ModuleFolders.Where(r => r.IsReported && r.Module == row.Module && r.Host is not null).Select(r => r.Host)]
                : null;
        }

        // Whether a named host's report of the module is read: a refused one (ConventionalFolder) is read by nobody.
        private static bool ReportsPerHost(ProductLogs model, string module) =>
            model.ModuleFolders.Any(r => r.IsReported && r.Host is not null && r.Module == module && !Host.ConventionalFolder.IsRefused(r));

        /// <summary>
        /// The collectors' rows whose declared kinds are read in the folder an administrator entered for their module (#2118,
        /// owner decision 2026-12-16: Change moves only the place): each host reads the kinds declared from it, a row for
        /// every host on every host unless it is set aside (<see cref="IsSetAsideForHosts"/>).
        /// </summary>
        private static IEnumerable<LogModuleFolder> DeclaringRows(ProductLogs model, LogModuleFolder entered) =>
            RowsRead(model).Where(row => row.IsReported && row.Module == entered.Module && !DeclaresNothingThere(model, row));

        // Whether the product's module table is read with this type: with its type, or with none when the product has none
        // (part 5c: its modules' declared kinds are read). A product whose type cannot be read reads nothing of it.
        private static bool ReadsModules(ProductLogs model, LogProductType type) =>
            model is not null && (type is not null || model.ProductType is null);

        /// <summary>
        /// The kinds <paramref name="row"/>'s folder is read through (#2118): the kinds of its module in
        /// <paramref name="type"/>'s tree, then the kinds its module declared (part 5c) that the tree has no kind of that name
        /// for in the module (names compared ordinally): a type's kind of the same module and kind name wins over the declared
        /// one (the implicit override). A declared kind the type switched off (part 5e) is not read either. A reported row
        /// has the kinds declared with it; an administrator's row those of every collector's row of the module
        /// that would be read without it, each for the host it was declared from (<see cref="ModuleRowKind.Host"/>). Where
        /// named hosts alone read the folder (<see cref="HostsReading"/>), the type's kinds are there once per host.
        /// Whether a reported row is read at all (an administrator's row of its module, the set-aside rule) is not decided here.
        /// </summary>
        public static IReadOnlyList<ModuleRowKind> KindsOfRow(ProductLogs model, LogProductType type, LogModuleFolder row)
        {
            if (row is null || !ReadsModules(model, type))
                return [];

            var kinds = (HostsReading(model, row) ?? [null]).SelectMany(host => TypeKindsRead(type, row.Module, host)).ToList();

            foreach (var declaring in row.IsReported ? [row] : DeclaringRows(model, row))
                kinds.AddRange(DeclaredKindsRead(type, declaring));

            return row.IsReported ? kinds : [.. kinds.Where(kind => !IsReadUnderShortName(model, type, row, kind))];
        }

        // The kinds whose sources stand at the row's place in the enumeration (AllModuleSources). The sources one host reads
        // in an entered folder stand where its reported row does, as they do without the entered one: so Change and Reset of
        // a folder keep the sources, their order and what the cap cuts.
        private static IEnumerable<ModuleRowKind> KindsReadFor(ProductLogs model, LogProductType type, LogModuleFolder row)
        {
            if (!row.IsReported)
                return HostsReading(model, row) is null ? TypeKindsRead(type, row.Module, null) : [];

            return EnteredFolderOf(model, row) is { } entered
                ? KindsReadIn(model, type, entered, row).Where(kind => !IsReadUnderShortName(model, type, entered, kind))
                : KindsOfRow(model, type, row);
        }

        // The kinds the host of a reported row reads in the folder entered for its module: the type's where named hosts alone
        // read it, and those declared with the row.
        private static IEnumerable<ModuleRowKind> KindsReadIn(ProductLogs model, LogProductType type, LogModuleFolder entered, LogModuleFolder row)
        {
            var ofType = row.Host is not null && HostsReading(model, entered) is not null ? TypeKindsRead(type, row.Module, row.Host) : [];

            return DeclaresNothingThere(model, row) ? ofType : ofType.Concat(DeclaredKindsRead(type, row));
        }

        // One computer may report a module under two names, "web" and "web.example" (applications read its name in different
        // ways), and its agent takes the sources of both. In an entered folder both would read the same files, so a kind the
        // short name's row reads too, with the same mask and parsing, is read for the short name only.
        private static bool IsReadUnderShortName(ProductLogs model, LogProductType type, LogModuleFolder entered, ModuleRowKind kind)
        {
            if (kind.Host?.Split('.', 2) is not [{ Length: > 0 } name, _])
                return false;

            return model.ModuleFolders
                .Where(r => r.IsReported && r.Module == entered.Module && name.Equals(r.Host, StringComparison.OrdinalIgnoreCase))
                .Any(r => KindsReadIn(model, type, entered, r).Contains(kind with { Host = r.Host }));
        }

        // The ids of the sources left out for it: still the product's, so the agents keep their read positions and go on there
        // when the short name's report is removed.
        private static IEnumerable<string> SourceIdsReadUnderShortName(ProductLogs model, LogProductType type) =>
            !ReadsModules(model, type) ? [] :
                from row in model.ModuleFolders
                let entered = EnteredFolderOf(model, row)
                where entered is not null
                from kind in KindsReadIn(model, type, entered, row)
                where IsReadUnderShortName(model, type, entered, kind)
                select LogSource.ModuleSourceId(row.Module, kind.Name, kind.Host);

        // The type's kinds of a module that read its folder, for the host (null: every host). A container category reads the
        // module's containers, never its folder (#2118, server 3.46.18).
        private static IEnumerable<ModuleRowKind> TypeKindsRead(LogProductType type, string module, string host) =>
            (type?.Modules.FirstOrDefault(m => m.Name == module)?.Kinds ?? [])
                .Where(k => k.ReadsFiles)
                .Select(k => new ModuleRowKind(k.Name, k.Mask, k.Parsing is null ? null : type.Parsings.FirstOrDefault(p => p.Name == k.Parsing), false, host));

        // The kinds declared with a collector's row that are read: not overridden by the type's, nor switched off on it.
        private static IEnumerable<ModuleRowKind> DeclaredKindsRead(LogProductType type, LogModuleFolder row) =>
            (row.DeclaredKinds ?? [])
                .Where(k => !IsDeclaredKindOverridden(type, row.Module, k.Name) && !IsDeclaredKindSwitchedOff(type, row.Module, k.Name))
                .Select(k => new ModuleRowKind(k.Name, k.Mask, DeclaredParsing(k), true, row.Host));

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
            foreach (var row in RowsRead(model).Where(r => r.IsReported && !DeclaresNothingThere(model, r)))
                foreach (var declared in row.DeclaredKinds ?? [])
                    if (IsDeclaredKindSwitchedOff(type, row.Module, declared.Name))
                        yield return LogSource.ModuleSourceId(row.Module, declared.Name, row.Host);
        }

        /// <summary>
        /// Whether a kind a module declared is overridden by the type (#2118, part 5c): the type's tree has a file category of
        /// the same name in the same module, which is read instead (its mask and parsing; the declared ones are not read). A
        /// container category reads no folder, so it overrides no declared kind.
        /// </summary>
        public static bool IsDeclaredKindOverridden(LogProductType type, string module, string kind) =>
            type?.Modules.FirstOrDefault(m => m.Name == module)?.Kinds.Any(k => k.Name == kind && k.ReadsFiles) == true;

        // A declared kind's start pattern and VRL as the parsing of its source; null when it has neither.
        private static LogParsing DeclaredParsing(LogDeclaredKind kind) =>
            kind.StartPattern is null && string.IsNullOrEmpty(kind.Vrl)
                ? null
                : new LogParsing { Name = $"declared for {kind.Name}", StartPattern = kind.StartPattern, Vrl = kind.Vrl };

        /// <summary>
        /// Whether the folder of a collector's row is not read because an administrator entered one for its module (#2118,
        /// part 4). The row's kinds are read in the entered folder (<see cref="HostsReading"/>).
        /// </summary>
        public static bool IsOverridden(ProductLogs model, LogModuleFolder row) => EnteredFolderOf(model, row) is not null;

        // The administrator's row of a collector's row's module; null when there is none, and for an administrator's row.
        private static LogModuleFolder EnteredFolderOf(ProductLogs model, LogModuleFolder row) =>
            row.IsReported ? model.ModuleFolders.FirstOrDefault(other => !other.IsReported && other.Module == row.Module) : null;

        /// <summary>
        /// Whether a collector's row for every host is set aside (#2118, part 4): the module also reports from named hosts,
        /// so a host would read the same folder twice and store every line twice. The rows of the named hosts are read; a
        /// host without one reads nothing of the module until it reports with its computer name. A refused row of a host
        /// (<see cref="Host.ConventionalFolder"/>) is read by nobody, so it sets nothing aside.
        /// </summary>
        public static bool IsSetAsideForHosts(ProductLogs model, LogModuleFolder row) =>
            row.IsReported && row.Host is null && ReportsPerHost(model, row.Module);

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

        private static void CheckDescription(string description, ProductLogsValidator.Errors errors)
        {
            if (description is not null && (description.Length > 1000 || description.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')))
                errors.Add("description", "At most 1000 characters, no control characters.");
        }

        private static LogTypeRules WithRuleIds(LogTypeRules rules) => rules with
        {
            ParsingRules = WithIds(rules.ParsingRules ?? [], "rule", r => r.Id, (r, id) => r with { Id = id }),
            MaskingRules = WithIds(rules.MaskingRules ?? []),
            ClassRoutes = rules.ClassRoutes ?? [],
        };

        private static IReadOnlyList<LogMaskingRule> WithIds(IReadOnlyList<LogMaskingRule> rules) =>
            WithIds(rules, "mask", r => r.Id, (r, id) => r with { Id = id });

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
                var was = old.TryGetValue(source.Id, out var previous) ? JsonSerializer.Serialize(previous) : "";
                var text = JsonSerializer.Serialize(source);

                if (was != text)
                    changes.Add(new($"Log source {source.Id}", was, text));
            }

            foreach (var source in before.Where(s => !@new.ContainsKey(s.Id)))
                changes.Add(new($"Log source {source.Id}", JsonSerializer.Serialize(source), ""));

            if (!disabledBefore.SequenceEqual(disabledAfter))
                changes.Add(new("Type sources switched off", string.Join(", ", disabledBefore), string.Join(", ", disabledAfter)));

            return changes;
        }
    }
}
