using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.LogsQl;
using HSMServer.Core.ProductLogs.Vrl;

namespace HSMServer.Model.ManagementApi.LogCatalog
{
    /// <summary>
    /// The log catalog of one product (#2042), a pure function of the log model's view of it, its product type, the store
    /// setting, the query addresses and the observed stream inventory. It reads only what is safe for every viewer of the
    /// product (decision D7): names, tenants, store addresses for reading, classes and field names. It never reads a
    /// write address, a login, a secret, a source path, a mask, a pattern or the text of a rule. The saved queries of the
    /// type (#2043) are given as the administrator wrote them: they are for every reader of the type's products.
    /// </summary>
    public static class LogCatalogBuilder
    {
        public const string Api = "victorialogs";
        public const string Language = "logsql";

        // The time range a link of a saved query opens with.
        public static readonly TimeSpan LinkRange = TimeSpan.FromHours(1);

        // The fields VictoriaLogs gives every line.
        public static readonly IReadOnlyList<string> StoreFields = ["_time", "_msg", "_stream", "_stream_id"];

        // The fields the host configuration sets on lines that were cut, re-timed or failed a rule (its guard and the
        // masking and parsing stages; HostConfigurationComposer).
        public static readonly IReadOnlyList<string> MarkerFields =
            [LogVrlOptions.DefaultMaskingFailedField, LogVrlOptions.DefaultFailureField, "time_adjusted", "original_time", "truncated", "original_bytes", "parse_skipped"];

        // The stamped fields besides the name field, which is the store's (product, or an existing store's own).
        private static readonly IReadOnlyList<string> StampedBesidesName = ["product_type", "host", "application", "log"];


        /// <summary>
        /// One product's catalog. <paramref name="typeUnreadable"/>: the product has a type whose stored row cannot be
        /// read; the answer is then partial (its rules are missing) and says so in <c>unreadableRows</c>. The same for
        /// <paramref name="queriesUnreadable"/>, the row of the type's saved queries (<paramref name="queries"/>, null when it
        /// has none).
        /// </summary>
        public static ProductLogCatalogDto Build(ProductLogsView view, LogProductType type, bool typeUnreadable, LogStoreOptions store,
            ILogQueryAddresses addresses, LogStreamInventory.Snapshot observed, LogTypeQueries queries = null, bool queriesUnreadable = false)
        {
            ArgumentNullException.ThrowIfNull(view);
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(addresses);

            observed ??= LogStreamInventory.Snapshot.Empty;

            var model = view.Model;
            var names = NamesOf(view);
            var defaultClass = type?.DefaultClass ?? store.DefaultClass;
            var stores = store.IsOn ? StoresOf(names, store, addresses, observed) : [];

            var unreadable = view.UnreadableRows.ToList();

            if (typeUnreadable && model.ProductType is { } typeName && !unreadable.Contains(ProductLogsService.TypeRowKey(typeName)))
                unreadable.Add(ProductLogsService.TypeRowKey(typeName));

            if (queriesUnreadable && model.ProductType is { } queriesType && !unreadable.Contains(ProductLogsService.TypeQueriesRowKey(queriesType)))
                unreadable.Add(ProductLogsService.TypeQueriesRowKey(queriesType));

            var savedQueries = model.ProductType is null || queriesUnreadable
                ? []
                : SavedQueriesOf(queries, names, store, addresses);

            var (logs, skipped) = LogsOf(view, type, defaultClass, names, observed);

            return new ProductLogCatalogDto
            {
                ProductId = view.ProductId,
                ProductName = view.ProductName,
                ProductType = model.ProductType,
                LogsInUse = model.HasLogs,
                Tenant = view.Tenant.ToString(),
                Names = [.. names.Select(n => new LogCatalogNameDto { Name = n.Name, Tenant = n.Tenant.ToString() })],
                Stores = stores,
                ClassRoutes = [.. (type?.ClassRoutes ?? []).Select(r => new LogCatalogClassRouteDto { Application = r.Application, Log = r.Log, Class = r.Class })],
                DefaultClass = defaultClass,
                Logs = logs,
                ObservedSkipped = skipped,
                Fields = FieldsOf(type, stores),
                SavedQueries = savedQueries,
                RulesRevision = type?.Revision,
                UnreadableRows = unreadable,
            };
        }

        /// <summary>The envelope around a page of catalogs: the guide and the state of the store.</summary>
        public static LogCatalogDto Page(List<ProductLogCatalogDto> items, int page, int pageSize, int totalCount, int totalPages,
            LogStoreOptions store, ILogQueryAddresses addresses, LogStreamInventory.Snapshot observed) => new()
        {
            ReadPath = addresses.ReadPath,
            StoreConfigured = store.IsOn,
            ObservedAt = observed?.ObservedAt,
            GuideVersion = LogCatalogGuide.Version,
            Guide = LogCatalogGuide.ToDtos(),
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = totalPages,
        };


        // The own name in the product's tenant first, then every other (name, tenant), each once, ordered.
        private static List<(string Name, LogTenant Tenant)> NamesOf(ProductLogsView view)
        {
            var own = (view.ProductName, view.Tenant);
            var others = view.Model.Names
                .Select(n => (n.Name, Tenant: n.Tenant ?? view.Tenant))
                .Where(n => n != own)
                .Distinct()
                .OrderBy(n => n.Name, StringComparer.Ordinal)
                .ThenBy(n => n.Tenant.AccountId)
                .ThenBy(n => n.Tenant.ProjectId);

            return [own, .. others];
        }

        // One store per (class, tenant) of every tenant holding one of the names, with only that tenant's names in its
        // filter. Tenants in the order of the names (the product's own first), classes in the order of the settings.
        private static List<LogCatalogStoreDto> StoresOf(IReadOnlyList<(string Name, LogTenant Tenant)> names, LogStoreOptions store,
            ILogQueryAddresses addresses, LogStreamInventory.Snapshot observed)
        {
            var result = new List<LogCatalogStoreDto>();

            foreach (var tenant in names.Select(n => n.Tenant).Distinct())
            {
                var inTenant = names.Where(n => n.Tenant == tenant).Select(n => n.Name).ToList();

                foreach (var target in store.TargetsOf(tenant.AccountId, tenant.ProjectId))
                {
                    var address = addresses.Of(target);
                    var streams = observed?.TargetOf(target.ClassName, tenant);

                    result.Add(new LogCatalogStoreDto
                    {
                        Class = target.ClassName,
                        Tenant = tenant.ToString(),
                        RetentionDays = target.Retention is { } retention ? Math.Round(retention.TotalDays, 3) : null,
                        Query = new LogCatalogQueryDto
                        {
                            Via = address.Via,
                            Url = address.Url,
                            Ui = address.Ui,
                            Api = Api,
                            Language = Language,
                            Auth = address.Auth,
                            Headers = new LogCatalogTenantHeadersDto { AccountId = tenant.AccountId.ToString(), ProjectId = tenant.ProjectId.ToString() },
                            Unavailable = address.Unavailable,
                        },
                        NameField = target.NameField,
                        StreamFields = [.. target.StreamFields],
                        Filter = LogsQlFilter.NameFilter(target.NameField, target.StreamFields, inTenant),
                        ObservedAt = streams?.ObservedAt,
                        ObservedTruncated = streams?.Truncated ?? false,
                        ObservedUnavailable = streams?.Unavailable,
                    });
                }
            }

            return result;
        }

        // The type's saved queries, each with one link per store of the product in the order of the stores: the query limited
        // to the product's lines in that store (the store's filter, then the query's part before its first pipe in
        // parentheses: LogsQlFilter.ScopeQuery), and vmui of the bundled store with it through the read gate, over the last
        // hour (null for any other store, read at its own address under its own access). A query that cannot be limited
        // safely is given as written and labelled "type": the gate still limits it to the reader's names, not the product.
        private static List<LogCatalogSavedQueryDto> SavedQueriesOf(LogTypeQueries queries, IReadOnlyList<(string Name, LogTenant Tenant)> names,
            LogStoreOptions store, ILogQueryAddresses addresses)
        {
            var result = new List<LogCatalogSavedQueryDto>();

            foreach (var query in queries?.Queries ?? [])
            {
                var links = new List<LogCatalogQueryLinkDto>();

                if (store.IsOn)
                    foreach (var tenant in names.Select(n => n.Tenant).Distinct())
                    {
                        var inTenant = names.Where(n => n.Tenant == tenant).Select(n => n.Name).ToList();

                        foreach (var target in store.TargetsOf(tenant.AccountId, tenant.ProjectId))
                        {
                            var scoped = LogsQlFilter.ScopeQuery(LogsQlFilter.NameFilter(target.NameField, target.StreamFields, inTenant), query.Query);
                            var text = scoped ?? query.Query;
                            string url = null;

                            if (target.IsBundled && addresses.Of(target) is { Via: "gate", Ui: { Length: > 0 } ui } && !string.IsNullOrEmpty(text))
                                url = HSMServer.LogStore.LogsUiLinks.BuildAt(ui, text, tenant, null, LinkRange);

                            links.Add(new LogCatalogQueryLinkDto
                            {
                                Class = target.ClassName,
                                Tenant = tenant.ToString(),
                                Query = text,
                                Scope = scoped is null ? LogCatalogQueryLinkDto.TypeScope : LogCatalogQueryLinkDto.ProductScope,
                                Url = url,
                            });
                        }
                    }

                result.Add(new LogCatalogSavedQueryDto
                {
                    Name = query.Name,
                    Description = query.Description,
                    Language = query.Language,
                    Query = query.Query,
                    Links = links,
                });
            }

            return result;
        }

        // The declared logs (sources in effect that name an exact application and log: the hosts stamp them on the own
        // name in the product's tenant) merged with the observed ones of every name. Observed names that are not plain
        // are counted, never shown.
        private static (List<LogCatalogLogDto> Logs, int Skipped) LogsOf(ProductLogsView view, LogProductType type, string defaultClass,
            IReadOnlyList<(string Name, LogTenant Tenant)> names, LogStreamInventory.Snapshot observed)
        {
            var logs = new Dictionary<(string Application, string Log, string Class, LogTenant Tenant), (bool Declared, bool Observed, long Lines)>();

            foreach (var effective in view.EffectiveSources)
            {
                var source = effective.Source;

                if (!source.Enabled || string.IsNullOrEmpty(source.Application) || string.IsNullOrEmpty(source.Log))
                    continue;

                var storageClass = LogClassRoutes.ClassOf(type, source.Application, source.Log, defaultClass);

                logs[(source.Application, source.Log, storageClass, view.Tenant)] = (true, false, 0);
            }

            var skipped = 0;

            foreach (var (name, tenant) in names)
                foreach (var log in observed.Of(tenant, name))
                {
                    if (!IsPlain(log.Application) || !IsPlain(log.Log))
                    {
                        skipped++;
                        continue;
                    }

                    var key = (log.Application, log.Log, log.Class, log.Tenant);
                    var known = logs.GetValueOrDefault(key);

                    logs[key] = (known.Declared, true, known.Lines + log.Lines);
                }

            var result = logs
                .Select(p => new LogCatalogLogDto
                {
                    Application = p.Key.Application,
                    Log = p.Key.Log,
                    Class = p.Key.Class,
                    Tenant = p.Key.Tenant.ToString(),
                    Declared = p.Value.Declared,
                    Observed = p.Value.Observed,
                    Lines = p.Value.Lines,
                })
                .OrderBy(l => l.Application, StringComparer.Ordinal)
                .ThenBy(l => l.Log, StringComparer.Ordinal)
                .ThenBy(l => l.Class, StringComparer.Ordinal)
                .ThenBy(l => l.Tenant, StringComparer.Ordinal)
                .ToList();

            return (result, skipped);
        }

        private static bool IsPlain(string name) => name is not null && ProductLogsValidator.ApplicationNameRegex().IsMatch(name);

        private static LogCatalogFieldsDto FieldsOf(LogProductType type, IReadOnlyList<LogCatalogStoreDto> stores)
        {
            var nameFields = stores.Select(s => s.NameField).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

            if (nameFields.Count == 0)
                nameFields.Add(LogStoreOptions.BundledNameField);

            var parsed = new List<LogCatalogParsedFieldDto>();
            var dynamic = new List<LogCatalogDynamicFieldsDto>();

            foreach (var rule in type?.ParsingRules ?? [])
            {
                var produced = new List<(string Name, string Step)>();

                foreach (var step in rule.Steps ?? [])
                {
                    if (step is null)
                        continue;

                    switch (step.Kind)
                    {
                        case LogRuleStepKind.Parse when step.Parser == LogParser.Regex:
                            foreach (var group in ProductLogsValidator.NamedGroupsOf(step.Pattern))
                                Produce(produced, group, "regex");
                            break;

                        case LogRuleStepKind.Parse:
                            var parser = ParserName(step.Parser);

                            if (!dynamic.Any(d => d.Application == rule.Application && d.Log == rule.Log && d.Parser == parser))
                                dynamic.Add(new LogCatalogDynamicFieldsDto { Application = rule.Application, Log = rule.Log, Parser = parser });
                            break;

                        case LogRuleStepKind.Set when step.Field is not null:
                            Produce(produced, step.Field, "set");
                            break;

                        case LogRuleStepKind.Rename when step.Field is not null:
                            produced.RemoveAll(p => p.Name == step.Source);
                            Produce(produced, step.Field, "rename");
                            break;

                        case LogRuleStepKind.Convert when step.Field is not null:
                            Produce(produced, step.Field, "convert");
                            break;
                    }
                }

                parsed.AddRange(produced.Select(p => new LogCatalogParsedFieldDto { Name = p.Name, Application = rule.Application, Log = rule.Log, Step = p.Step }));
            }

            return new LogCatalogFieldsDto
            {
                Store = [.. StoreFields],
                Stamped = [.. nameFields, .. StampedBesidesName],
                Markers = [.. MarkerFields],
                Parsed = parsed,
                Dynamic = dynamic,
            };
        }

        // A field a step produces; a later step producing the same field names the step that left it.
        private static void Produce(List<(string Name, string Step)> produced, string name, string step)
        {
            produced.RemoveAll(p => p.Name == name);
            produced.Add((name, step));
        }

        private static string ParserName(LogParser parser) => parser switch
        {
            LogParser.Json => "json",
            LogParser.Logfmt => "logfmt",
            LogParser.KeyValue => "keyValue",
            _ => "regex",
        };
    }
}
