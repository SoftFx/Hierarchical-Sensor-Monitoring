using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    /// <summary>
    /// The model of product logs to its wire shapes and back (#2037). A kind the model does not know is an error under
    /// the item-indexed key of its field (<c>sources[1].kind</c>), collected with the others of the request.
    /// </summary>
    internal static class ProductLogsDtoMapper
    {
        private static readonly Dictionary<LogSourceKind, string> SourceKinds = new()
        {
            [LogSourceKind.Folder] = "folder",
            [LogSourceKind.WindowsEventLog] = "windowsEventLog",
            [LogSourceKind.Journal] = "journal",
            [LogSourceKind.Containers] = "containers",
        };

        private static readonly Dictionary<LogSourceOrigin, string> SourceOrigins = new()
        {
            [LogSourceOrigin.Administrator] = "administrator",
            [LogSourceOrigin.Convention] = "convention",
            [LogSourceOrigin.Collector] = "collector",
        };

        private static readonly Dictionary<LogNameOrigin, string> NameOrigins = new()
        {
            [LogNameOrigin.Administrator] = "administrator",
            [LogNameOrigin.FormerName] = "formerName",
            [LogNameOrigin.Store] = "store",
            [LogNameOrigin.FormerTenant] = "formerTenant",
        };

        private static readonly Dictionary<LogRuleStepKind, string> StepKinds = new()
        {
            [LogRuleStepKind.Parse] = "parse",
            [LogRuleStepKind.Set] = "set",
            [LogRuleStepKind.Rename] = "rename",
            [LogRuleStepKind.Convert] = "convert",
            [LogRuleStepKind.Timestamp] = "timestamp",
            [LogRuleStepKind.Drop] = "drop",
        };

        private static readonly Dictionary<LogParser, string> Parsers = new()
        {
            [LogParser.Regex] = "regex",
            [LogParser.Json] = "json",
            [LogParser.Logfmt] = "logfmt",
            [LogParser.KeyValue] = "keyValue",
        };

        private static readonly Dictionary<LogMaskingKind, string> MaskingKinds = new()
        {
            [LogMaskingKind.FixTags] = "fixTags",
            [LogMaskingKind.JsonKeys] = "jsonKeys",
            [LogMaskingKind.Regex] = "regex",
        };

        internal const string OwnNameOrigin = "ownName";


        // === To the wire ===

        public static ProductLogsDto ToDto(ProductLogsView view) => new()
        {
            ProductId = view.ProductId,
            ProductName = view.ProductName,
            Tenant = view.Tenant.ToString(),
            ProductType = view.Model.ProductType,
            Names =
            [
                new LogNameDto { Name = view.ProductName, Origin = OwnNameOrigin },
                .. view.Model.Names.Select(n => new LogNameDto
                {
                    Name = n.Name,
                    Tenant = n.Tenant?.ToString(),
                    Origin = NameOrigins[n.Origin],
                    AddedAt = n.AddedAt,
                    AddedBy = n.AddedBy,
                }),
            ],
            Sources = [.. view.Model.Sources.Select(ToDto)],
            DisabledTypeSourceIds = view.Model.DisabledTypeSourceIds,
            EffectiveSources = [.. view.EffectiveSources.Select(s => new EffectiveLogSourceDto
            {
                Source = ToDto(s.Source),
                FromProductType = s.FromProductType,
                Implicit = s.Implicit,
            })],
            ModuleFolders = [.. view.Model.ModuleFolders.Select(ToDto)],
            Revision = view.Model.Revision,
            ProductTypeRevision = view.ProductTypeRevision,
            UnreadableRows = view.UnreadableRows.Count > 0 ? view.UnreadableRows : null,
        };

        public static LogSourceDto ToDto(LogSource source) => new()
        {
            Id = source.Id,
            Kind = SourceKinds[source.Kind],
            Origin = SourceOrigins[source.Origin],
            Enabled = source.Enabled,
            Module = source.Module,
            LogKind = source.LogKind,
            Path = source.Path,
            Include = source.Include,
            Exclude = source.Exclude,
            DeleteUploaded = source.Kind == LogSourceKind.Folder ? source.DeleteUploaded : null,
            FingerprintLines = source.FingerprintLines,
            SkipHeaderLines = source.SkipHeaderLines,
            Channels = source.Channels,
            EventFilter = source.EventFilter,
            Units = source.Units,
            IncludeNames = source.IncludeNames,
            ExcludeNames = source.ExcludeNames,
            IncludeImages = source.IncludeImages,
            ExcludeImages = source.ExcludeImages,
            IncludeLabels = source.IncludeLabels,
            ExcludeLabels = source.ExcludeLabels,
        };

        public static LogProductTypeDto ToDto(LogProductType type, IReadOnlyList<Guid> products) => new()
        {
            Name = type.Name,
            Description = type.Description,
            Sources = [.. type.Sources.Select(ToDto)],
            ParsingRules = [.. type.ParsingRules.Select(ToDto)],
            MaskingRules = [.. type.MaskingRules.Select(ToDto)],
            ClassRoutes = [.. type.ClassRoutes.Select(r => new LogClassRouteDto { Module = r.Module, Kind = r.Kind, Class = r.Class })],
            DefaultClass = type.DefaultClass,
            Modules = [.. type.Modules.Select(m => new LogTypeModuleDto
            {
                Name = m.Name,
                Kinds = [.. m.Kinds.Select(k => new LogTypeKindDto { Name = k.Name, Mask = k.Mask, Parsing = k.Parsing })],
            })],
            Parsings = [.. type.Parsings.Select(p => new LogParsingDto { Name = p.Name, StartPattern = p.StartPattern, Vrl = p.Vrl })],
            SwitchedOffKinds = [.. type.SwitchedOffKinds.Select(k => new LogSwitchedOffKindDto { Module = k.Module, Kind = k.Kind })],
            Revision = type.Revision,
            ProductIds = products,
        };

        public static string ModuleStateName(ModuleLogState state) => state switch
        {
            ModuleLogState.NoKinds => "noKinds",
            ModuleLogState.NotAllowed => "notAllowed",
            ModuleLogState.Problem => "problem",
            ModuleLogState.NotSent => "notSent",
            ModuleLogState.Waiting => "waiting",
            _ => "read",
        };

        public static LogModuleFolderDto ToDto(LogModuleFolder row) => new()
        {
            Module = row.Module,
            Folder = row.Folder,
            Origin = SourceOrigins[row.Origin],
            Host = row.Host,
        };

        // Every row written through this surface is an administrator's (#2118). A row the wire marks "collector" is one a
        // collector reported (part 4), answered by a read and sent back with the table: it is left out, and the stored
        // reported rows stay as they are. Any other origin is not read.
        public static IReadOnlyList<LogModuleFolder> ToModel(IReadOnlyList<LogModuleFolderDto> rows) =>
            [.. (rows ?? [])
                .Where(r => r?.Origin != SourceOrigins[LogSourceOrigin.Collector])
                .Select(r => r is null ? null : new LogModuleFolder { Module = r.Module, Folder = r.Folder, Origin = LogSourceOrigin.Administrator })];

        public static IReadOnlyList<LogTypeModule> ToModel(IReadOnlyList<LogTypeModuleDto> modules) =>
            [.. (modules ?? []).Select(m => m is null ? null : new LogTypeModule
            {
                Name = m.Name,
                Kinds = [.. (m.Kinds ?? []).Select(k => k is null ? null : new LogTypeKind { Name = k.Name, Mask = k.Mask, Parsing = k.Parsing })],
            })];

        public static IReadOnlyList<LogParsing> ToModel(IReadOnlyList<LogParsingDto> parsings) =>
            [.. (parsings ?? []).Select(p => p is null ? null : new LogParsing { Name = p.Name, StartPattern = p.StartPattern, Vrl = p.Vrl })];

        // Null stays null: the type keeps the declared kinds it switched off (#2118 part 5e) when a request leaves them out.
        public static IReadOnlyList<LogSwitchedOffKind> ToModel(IReadOnlyList<LogSwitchedOffKindDto> kinds) =>
            kinds is null ? null : [.. kinds.Select(k => k is null ? null : new LogSwitchedOffKind { Module = k.Module, Kind = k.Kind })];

        public static LogParsingRuleDto ToDto(LogParsingRule rule) => new()
        {
            Id = rule.Id,
            Module = rule.Module,
            Kind = rule.Kind,
            Steps = [.. rule.Steps.Select(s => new LogRuleStepDto
            {
                Kind = StepKinds[s.Kind],
                Parser = s.Kind == LogRuleStepKind.Parse ? Parsers[s.Parser] : null,
                Field = s.Field,
                Source = s.Source,
                Value = s.Value,
                Pattern = s.Pattern,
                Format = s.Format,
                To = s.To,
                Values = s.Values,
                Table = s.Table,
            })],
        };

        public static LogMaskingRuleDto ToDto(LogMaskingRule rule) => new()
        {
            Id = rule.Id,
            Kind = MaskingKinds[rule.Kind],
            Tags = rule.Tags,
            Keys = rule.Keys,
            Pattern = rule.Pattern,
            Replacement = rule.Replacement,
        };

        public static LogNameListItemDto ToDto(LogNameView name) => new()
        {
            Name = name.Name,
            Tenant = name.Tenant?.ToString(),
            ProductId = name.ProductId,
            ProductName = name.ProductName,
            Origin = name.IsOwnName ? OwnNameOrigin : name.Origin is { } origin ? NameOrigins[origin] : null,
            Orphaned = name.Orphaned,
        };


        // === From the wire ===

        public static IReadOnlyList<LogSource> ToModel(IReadOnlyList<LogSourceDto> sources, string prefix, Errors errors)
        {
            var result = new List<LogSource>();

            for (var i = 0; i < (sources?.Count ?? 0); i++)
            {
                var dto = sources[i];
                var key = $"{prefix}[{i}]";

                if (dto is null)
                {
                    errors.Add(key, "A source is required.");
                    continue;
                }

                if (!TryParse(SourceKinds, dto.Kind, out var kind))
                {
                    errors.Add($"{key}.kind", $"The kind is one of {Names(SourceKinds)}.");
                    continue;
                }

                result.Add(new LogSource
                {
                    Id = dto.Id,
                    Kind = kind,
                    // The wire's origin is answered, not read (LogSourceDto.Origin): an entry with a convention id changes or
                    // switches off that conventional source, every other one is an administrator's. Collector sources
                    // are not written through this surface.
                    Origin = LogSource.IsConventionId(dto.Id) ? LogSourceOrigin.Convention : LogSourceOrigin.Administrator,
                    Enabled = dto.Enabled ?? true,
                    Module = dto.Module,
                    LogKind = dto.LogKind,
                    Path = dto.Path,
                    Include = dto.Include,
                    Exclude = dto.Exclude,
                    DeleteUploaded = dto.DeleteUploaded ?? false,
                    FingerprintLines = dto.FingerprintLines,
                    SkipHeaderLines = dto.SkipHeaderLines,
                    Channels = dto.Channels,
                    EventFilter = dto.EventFilter,
                    Units = dto.Units,
                    IncludeNames = dto.IncludeNames,
                    ExcludeNames = dto.ExcludeNames,
                    IncludeImages = dto.IncludeImages,
                    ExcludeImages = dto.ExcludeImages,
                    IncludeLabels = dto.IncludeLabels,
                    ExcludeLabels = dto.ExcludeLabels,
                });
            }

            return result;
        }

        public static LogTypeRules ToModel(SetLogProductTypeRulesRequestDto request, Errors errors) => new()
        {
            ParsingRules = ToParsingRules(request.ParsingRules, errors),
            MaskingRules = ToMaskingRules(request.MaskingRules, "maskingRules", errors),
            ClassRoutes = [.. (request.ClassRoutes ?? []).Select((r, i) =>
            {
                if (r is null)
                    errors.Add($"classRoutes[{i}]", "A class route is required.");

                return r is null ? null : new LogClassRoute(r.Module ?? "*", r.Kind ?? "*", r.Class);
            }).Where(r => r is not null)],
            DefaultClass = string.IsNullOrEmpty(request.DefaultClass) ? null : request.DefaultClass,
        };

        public static IReadOnlyList<LogMaskingRule> ToMaskingRules(IReadOnlyList<LogMaskingRuleDto> rules, string prefix, Errors errors)
        {
            var result = new List<LogMaskingRule>();

            for (var i = 0; i < (rules?.Count ?? 0); i++)
            {
                var dto = rules[i];
                var key = $"{prefix}[{i}]";

                if (dto is null)
                {
                    errors.Add(key, "A masking rule is required.");
                    continue;
                }

                if (!TryParse(MaskingKinds, dto.Kind, out var kind))
                {
                    errors.Add($"{key}.kind", $"The kind is one of {Names(MaskingKinds)}.");
                    continue;
                }

                result.Add(new LogMaskingRule
                {
                    Id = dto.Id,
                    Kind = kind,
                    Tags = dto.Tags,
                    Keys = dto.Keys,
                    Pattern = dto.Pattern,
                    Replacement = dto.Replacement,
                });
            }

            return result;
        }

        private static IReadOnlyList<LogParsingRule> ToParsingRules(IReadOnlyList<LogParsingRuleDto> rules, Errors errors)
        {
            var result = new List<LogParsingRule>();

            for (var i = 0; i < (rules?.Count ?? 0); i++)
            {
                var dto = rules[i];
                var key = $"parsingRules[{i}]";

                if (dto is null)
                {
                    errors.Add(key, "A parsing rule is required.");
                    continue;
                }

                var steps = new List<LogRuleStep>();

                for (var j = 0; j < (dto.Steps?.Count ?? 0); j++)
                {
                    var step = dto.Steps[j];
                    var stepKey = $"{key}.steps[{j}]";

                    if (step is null)
                    {
                        errors.Add(stepKey, "A step is required.");
                        continue;
                    }

                    if (!TryParse(StepKinds, step.Kind, out var kind))
                    {
                        errors.Add($"{stepKey}.kind", $"The kind is one of {Names(StepKinds)}.");
                        continue;
                    }

                    var parser = LogParser.Regex;

                    if (kind == LogRuleStepKind.Parse && !TryParse(Parsers, step.Parser, out parser))
                    {
                        errors.Add($"{stepKey}.parser", $"The parser is one of {Names(Parsers)}.");
                        continue;
                    }

                    steps.Add(new LogRuleStep
                    {
                        Kind = kind,
                        Parser = parser,
                        Field = step.Field,
                        Source = step.Source,
                        Value = step.Value,
                        Pattern = step.Pattern,
                        Format = step.Format,
                        To = step.To,
                        Values = step.Values,
                        Table = step.Table,
                    });
                }

                result.Add(new LogParsingRule
                {
                    Id = dto.Id,
                    Module = dto.Module ?? "*",
                    Kind = dto.Kind ?? "*",
                    Steps = steps,
                });
            }

            return result;
        }

        /// <summary>A tenant written "AccountID:ProjectID"; null or empty is no tenant. False: not a tenant.</summary>
        public static bool TryParseTenant(string text, out LogTenant? tenant)
        {
            tenant = null;

            if (string.IsNullOrEmpty(text))
                return true;

            if (!LogTenant.TryParse(text, out var parsed))
                return false;

            tenant = parsed;
            return true;
        }

        internal static readonly Dictionary<HostCompositionOutcome, string> CompositionStates = new()
        {
            [HostCompositionOutcome.Composed] = "composed",
            [HostCompositionOutcome.StoreOff] = "storeOff",
            [HostCompositionOutcome.NothingToSend] = "nothingToSend",
            [HostCompositionOutcome.Refused] = "refused",
        };

        // The write logins (the secrets) are not shown.
        public static ProductLogHostsDto ToDto(HostLogStates states)
        {
            return new ProductLogHostsDto
            {
                ProductId = states.ProductId,
                Platforms = [.. states.Compositions.OrderBy(p => p.Key).Select(p => new ProductLogHostPlatformDto
                {
                    Platform = p.Key.Name(),
                    State = CompositionStates[p.Value.Outcome],
                    Version = p.Value.Version,
                    Reason = p.Value.Reason,
                    Files = p.Value.Configuration?.Files.Select(f => new ProductLogHostFileDto { Name = f.Name, Version = f.Version }).ToList() ?? [],
                    Sources = [.. p.Value.Sources.Select(s => new ProductLogHostSourceDto
                    {
                        SourceId = s.SourceId,
                        Kind = SourceKinds[s.Kind],
                        FromProductType = s.FromProductType,
                        ComponentId = s.ComponentId,
                        File = s.Included ? s.FileName : null,
                        Skipped = s.Skipped,
                    })],
                })],
                Deliveries = [.. states.Deliveries.Select(d => new ProductLogHostDeliveryDto
                {
                    KeyName = d.KeyName,
                    Platform = d.Platform.Name(),
                    As = d.Variant.Name(),
                    Version = d.Version,
                    At = d.At,
                    From = d.From,
                })],
                Hosts = [.. states.Hosts.Select(h => new ProductLogHostStateDto
                {
                    Host = h.Host,
                    Platform = h.Platform?.Name(),
                    Version = h.Version,
                    Applied = h.Applied,
                    Current = states.IsCurrent(h),
                    Problem = h.Problem,
                    Status = h.Status.ToString(),
                    At = h.At,
                    Sources = [.. h.Sources.Select(s => new ProductLogHostSourceStateDto
                    {
                        ComponentId = s.ComponentId,
                        SourceId = s.SourceId,
                        State = s.State,
                        Detail = s.Detail,
                        At = s.At,
                    })],
                })],
            };
        }

        internal const string TenantMessage = "A tenant is written AccountID:ProjectID, two whole numbers, for example 0:1.";


        private static bool TryParse<T>(Dictionary<T, string> names, string text, out T value) where T : struct
        {
            foreach (var (key, name) in names)
                if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase))
                {
                    value = key;
                    return true;
                }

            value = default;
            return false;
        }

        private static string Names<T>(Dictionary<T, string> names) => string.Join(", ", names.Values.Select(n => $"'{n}'"));


        /// <summary>Field-keyed messages of one request, in the area's details shape.</summary>
        internal sealed class Errors
        {
            private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

            public bool Any => _errors.Count > 0;

            public void Add(string key, string message)
            {
                if (!_errors.TryGetValue(key, out var list))
                    _errors[key] = list = [];

                list.Add(message);
            }

            public IDictionary<string, string[]> ToDictionary() => _errors.ToDictionary(p => p.Key, p => p.Value.ToArray());
        }
    }
}
