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
            Revision = entity.Revision,
        };

        internal static LogProductTypeEntity ToEntity(LogProductType type) => new()
        {
            Name = type.Name,
            Description = type.Description,
            Sources = [.. type.Sources.Select(ToEntity)],
            ParsingRules = [.. type.ParsingRules.Select(ToEntity)],
            MaskingRules = [.. type.MaskingRules.Select(ToEntity)],
            ClassRoutes = [.. type.ClassRoutes.Select(r => new LogClassRouteEntity { Application = r.Application, Log = r.Log, Class = r.Class })],
            DefaultClass = type.DefaultClass,
            Revision = type.Revision,
        };

        internal static LogProductType FromEntity(LogProductTypeEntity entity) => new()
        {
            Name = entity.Name,
            Description = entity.Description,
            Sources = [.. (entity.Sources ?? []).Where(s => s is not null).Select(FromEntity)],
            ParsingRules = [.. (entity.ParsingRules ?? []).Where(r => r is not null).Select(FromEntity)],
            MaskingRules = [.. (entity.MaskingRules ?? []).Where(r => r is not null).Select(FromEntity)],
            ClassRoutes = [.. (entity.ClassRoutes ?? []).Where(r => r is not null).Select(r => new LogClassRoute(r.Application, r.Log, r.Class))],
            DefaultClass = entity.DefaultClass,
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
            Application = source.Application,
            Log = source.Log,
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
            Application = entity.Application,
            Log = entity.Log,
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
            Application = rule.Application,
            Log = rule.Log,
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
            Application = entity.Application ?? "*",
            Log = entity.Log ?? "*",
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
