using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>The stored rows of the log model to the model and back.</summary>
    internal static class ProductLogsEntityMapper
    {
        internal static ProductLogsEntity ToEntity(ProductLogs model) => new()
        {
            ProductId = model.ProductId,
            ProductType = model.ProductType,
            LastSeenOwnName = model.LastSeenOwnName,
            OrphanedTicks = model.OrphanedAt?.Ticks,
            Names = [.. model.Names.Select(ToEntity)],
            Sources = [.. model.Sources.Select(ToEntity)],
            DisabledTypeSourceIds = [.. model.DisabledTypeSourceIds],
            ModuleFolders = model.ModuleFolders.Count == 0 ? null : [.. model.ModuleFolders.Select(f => new LogModuleFolderEntity
            {
                Module = f.Module,
                Folder = f.Folder,
                Origin = (byte)f.Origin,
                Host = f.Host,
                Kinds = f.DeclaredKinds is not { Count: > 0 } kinds ? null
                    : [.. kinds.Select(k => new LogDeclaredKindEntity { Name = k.Name, Mask = k.Mask, StartPattern = k.StartPattern, Vrl = k.Vrl })],
                OfReportingHosts = f.OfReportingHosts,
            })],
            ModuleContainers = model.ModuleContainers.Count == 0 ? null : [.. model.ModuleContainers.Select(c => new LogModuleContainerEntity
            {
                Module = c.Module,
                Name = c.Name,
                Prefix = c.Prefix,
                EnteredTicks = c.EnteredAt.Ticks,
            })],
            DefaultContainersSince = model.DefaultContainersSince.Count == 0 ? null
                : [.. model.DefaultContainersSince.Select(s => new LogModuleSinceEntity { Module = s.Module, SinceTicks = s.Since.Ticks })],
            AgentTemplateDecided = model.AgentTemplateDecided,
            Revision = model.Revision,
        };

        internal static ProductLogs FromEntity(ProductLogsEntity entity) => new()
        {
            ProductId = entity.ProductId,
            ProductType = string.IsNullOrEmpty(entity.ProductType) ? null : entity.ProductType,
            LastSeenOwnName = entity.LastSeenOwnName,
            OrphanedAt = entity.OrphanedTicks is { } ticks ? new DateTime(ticks, DateTimeKind.Utc) : null,
            Names = [.. (entity.Names ?? []).Where(n => !string.IsNullOrEmpty(n?.Name)).Select(FromEntity)],
            Sources = [.. (entity.Sources ?? []).Where(s => s is not null).Select(FromEntity)],
            DisabledTypeSourceIds = [.. entity.DisabledTypeSourceIds ?? []],
            ModuleFolders = [.. (entity.ModuleFolders ?? []).Where(f => f is not null)
                .Select(f => new LogModuleFolder
                {
                    Module = f.Module,
                    Folder = f.Folder,
                    Origin = (LogSourceOrigin)f.Origin,
                    Host = string.IsNullOrEmpty(f.Host) ? null : f.Host,
                    DeclaredKinds = [.. (f.Kinds ?? []).Where(k => k is not null)
                        .Select(k => new LogDeclaredKind { Name = k.Name, Mask = k.Mask, StartPattern = k.StartPattern, Vrl = k.Vrl })],
                    OfReportingHosts = f.OfReportingHosts,
                })],
            ModuleContainers = [.. (entity.ModuleContainers ?? []).Where(c => c is not null).Select(c => new LogModuleContainer
            {
                Module = c.Module,
                Name = c.Name,
                Prefix = c.Prefix,
                EnteredAt = new DateTime(c.EnteredTicks, DateTimeKind.Utc),
            })],
            DefaultContainersSince = [.. (entity.DefaultContainersSince ?? []).Where(s => s is not null)
                .Select(s => new LogModuleSince { Module = s.Module, Since = new DateTime(s.SinceTicks, DateTimeKind.Utc) })],
            AgentTemplateDecided = entity.AgentTemplateDecided,
            Revision = entity.Revision,
        };

        internal static LogProductTypeEntity ToEntity(LogProductType type) => new()
        {
            Name = type.Name,
            Description = type.Description,
            Sources = [.. type.Sources.Select(ToEntity)],
            ParsingRules = [.. type.ParsingRules.Select(ToEntity)],
            MaskingRules = [.. type.MaskingRules.Select(ToEntity)],
            ClassRoutes = [.. type.ClassRoutes.Select(r => new LogClassRouteEntity { Module = r.Module, Kind = r.Kind, Class = r.Class })],
            DefaultClass = type.DefaultClass,
            Modules = type.Modules.Count == 0 ? null : [.. type.Modules.Select(m => new LogTypeModuleEntity
            {
                Name = m.Name,
                Kinds = [.. m.Kinds.Where(k => k.ReadsFiles).Select(k => new LogTypeKindEntity { Name = k.Name, Mask = k.Mask, Parsing = k.Parsing })],
                ContainerKinds = m.Kinds.Any(k => k.ReadsContainer)
                    ? [.. m.Kinds.Where(k => k.ReadsContainer).Select(k => new LogTypeKindEntity { Name = k.Name, Parsing = k.Parsing })]
                    : null,
                SystemLogKind = m.Kinds.FirstOrDefault(k => k.ReadsSystemLog)?.Name,
                DefaultContainer = m.DefaultContainer is { } container
                    ? new LogDefaultContainerEntity { Name = container.Name, Prefix = container.Prefix, EnteredTicks = container.EnteredAt.Ticks }
                    : null,
                Folder = m.Folder,
            })],
            Parsings = type.Parsings.Count == 0 ? null : [.. type.Parsings.Select(p => new LogParsingEntity { Name = p.Name, StartPattern = p.StartPattern, Vrl = p.Vrl })],
            SwitchedOffKinds = type.SwitchedOffKinds.Count == 0 ? null : [.. type.SwitchedOffKinds.Select(k => new LogSwitchedOffKindEntity { Module = k.Module, Kind = k.Kind })],
            Revision = type.Revision,
        };

        internal static LogProductType FromEntity(LogProductTypeEntity entity) => new()
        {
            Name = entity.Name,
            Description = entity.Description,
            Sources = [.. (entity.Sources ?? []).Where(s => s is not null).Select(FromEntity)],
            ParsingRules = [.. (entity.ParsingRules ?? []).Where(r => r is not null).Select(FromEntity)],
            MaskingRules = [.. (entity.MaskingRules ?? []).Where(r => r is not null).Select(FromEntity)],
            ClassRoutes = [.. (entity.ClassRoutes ?? []).Where(r => r is not null).Select(r => new LogClassRoute(r.Module, r.Kind, r.Class))],
            DefaultClass = entity.DefaultClass,
            Modules = [.. (entity.Modules ?? []).Where(m => m is not null).Select(m => new LogTypeModule
            {
                Name = m.Name,
                // The file categories, then the container category and the system log's (stored apart, LogTypeModuleEntity).
                Kinds = [.. (m.Kinds ?? []).Where(k => k is not null).Select(k => new LogTypeKind { Name = k.Name, Mask = k.Mask, Parsing = k.Parsing }),
                         .. (m.ContainerKinds ?? []).Where(k => k is not null)
                             .Select(k => new LogTypeKind { Name = k.Name, Parsing = k.Parsing, ReadsFrom = LogKindReadsFrom.Container }),
                         .. m.SystemLogKind is { } system ? [new LogTypeKind { Name = system, ReadsFrom = LogKindReadsFrom.SystemLog }] : Array.Empty<LogTypeKind>()],
                DefaultContainer = m.DefaultContainer is { } container
                    ? new LogDefaultContainer { Name = container.Name, Prefix = container.Prefix, EnteredAt = new DateTime(container.EnteredTicks, DateTimeKind.Utc) }
                    : null,
                Folder = m.Folder,
            })],
            Parsings = [.. (entity.Parsings ?? []).Where(p => p is not null).Select(p => new LogParsing { Name = p.Name, StartPattern = p.StartPattern, Vrl = p.Vrl })],
            SwitchedOffKinds = [.. (entity.SwitchedOffKinds ?? []).Where(k => k is not null).Select(k => new LogSwitchedOffKind { Module = k.Module, Kind = k.Kind })],
            Revision = entity.Revision,
        };

        internal static LogMaskingRuleEntity ToEntity(LogMaskingRule rule) => new()
        {
            Id = rule.Id,
            Kind = (byte)rule.Kind,
            Tags = rule.Tags?.ToList(),
            Keys = rule.Keys?.ToList(),
            Pattern = rule.Pattern,
            Replacement = rule.Replacement,
        };

        internal static LogMaskingRule FromEntity(LogMaskingRuleEntity entity) => new()
        {
            Id = entity.Id,
            Kind = (LogMaskingKind)entity.Kind,
            Tags = entity.Tags,
            Keys = entity.Keys,
            Pattern = entity.Pattern,
            Replacement = entity.Replacement,
        };


        private static LogNameEntity ToEntity(LogNameEntry name) => new()
        {
            Name = name.Name,
            Tenant = name.Tenant?.ToString(),
            Origin = (byte)name.Origin,
            AddedTicks = name.AddedAt.Ticks,
            AddedBy = name.AddedBy,
        };

        private static LogNameEntry FromEntity(LogNameEntity entity) =>
            new(entity.Name, LogTenant.TryParse(entity.Tenant, out var tenant) ? tenant : null, (LogNameOrigin)entity.Origin,
                new DateTime(entity.AddedTicks, DateTimeKind.Utc), entity.AddedBy);

        private static LogSourceEntity ToEntity(LogSource source) => new()
        {
            Id = source.Id,
            Kind = (byte)source.Kind,
            Origin = (byte)source.Origin,
            Enabled = source.Enabled,
            Module = source.Module,
            LogKind = source.LogKind,
            Path = source.Path,
            Include = source.Include?.ToList(),
            Exclude = source.Exclude?.ToList(),
            DeleteUploaded = source.DeleteUploaded,
            FingerprintLines = source.FingerprintLines,
            SkipHeaderLines = source.SkipHeaderLines,
            Channels = source.Channels?.ToList(),
            EventFilter = source.EventFilter,
            Units = source.Units?.ToList(),
            IncludeNames = source.IncludeNames?.ToList(),
            ExcludeNames = source.ExcludeNames?.ToList(),
            IncludeImages = source.IncludeImages?.ToList(),
            ExcludeImages = source.ExcludeImages?.ToList(),
            IncludeLabels = source.IncludeLabels?.ToList(),
            ExcludeLabels = source.ExcludeLabels?.ToList(),
        };

        private static LogSource FromEntity(LogSourceEntity entity) => new()
        {
            Id = entity.Id,
            Kind = (LogSourceKind)entity.Kind,
            Origin = (LogSourceOrigin)entity.Origin,
            Enabled = entity.Enabled,
            Module = entity.Module,
            LogKind = entity.LogKind,
            Path = entity.Path,
            Include = entity.Include,
            Exclude = entity.Exclude,
            DeleteUploaded = entity.DeleteUploaded,
            FingerprintLines = entity.FingerprintLines,
            SkipHeaderLines = entity.SkipHeaderLines,
            Channels = entity.Channels,
            EventFilter = entity.EventFilter,
            Units = entity.Units,
            IncludeNames = entity.IncludeNames,
            ExcludeNames = entity.ExcludeNames,
            IncludeImages = entity.IncludeImages,
            ExcludeImages = entity.ExcludeImages,
            IncludeLabels = entity.IncludeLabels,
            ExcludeLabels = entity.ExcludeLabels,
        };

        private static LogParsingRuleEntity ToEntity(LogParsingRule rule) => new()
        {
            Id = rule.Id,
            Module = rule.Module,
            Kind = rule.Kind,
            Steps = [.. rule.Steps.Select(s => new LogRuleStepEntity
            {
                Kind = (byte)s.Kind,
                Parser = (byte)s.Parser,
                Field = s.Field,
                Source = s.Source,
                Value = s.Value,
                Pattern = s.Pattern,
                Format = s.Format,
                To = s.To,
                Values = s.Values?.ToList(),
                Table = s.Table?.ToDictionary(p => p.Key, p => p.Value),
            })],
        };

        private static LogParsingRule FromEntity(LogParsingRuleEntity entity) => new()
        {
            Id = entity.Id,
            Module = entity.Module ?? "*",
            Kind = entity.Kind ?? "*",
            Steps = [.. (entity.Steps ?? []).Where(s => s is not null).Select(s => new LogRuleStep
            {
                Kind = (LogRuleStepKind)s.Kind,
                Parser = (LogParser)s.Parser,
                Field = s.Field,
                Source = s.Source,
                Value = s.Value,
                Pattern = s.Pattern,
                Format = s.Format,
                To = s.To,
                Values = s.Values,
                Table = s.Table is null ? null : new Dictionary<string, string>(s.Table, StringComparer.Ordinal),
            })],
        };
    }
}
