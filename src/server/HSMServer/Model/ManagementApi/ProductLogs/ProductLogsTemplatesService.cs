using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using HSMServer.LogStore;
using HSMServer.Model.ManagementApi.Alerts;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // === What the product logs page reads (#2118, mockup v4, owner 2026-12-17) ===

    public sealed record LogProductsGridDto
    {
        // The templates that are made. A product without one has TemplateNotMade.
        public IReadOnlyList<string> Templates { get; init; } = [];

        public IReadOnlyList<LogProductRowDto> Products { get; init; } = [];
    }


    public sealed record LogProductRowDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        public string Template { get; init; }

        // The product has no template: Template is the name of the one "Create template" makes.
        public bool TemplateNotMade { get; init; }

        public string State { get; init; }

        // read, waiting, problem or none: how the state is shown.
        public string Tone { get; init; }

        // The address LogProductDetailsDto.LogsUrl gives; null when there is none.
        public string LogsUrl { get; init; }

        // The product has errors to count: known, or not known while the store is away.
        public bool LogsInUse { get; init; }
    }


    public sealed record LogProductDetailsDto
    {
        public Guid ProductId { get; init; }

        public string ProductName { get; init; }

        public string Template { get; init; }

        // As in the grid's row.
        public bool TemplateNotMade { get; init; }

        public IReadOnlyList<LogProductModuleDto> Modules { get; init; } = [];

        public IReadOnlyList<LogProductHostDto> Hosts { get; init; } = [];

        // The viewer with the product's lines; null when HSM shows none (its store is not HSM's own).
        public string LogsUrl { get; init; }
    }


    public sealed record LogProductModuleDto
    {
        public string Module { get; init; }

        // docker, folder or system (the computer's own log).
        public string Source { get; init; }

        // The container's name, or the folder.
        public string Place { get; init; }

        public IReadOnlyList<LogProductFileDto> Files { get; init; } = [];

        // One short line: Read, Waiting, Not read... and at most a short reason.
        public string State { get; init; }

        // The full text of the state, when there is more to say than State does; null otherwise.
        public string Detail { get; init; }

        public string Tone { get; init; }

        // A short line under the state, for a reason that is not left to the hover.
        public string Note { get; init; }

        // The computer's log is stored in the product of the computer's agent, so this product has no lines of it.
        public bool StoredElsewhere { get; init; }

        // The computers whose administrator has to allow it there, and how (the system log only).
        public IReadOnlyList<LogProductAllowDto> Allow { get; init; } = [];
    }


    /// <summary>A command to run on a computer: which one, where in it, and the command alone.</summary>
    public sealed record LogProductAllowDto(string Host, string Where, string Command);


    public sealed record LogProductFileDto(string Name, string Path);


    public sealed record LogProductHostDto(string Name, string State, string Tone);


    public sealed record LogTemplateDto
    {
        public string Name { get; init; }

        public long Revision { get; init; }

        // Not made yet: the own template of the product (ProductId) that it gets on its first write.
        public bool NotMade { get; init; }

        public Guid? ProductId { get; init; }

        public IReadOnlyList<string> UsedBy { get; init; } = [];

        public IReadOnlyList<LogTemplateModuleDto> Modules { get; init; } = [];
    }


    public sealed record LogTemplateModuleDto
    {
        [Description("The module's name: the value of the field module of its lines.")]
        public string Name { get; init; }

        [Description("True: a Docker container's output; false: log files in a folder.")]
        public bool Docker { get; init; }

        // The computer's own log: neither a place nor sources.
        [Description("True: the computer's own log (the system journal, or Event Log on Windows): no place and no sources.")]
        public bool SystemLog { get; init; }

        [Description("Docker: the exact container name. A folder: its path inside the folder the module reports, such as logs/app; empty for that folder itself; never absolute.")]
        public string Place { get; init; }

        public IReadOnlyList<LogTemplateSourceDto> Sources { get; init; } = [];
    }


    public sealed record LogTemplateSourceDto
    {
        [Description("The source's name: the value of the field kind of its lines. Docker: a new module's is always app and a stored one keeps its name, whatever is given.")]
        public string Name { get; init; }

        [Description("A file mask that names .log or .csv files, such as *.log or 'api-*.log'; none for Docker.")]
        public string Mask { get; init; }

        [Description("A regular expression a record starts with, when a record has several lines (a stack trace); empty: every line is a record.")]
        public string StartPattern { get; init; }

        [Description("The Vector VRL script run on each line; empty: lines are stored as they are.")]
        public string Vrl { get; init; }

        // The name the source had, on a write; null for a new one.
        [Description("On a write only: the source's present name, to rename it.")]
        public string OldName { get; init; }
    }


    // === What it writes ===

    public sealed record SetLogProductTemplateRequest
    {
        public string Template { get; init; }
    }


    public sealed record CreateLogTemplateRequest
    {
        public string Name { get; init; }

        public string CopyOf { get; init; }
    }


    public sealed record SaveLogTemplateModuleRequest
    {
        // The module's name before this write; null for a new module.
        public string OldName { get; init; }

        // The product whose own template, not made yet, this write makes; null for a template that is made.
        public Guid? ProductId { get; init; }

        public LogTemplateModuleDto Module { get; init; }

        public long? ExpectedRevision { get; init; }
    }


    public sealed record RemoveLogTemplateModuleRequest
    {
        public string Module { get; init; }

        public long? ExpectedRevision { get; init; }
    }


    /// <summary>
    /// The reads and writes of the product logs page (#2118, mockup v4): the products and their templates, administrators
    /// only. A product without a template is shown as such; its own one ("&lt;product&gt; template") is made when the first
    /// module is written to it.
    /// </summary>
    public sealed partial class ProductLogsTemplatesService(ProductLogsService model, HostLogConfigurationService hosts, LogsUiLinks links,
        LogStoreOptions options = null, ILogStoreClient store = null)
    {
        private const string Read = "read", Waiting = "waiting", Problem = "problem", None = "none";


        public ManagementReadResult<LogProductsGridDto> GetGrid(IProductLogsAccess access)
        {
            if (!access.CanRead)
                return ManagementReadResult<LogProductsGridDto>.Fail(ManagementReadOutcome.Forbidden, message: ProductLogsAdministrationService.NotAdminMessage);

            var products = model.GetProducts();
            var rows = products.Select(p =>
            {
                var view = model.GetProduct(p.ProductId).Value;
                var (state, tone) = view is null ? ("Its settings cannot be read", Problem) : Summary(view);

                return new LogProductRowDto
                {
                    ProductId = p.ProductId,
                    ProductName = p.ProductName,
                    Template = p.ProductType ?? model.FreeOwnTemplateName(p.ProductName),
                    TemplateNotMade = p.ProductType is null,
                    State = state,
                    Tone = tone,
                    LogsUrl = LogsUrlOf(p.ProductId),
                    LogsInUse = view?.Model.HasLogs == true,
                };
            }).ToList();

            return ManagementReadResult<LogProductsGridDto>.Ok(new LogProductsGridDto
            {
                Templates = [.. model.GetProductTypes().Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase)],
                Products = rows,
            });
        }

        public ManagementReadResult<LogProductDetailsDto> GetDetails(Guid productId, IProductLogsAccess access)
        {
            if (!access.CanRead)
                return ManagementReadResult<LogProductDetailsDto>.Fail(ManagementReadOutcome.Forbidden, message: ProductLogsAdministrationService.NotAdminMessage);

            if (model.GetProduct(productId) is not { Success: true } product)
                return ManagementReadResult<LogProductDetailsDto>.Fail(ManagementReadOutcome.NotFound);

            var view = product.Value;
            var states = hosts?.GetStates(productId);
            var type = model.GetProductType(view.Model.ProductType).Value;
            var productHosts = states is null ? [] : hosts.GetProductHosts(states, ProductLogsService.WithTemplateFolders(view.Model, type).ModuleFolders);

            return ManagementReadResult<LogProductDetailsDto>.Ok(new LogProductDetailsDto
            {
                ProductId = productId,
                ProductName = view.ProductName,
                Template = view.Model.ProductType ?? model.FreeOwnTemplateName(view.ProductName),
                TemplateNotMade = view.Model.ProductType is null,
                Modules = ModulesOf(view, states, productHosts),
                Hosts = [.. productHosts.SelectMany(h => h.Others.Prepend(h)).Select(h => new LogProductHostDto(
                    string.IsNullOrEmpty(h.Host) ? "A host" : h.Host,
                    h.Silent ? "Not reporting" : h.State.ToString(),
                    h.Silent || h.State == ProductLogHostState.Refused ? Problem : h.State == ProductLogHostState.Waiting ? Waiting : Read))],
                LogsUrl = LogsUrlOf(productId),
            });
        }

        public ManagementReadResult<LogTemplateDto> GetTemplate(string name, Guid? productId, IProductLogsAccess access)
        {
            if (!access.CanRead)
                return ManagementReadResult<LogTemplateDto>.Fail(ManagementReadOutcome.Forbidden, message: ProductLogsAdministrationService.NotAdminMessage);

            if (model.GetProductType(name) is { Success: true } type)
                return ManagementReadResult<LogTemplateDto>.Ok(TemplateDto(type.Value));

            return NotMadeOwner(name, productId) is { } owner
                ? ManagementReadResult<LogTemplateDto>.Ok(new LogTemplateDto { Name = name, NotMade = true, ProductId = owner.ProductId, UsedBy = [owner.ProductName] })
                : ManagementReadResult<LogTemplateDto>.Fail(ManagementReadOutcome.NotFound, message: $"There is no template '{name}'.");
        }

        public PolicyWriteResult<LogProductRowDto> SetProductTemplate(Guid productId, SetLogProductTemplateRequest request, InitiatorInfo initiator, IProductLogsAccess access)
        {
            if (!access.CanWrite)
                return PolicyWriteResult<LogProductRowDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            var name = request?.Template;
            var result = NotMadeOwner(name, productId)?.ProductId == productId ? model.TakeOwnTemplate(productId, initiator) : model.SetProductType(productId, name, initiator);

            return result.Success
                ? PolicyWriteResult<LogProductRowDto>.Ok(new LogProductRowDto { ProductId = productId, ProductName = result.Value.ProductName, Template = result.Value.Model.ProductType })
                : Fail<LogProductRowDto, ProductLogsView>(result, _ => "template");
        }

        public PolicyWriteResult<LogTemplateDto> CreateTemplate(CreateLogTemplateRequest request, InitiatorInfo initiator, IProductLogsAccess access)
        {
            if (!access.CanWrite)
                return PolicyWriteResult<LogTemplateDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            // A copy of a template not made yet is an empty one; a name nobody has is refused by the model.
            var copyOf = string.IsNullOrEmpty(request?.CopyOf) || (!model.GetProductType(request.CopyOf).Success && NotMadeOwners(request.CopyOf).Count > 0)
                ? null : request.CopyOf;

            return Answer(model.CreateTemplate(request?.Name, copyOf, initiator), _ => "name");
        }

        public PolicyWriteResult<LogTemplateDto> SaveModule(string template, SaveLogTemplateModuleRequest request, InitiatorInfo initiator, IProductLogsAccess access)
        {
            if (!access.CanWrite)
                return PolicyWriteResult<LogTemplateDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            var given = request?.Module;
            var module = given is null ? null : new LogTemplateModule(given.Name, given.Docker, given.Place?.Trim(),
                [.. (given.Sources ?? []).Select(s => new LogTemplateSource(s?.OldName, s?.Name, s?.Mask?.Trim(), s?.StartPattern, s?.Vrl))], given.SystemLog);

            // A write to a template not made yet makes it, for its product, only when the module is accepted.
            if (NotMadeOwners(template).Count > 1 && NotMadeOwner(template, request?.ProductId) is null)
                return PolicyWriteResult<LogTemplateDto>.Fail(PolicyWriteOutcome.Conflict,
                    message: $"Two products get the template '{template}': open it from the product's row to write to it.");

            return NotMadeOwner(template, request?.ProductId) is { } owner
                ? Answer(model.SaveOwnTemplateModule(owner.ProductId, module, initiator), FieldOf)
                : Answer(model.SaveTemplateModule(template, request?.OldName, module, request?.ExpectedRevision, initiator), FieldOf);
        }

        public PolicyWriteResult<LogTemplateDto> RemoveModule(string template, RemoveLogTemplateModuleRequest request, InitiatorInfo initiator, IProductLogsAccess access)
        {
            if (!access.CanWrite)
                return PolicyWriteResult<LogTemplateDto>.Fail(PolicyWriteOutcome.Forbidden, message: PolicyWriteResult.WriteDeniedMessage);

            return Answer(model.RemoveTemplateModule(template, request?.Module, request?.ExpectedRevision, initiator), FieldOf);
        }


        // === Templates not made yet ===

        // The product whose own template, not made yet, has this name: the one given when it has it, else the only one.
        private ProductLogsSummary NotMadeOwner(string name, Guid? productId)
        {
            var owners = NotMadeOwners(name);

            return productId is { } id ? owners.FirstOrDefault(p => p.ProductId == id) : owners.Count == 1 ? owners[0] : null;
        }

        // Every product whose own template, not made yet, has this name (two products whose names start alike may share it).
        private IReadOnlyList<ProductLogsSummary> NotMadeOwners(string name) =>
            name is null || model.GetProductType(name).Success ? []
                : [.. model.GetProducts().Where(p => p.ProductType is null && model.FreeOwnTemplateName(p.ProductName) == name)];


        private string LogsUrlOf(Guid productId) => links?.ForProduct(productId).FirstOrDefault()?.Url;


        // === Answers ===

        private PolicyWriteResult<LogTemplateDto> Answer(ProductLogsResult<LogProductType> result, Func<string, string> field) =>
            result.Success ? PolicyWriteResult<LogTemplateDto>.Ok(TemplateDto(result.Value)) : Fail<LogTemplateDto, LogProductType>(result, field);

        private static PolicyWriteResult<T> Fail<T, TModel>(ProductLogsResult<TModel> result, Func<string, string> field) => result.Outcome switch
        {
            ProductLogsOutcome.NotFound => PolicyWriteResult<T>.Fail(PolicyWriteOutcome.NotFound, message: result.Message ?? "Not found."),
            ProductLogsOutcome.Invalid => PolicyWriteResult<T>.Fail(PolicyWriteOutcome.Invalid,
                result.Errors.GroupBy(e => field(e.Key) ?? "message").ToDictionary(g => g.Key, g => g.SelectMany(e => e.Value).ToArray())),
            _ => PolicyWriteResult<T>.Fail(PolicyWriteOutcome.Conflict, message: result.Message),
        };

        // The field of the page's card an error of a module's write is about; null: the card's own line.
        private static string FieldOf(string key) => key switch
        {
            "place" or "name" or "module" => key == "module" ? "name" : key,
            _ when key.EndsWith(".folder", StringComparison.Ordinal) || key.Contains(".defaultContainer", StringComparison.Ordinal) => "place",
            _ when ModuleNameKey().IsMatch(key) => "name",
            _ when key.EndsWith(".name", StringComparison.Ordinal) && key.Contains(".kinds[", StringComparison.Ordinal) => "sourceName",
            _ when key.EndsWith(".mask", StringComparison.Ordinal) => "mask",
            _ when key.EndsWith(".startPattern", StringComparison.Ordinal) => "startPattern",
            _ when key.EndsWith(".vrl", StringComparison.Ordinal) => "vrl",
            _ => null,
        };

        [GeneratedRegex(@"^modules\[\d+\]\.name$")]
        private static partial Regex ModuleNameKey();

        private LogTemplateDto TemplateDto(LogProductType type) => new()
        {
            Name = type.Name,
            Revision = type.Revision,
            UsedBy = [.. model.ProductsOfType(type.Name).Select(id => model.GetProduct(id).Value?.ProductName).Where(n => n is not null).Order(StringComparer.OrdinalIgnoreCase)],
            Modules = [.. ProductLogsService.TemplateModules(type).Select(m => new LogTemplateModuleDto
            {
                Name = m.Name,
                Docker = m.Docker,
                SystemLog = m.SystemLog,
                Place = m.Place,
                Sources = [.. m.Sources.Select(s => new LogTemplateSourceDto { Name = s.Name, Mask = s.Mask, StartPattern = s.StartPattern, Vrl = s.Vrl })],
            })],
        };


        // === The state of a product's modules ===

        private (string Text, string Tone) Summary(ProductLogsView view)
        {
            var states = hosts?.GetStates(view.ProductId);
            var type = model.GetProductType(view.Model.ProductType).Value;
            var productHosts = states is null ? [] : hosts.GetProductHosts(states, ProductLogsService.WithTemplateFolders(view.Model, type).ModuleFolders);
            var rows = ModulesOf(view, states, productHosts);

            if (rows.Count == 0 && view.Model.ProductType is null)
                return (view.Model.CollectsLogs ? "Set up without a template" : "Not set up", None);

            return rows.Count > 0 && (states?.Hosts.Count ?? 0) == 0 && productHosts.Count == 0 ? ("No host ships its logs yet", None) : Summary(rows);
        }

        private IReadOnlyList<LogProductModuleDto> ModulesOf(ProductLogsView view)
        {
            var states = hosts?.GetStates(view.ProductId);
            var type = model.GetProductType(view.Model.ProductType).Value;

            return ModulesOf(view, states, states is null ? [] : hosts.GetProductHosts(states, ProductLogsService.WithTemplateFolders(view.Model, type).ModuleFolders));
        }

        // One row per module: its container, or each folder it is read in with the files there.
        private IReadOnlyList<LogProductModuleDto> ModulesOf(ProductLogsView view, HostLogStates states, IReadOnlyList<ProductLogHost> productHosts)
        {
            var type = model.GetProductType(view.Model.ProductType).Value;
            var effective = ProductLogsService.WithTemplateFolders(view.Model, type);
            var rows = new List<LogProductModuleDto>();

            foreach (var s in ModuleLogStates.OfContainers(view.Model, type, states, productHosts))
                rows.Add(new LogProductModuleDto
                {
                    Module = s.Module,
                    Source = "docker",
                    Place = string.Join(", ", s.Containers.Select(c => c.Name)),
                    State = StateWord(s.State),
                    Detail = s.Detail,
                    Tone = ToneOf(s.State),
                });

            foreach (var s in ModuleLogStates.Of(view.Model, type, states, productHosts))
                rows.Add(new LogProductModuleDto
                {
                    Module = s.Row.Module,
                    Source = "folder",
                    Place = s.Row.Folder,
                    Files = [.. ProductLogsService.KindsOfRow(effective, type, s.Row).DistinctBy(k => (k.Name, k.Mask))
                        .Select(k => new LogProductFileDto(k.Name, Join(s.Row.Folder, k.Mask)))],
                    State = StateWord(s.State),
                    Detail = s.Detail,
                    Tone = ToneOf(s.State),
                });

            if (ModuleLogStates.OfSystemLog(type, states, productHosts) is { } system)
                rows.Add(new LogProductModuleDto
                {
                    Module = system.Module,
                    Source = "system",
                    Place = "The computer's own log",
                    State = system.State switch
                    {
                        ModuleLogState.NotAllowed => "Not allowed on this computer",
                        ModuleLogState.OtherProduct => "Stored in another product",
                        ModuleLogState.Skipped => "Not read",
                        _ => StateWord(system.State),
                    },
                    Detail = system.State is ModuleLogState.OtherProduct or ModuleLogState.Skipped or ModuleLogState.Read ? null : system.Text,
                    // Not allowed yet is a permission waited for, not a fault.
                    Tone = system.State switch
                    {
                        ModuleLogState.OtherProduct or ModuleLogState.Skipped => None,
                        ModuleLogState.NotAllowed => Waiting,
                        _ => ToneOf(system.State),
                    },
                    StoredElsewhere = system.State == ModuleLogState.OtherProduct,
                    // Read on some hosts, left out on others: the reason under the state.
                    Note = system.State is ModuleLogState.OtherProduct or ModuleLogState.Skipped or ModuleLogState.Read ? system.Text : null,
                    Allow = [.. system.Hosts.Where(h => h.State == ModuleLogState.NotAllowed)
                        .Select(h => new LogProductAllowDto(h.Host, ModuleLogStates.AllowFolderWhere(h.Platform), ModuleLogStates.AllowSystemLogCommand(h.Platform)))],
                });

            // The template's modules with nothing read yet are listed too, in the template's order: a Folder module until it
            // reports its folder (owner decision 2026-12-18), a Docker module without a container.
            foreach (var m in ProductLogsService.TemplateModules(type).Where(m => rows.All(r => r.Module != m.Name)))
                rows.Add(m.Docker
                    ? new LogProductModuleDto
                    {
                        Module = m.Name,
                        Source = "docker",
                        Place = m.Place,
                        State = "Not read: no container named",
                        Tone = Problem,
                    }
                    : new LogProductModuleDto
                    {
                        Module = m.Name,
                        Source = "folder",
                        Place = Join(NotReportedFolder, m.Place),
                        Files = [.. m.Sources.Select(k => new LogProductFileDto(k.Name, Join(Join(NotReportedFolder, m.Place), k.Mask)))],
                        State = "Waiting: the module has not reported its folder",
                        Detail = "Every module reports its folder through its data collector; the template's folder and files are read inside it. " +
                                 "Until a collector of the module reports one, nothing of it is read.",
                        Tone = Waiting,
                    });

            var order = ProductLogsService.TemplateModules(type).Select(m => m.Name).ToList();

            return [.. rows.OrderBy(r => order.IndexOf(r.Module) is var i && i < 0 ? int.MaxValue : i).ThenBy(r => r.Module, StringComparer.OrdinalIgnoreCase)];
        }

        // One line for the grid: how many modules are read, and the rest.
        private static (string Text, string Tone) Summary(IReadOnlyList<LogProductModuleDto> rows)
        {
            if (rows.Count == 0)
                return ("Its template has no modules yet", None);

            // A module whose lines belong in another product is not one this product misses.
            rows = [.. rows.Where(r => r.Tone != None)];

            if (rows.Count == 0)
                return ("Nothing of it is stored here", None);

            var modules = rows.GroupBy(r => r.Module).Select(g => g.Any(r => r.Tone == Problem) ? Problem : g.Any(r => r.Tone == Waiting) ? Waiting : Read).ToList();
            var read = modules.Count(t => t == Read);
            var waiting = modules.Count(t => t == Waiting);
            var problems = modules.Count(t => t == Problem);
            var word = modules.Count == 1 ? "module" : "modules";

            if (read == modules.Count)
                return ($"All {modules.Count} {word} read", Read);

            if (read == 0 && problems == 0)
                return ($"{waiting} of {modules.Count} {word} waiting", Waiting);

            var text = $"{read} of {modules.Count} {word} read";

            if (waiting > 0)
                text += $", {waiting} waiting";

            if (problems > 0)
                text += $", {problems} with a problem";

            return (text, problems > 0 ? Problem : Waiting);
        }

        private static string ToneOf(ModuleLogState state) => state switch
        {
            ModuleLogState.Read => Read,
            ModuleLogState.Waiting => Waiting,
            _ => Problem,
        };

        // What a module's folder is called before it reports one.
        private const string NotReportedFolder = "<folder the module reports>";

        // The state in one word; its detail goes with it apart (Details shows it on hover).
        private static string StateWord(ModuleLogState state) => state switch
        {
            ModuleLogState.Read => "Read",
            ModuleLogState.Waiting => "Waiting",
            ModuleLogState.NotSent => "Not sent",
            ModuleLogState.NotAllowed => "Not allowed",
            ModuleLogState.NoKinds => "Not read",
            ModuleLogState.Refused => "Refused",
            _ => "Problem",
        };

        private static string Join(string folder, string mask)
        {
            if (string.IsNullOrEmpty(mask))
                return folder;

            var separator = WindowsPaths.LooksLikeWindows(folder ?? string.Empty) ? '\\' : '/';

            return folder is { Length: > 0 } && folder[^1] is '/' or '\\' ? folder + mask : $"{folder}{separator}{mask}";
        }
    }
}
