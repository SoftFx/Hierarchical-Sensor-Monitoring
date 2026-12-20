using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.TableOfChanges;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// A file source of a template's module as the page edits it (#2118, mockup v4): its name (stored with each line as
    /// <c>kind</c>), the mask of its files in the module's folder and its own parsing. <see cref="OldName"/>: the name it had,
    /// null for a new one. A Docker module has one source, without a name or a mask.
    /// </summary>
    public sealed record LogTemplateSource(string OldName, string Name, string Mask, string StartPattern, string Vrl);


    /// <summary>
    /// A module of a template as the page edits it (#2118, mockup v4): Docker with the exact name of its container, or Folder
    /// with its folder (<see cref="Place"/>: inside the one the module reports, empty for that folder itself), and its sources;
    /// or <see cref="SystemLog"/>, the computer's own log, which has neither a place nor sources.
    /// </summary>
    public sealed record LogTemplateModule(string Name, bool Docker, string Place, IReadOnlyList<LogTemplateSource> Sources, bool SystemLog = false);


    /// <summary>
    /// Templates (#2118, mockup v4, owner 2026-12-17): a product type is a template, every product has one. Stored as the
    /// type's tree: a Docker module is a module with one container category and its default container, read exactly; a Folder
    /// module has its folder (inside the one the module reports, ProductLogsService.WithTemplateFolders) and one file category
    /// per source. Each Docker module and each file source has a parsing of its
    /// own; parsings no category uses any more are dropped with the write.
    /// </summary>
    public sealed partial class ProductLogsService
    {
        /// <summary>The kind of a Docker module's lines: the container category's name when the page adds one.</summary>
        public const string DockerKindName = "app";

        /// <summary>The kind of the lines of the computer's own log.</summary>
        public const string SystemLogKindName = "system";


        /// <summary>
        /// The template a product gets when it has none: "&lt;product&gt; template", or "&lt;product&gt; N template" for a
        /// <paramref name="number"/> above 1. Characters a template's name may not have are replaced by '-', and the product's
        /// name is cut so the whole fits the length of a template's name.
        /// </summary>
        public static string OwnTemplateName(string productName, int number = 1)
        {
            var own = ProductLogsValidator.SafeTemplateText(productName);
            var tail = (number > 1 ? $" {number}" : string.Empty) + ProductLogsValidator.TemplateSuffix;
            var max = ProductLogsValidator.MaxTemplateNameLength - tail.Length;

            if (own.Length > max)
                own = own[..(char.IsHighSurrogate(own[max - 1]) ? max - 1 : max)].TrimEnd();

            return (own.Length == 0 ? "Product" : own) + tail;
        }

        /// <summary>
        /// The product's own template, created on first need (#2118, mockup v4): a product without a type gets a new empty
        /// template named after it ("&lt;product&gt; 2 template" when that name is taken) and uses it. A product with a type keeps it.
        /// </summary>
        public ProductLogsResult<ProductLogsView> TakeOwnTemplate(Guid productId, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<ProductLogsView>.NotFound();

                if (ModelOf(product).ProductType is not null)
                    return ProductLogsResult<ProductLogsView>.Ok(ViewOf(product));

                var name = FreeOwnTemplateName(product.DisplayName);
                var created = CreateTemplate(name, null, initiator);

                if (!created.Success)
                    return Fail<ProductLogsView, LogProductType>(created);

                var taken = SetProductType(productId, name, initiator);

                // A product that cannot take it leaves no template behind.
                if (!taken.Success)
                    DeleteType(name, initiator);

                return taken;
            }
        }

        /// <summary>The name <see cref="TakeOwnTemplate"/> would give the product's template now: its own, or with a number when that is taken.</summary>
        public string FreeOwnTemplateName(string productName)
        {
            var name = OwnTemplateName(productName);

            lock (_lock)
                for (var i = 2; _types.ContainsKey(name) || _unreadableRows.Contains(TypeRowKey(name)); i++)
                    name = OwnTemplateName(productName, i);

            return name;
        }

        /// <summary>A new template: empty, or a copy of <paramref name="copyOf"/>'s modules, parsings and rules. Used by no product.</summary>
        public ProductLogsResult<LogProductType> CreateTemplate(string name, string copyOf, InitiatorInfo initiator)
        {
            if (ProductLogsValidator.CheckTemplateName(name) is { } problem)
                return ProductLogsResult<LogProductType>.Invalid("name", problem);

            lock (_lock)
            {
                if (UnreadableType(name) is { } unreadable)
                    return unreadable;

                if (_types.ContainsKey(name))
                    return ProductLogsResult<LogProductType>.Invalid("name", $"The template '{name}' exists already.");

                var template = new LogProductType { Name = name };

                if (copyOf is not null)
                {
                    if (RefusedType(copyOf, null, out var source) is { } refused)
                        return refused;

                    template = source with { Name = name, Revision = 0 };
                }

                return SaveType(template, initiator, [new("Product type", "", copyOf is null ? name : $"{name} (a copy of {copyOf})")]);
            }
        }

        /// <summary>The modules of a template as the page shows them.</summary>
        public static IReadOnlyList<LogTemplateModule> TemplateModules(LogProductType type) =>
            [.. (type?.Modules ?? []).Select(m =>
            {
                LogParsing ParsingOf(LogTypeKind kind) => kind.Parsing is null ? null : type.Parsings.FirstOrDefault(p => p.Name == kind.Parsing);
                LogTemplateSource SourceOf(LogTypeKind kind) => new(kind.Name, kind.Name, kind.Mask, ParsingOf(kind)?.StartPattern, ParsingOf(kind)?.Vrl);

                if (m.Kinds.Any(k => k.ReadsSystemLog))
                    return new LogTemplateModule(m.Name, false, null, [], true);

                return m.Kinds.FirstOrDefault(k => k.ReadsContainer) is { } container
                    ? new LogTemplateModule(m.Name, true, m.DefaultContainer?.Name, [SourceOf(container)])
                    : new LogTemplateModule(m.Name, false, m.Folder, [.. m.Kinds.Select(SourceOf)]);
            })];

        /// <summary>
        /// Writes one module of a template (#2118, mockup v4): replaces the module named <paramref name="oldName"/>, or adds
        /// one (null). A Docker module reads exactly the container it names; a Folder module reads its sources' files in its
        /// folder. Each source gets a parsing of its own when its pattern or VRL changed, so no other source changes with it.
        /// </summary>
        public ProductLogsResult<LogProductType> SaveTemplateModule(string template, string oldName, LogTemplateModule module, long? expectedRevision,
            InitiatorInfo initiator)
        {
            if (RefusedModule(module) is { } bad)
                return bad;

            lock (_lock)
            {
                if (RefusedType(template, expectedRevision, out var current) is { } refused)
                    return refused;

                var composed = WithModule(current, oldName, module);

                return composed.Success
                    ? SetTypeModules(template, composed.Value.Modules, composed.Value.Parsings, expectedRevision, initiator, current.SwitchedOffKinds)
                    : composed;
            }
        }

        /// <summary>
        /// Adds a module to the product's own template (#2118, mockup v4), making the template first when the product has none
        /// (<see cref="TakeOwnTemplate"/>). The module is checked before the template is made, so a write refused for its
        /// fields makes nothing. A product that has a template meanwhile gets the module in it.
        /// </summary>
        public ProductLogsResult<LogProductType> SaveOwnTemplateModule(Guid productId, LogTemplateModule module, InitiatorInfo initiator)
        {
            if (RefusedModule(module) is { } bad)
                return bad;

            lock (_lock)
            {
                if (!TryGetRoot(productId, out var product))
                    return ProductLogsResult<LogProductType>.NotFound();

                if (ModelOf(product).ProductType is { } existing)
                    return SaveTemplateModule(existing, null, module, null, initiator);

                var name = FreeOwnTemplateName(product.DisplayName);
                var composed = WithModule(new LogProductType { Name = name }, null, module);

                if (!composed.Success)
                    return composed;

                var errors = new ProductLogsValidator.Errors();
                ProductLogsValidator.CheckTypeModules(composed.Value.Modules, composed.Value.Parsings, errors);

                if (errors.Any)
                    return ProductLogsResult<LogProductType>.Invalid(errors.ToDictionary());

                var before = ModelOf(product);
                var taken = TakeOwnTemplate(productId, initiator);

                if (!taken.Success)
                    return Fail<LogProductType, ProductLogsView>(taken);

                var saved = SaveTemplateModule(name, null, module, null, initiator);

                // Refused against the product (a container it lists itself, the cap of its sources): the product goes back to
                // no template and the template made for it is removed, so a refused first write leaves nothing.
                if (!saved.Success && TryGetRoot(productId, out product))
                {
                    SaveSources(product, before, initiator, [new("Product type", name, "")]);
                    DeleteType(name, initiator);
                }

                return saved;
            }
        }

        private static ProductLogsResult<LogProductType> RefusedModule(LogTemplateModule module)
        {
            if (module is null)
                return ProductLogsResult<LogProductType>.Invalid("module", "A module is required.");

            if (module.Docker && string.IsNullOrWhiteSpace(module.Place))
                return ProductLogsResult<LogProductType>.Invalid("place", "Enter the container's name.");

            if (module.Docker && module.Place.IndexOfAny(['*', '?']) >= 0)
                return ProductLogsResult<LogProductType>.Invalid("place", "One container per module: add a module for each container.");

            return null;
        }

        // The template's tree with the module written (Modules and Parsings of the answer); not stored, not checked.
        private static ProductLogsResult<LogProductType> WithModule(LogProductType current, string oldName, LogTemplateModule module)
        {
            var template = current.Name;
            var index = oldName is null ? -1 : IndexOfModule(current.Modules, oldName);

            if (oldName is not null && index < 0)
                return ProductLogsResult<LogProductType>.Conflict($"The template '{template}' has no module '{oldName}' any more: reload the page.");

            var old = index < 0 ? null : current.Modules[index];

            // The card shows a module's container or its files, not both: a module stored with both (through the API) would
            // lose its file kinds and their parsings with the write.
            if (old is not null && old.Kinds.Any(k => k.ReadsContainer) && old.Kinds.Any(k => !k.ReadsContainer))
                return ProductLogsResult<LogProductType>.Invalid("kinds",
                    $"The module '{oldName}' reads a container and files ({string.Join(", ", old.Kinds.Where(k => !k.ReadsContainer).Select(k => k.Name))}); " +
                    "this page edits one or the other, so nothing was changed. Change it through the API (set_log_product_type_modules).");

            var others = current.Modules.Where((_, i) => i != index).ToList();
            var parsings = current.Parsings.ToList();
            var taken = others.SelectMany(m => m.Kinds).Select(k => k.Parsing).Where(p => p is not null).ToHashSet(StringComparer.Ordinal);

            string ParsingFor(string kind, LogTemplateSource source)
            {
                var start = string.IsNullOrEmpty(source.StartPattern) ? null : source.StartPattern;
                var vrl = string.IsNullOrWhiteSpace(source.Vrl) ? null : source.Vrl.Replace("\r\n", "\n");

                if (start is null && vrl is null)
                    return null;

                var had = old?.Kinds.FirstOrDefault(k => k.Name == source.OldName)?.Parsing;

                if (had is not null && parsings.FirstOrDefault(p => p.Name == had) is { } same && same.StartPattern == start && same.Vrl == vrl)
                {
                    taken.Add(had);
                    return had;
                }

                var name = Cut($"{module.Name}/{kind}");

                // The number is kept when the name is cut, so each try is another name.
                for (var i = 2; taken.Contains(name); i++)
                    name = Cut($"{module.Name}/{kind}", $" {i}");

                taken.Add(name);
                parsings.RemoveAll(p => p.Name == name);
                parsings.Add(new LogParsing { Name = name, StartPattern = start, Vrl = vrl });

                return name;
            }

            var sources = module.Sources ?? [];
            LogTypeModule written;

            if (module.SystemLog)
            {
                written = new LogTypeModule { Name = module.Name, Kinds = [new LogTypeKind { Name = SystemLogKindName, ReadsFrom = LogKindReadsFrom.SystemLog }] };
            }
            else if (module.Docker)
            {
                var kind = old?.Kinds.FirstOrDefault(k => k.ReadsContainer)?.Name ?? DockerKindName;
                var source = sources.FirstOrDefault() ?? new LogTemplateSource(kind, kind, null, null, null);

                written = new LogTypeModule
                {
                    Name = module.Name,
                    Kinds = [new LogTypeKind { Name = kind, ReadsFrom = LogKindReadsFrom.Container, Parsing = ParsingFor(kind, source with { OldName = kind }) }],
                    DefaultContainer = new LogDefaultContainer { Name = string.IsNullOrEmpty(module.Place) ? null : module.Place, Prefix = false },
                };
            }
            else
            {
                written = new LogTypeModule
                {
                    Name = module.Name,
                    Kinds = [.. sources.Select(s => new LogTypeKind { Name = s?.Name, Mask = s?.Mask, Parsing = s is null ? null : ParsingFor(s.Name, s) })],
                    Folder = SubFolder(module.Place),
                };
            }

            List<LogTypeModule> modules = index < 0 ? [.. others, written] : [.. others.Take(index), written, .. others.Skip(index)];

            return ProductLogsResult<LogProductType>.Ok(current with { Modules = modules, Parsings = Used(modules, parsings) });
        }

        /// <summary>Removes a module from a template (#2118, mockup v4), and the parsings only it used.</summary>
        public ProductLogsResult<LogProductType> RemoveTemplateModule(string template, string module, long? expectedRevision, InitiatorInfo initiator)
        {
            lock (_lock)
            {
                if (RefusedType(template, expectedRevision, out var current) is { } refused)
                    return refused;

                if (IndexOfModule(current.Modules, module) < 0)
                    return ProductLogsResult<LogProductType>.Ok(current);

                var modules = current.Modules.Where(m => m.Name != module).ToList();

                return SetTypeModules(template, modules, Used(modules, current.Parsings), expectedRevision, initiator, current.SwitchedOffKinds);
            }
        }


        // A Folder module's folder as written: '/' between its parts, without a leading "./" or a trailing '/'; empty for the
        // reported folder itself (null would keep the stored one, SetTypeModules). What is left is checked with the tree
        // (ProductLogsValidator.CheckSubFolder).
        private static string SubFolder(string place)
        {
            var folder = (place ?? string.Empty).Trim();

            while (folder.StartsWith("./", StringComparison.Ordinal))
                folder = folder[2..];

            folder = folder.TrimEnd('/');

            return folder == "." ? string.Empty : folder;
        }

        private static IReadOnlyList<LogParsing> Used(IReadOnlyList<LogTypeModule> modules, IReadOnlyList<LogParsing> parsings)
        {
            var used = modules.SelectMany(m => m.Kinds).Select(k => k?.Parsing).Where(p => p is not null).ToHashSet(StringComparer.Ordinal);

            return [.. parsings.Where(p => used.Contains(p.Name))];
        }

        private static string Cut(string name, string tail = "")
        {
            var max = ProductLogsValidator.MaxParsingNameLength - tail.Length;

            return (name.Length <= max ? name : name[..max].TrimEnd()) + tail;
        }

        private static ProductLogsResult<T> Fail<T, TOther>(ProductLogsResult<TOther> failed) => failed.Outcome switch
        {
            ProductLogsOutcome.NotFound => ProductLogsResult<T>.NotFound(failed.Message),
            ProductLogsOutcome.Invalid => ProductLogsResult<T>.Invalid(failed.Errors),
            _ => ProductLogsResult<T>.Conflict(failed.Message),
        };
    }
}
