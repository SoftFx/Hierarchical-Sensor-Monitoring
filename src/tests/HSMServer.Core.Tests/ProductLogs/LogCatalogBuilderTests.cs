using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Model.ManagementApi.LogCatalog;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // The log catalog of one product (#2042), as a pure function of the model's view, the type, the store, the query
    // addresses and the observed inventory: what readers are told, and what they are never told.
    public class LogCatalogBuilderTests
    {
        internal static readonly Guid ProductId = new("20420000-0000-4000-8000-000000000001");

        internal static readonly DateTime ObservedAt = new(2026, 12, 5, 11, 0, 0, DateTimeKind.Utc);

        internal const string WriteHost = "write.logs.example.com";
        internal const string WriteUser = "writer-of-short";
        internal const string WriteSecret = "short-write-secret-file";
        internal const string ReadUser = "hsm-reader";
        internal const string ReadSecret = "short-read-secret-file";
        internal const string SourcePath = "/srv/billing-gateway/logs";
        internal const string SourceMask = "*.secretmask";
        internal const string MaskingPattern = @"(pass)word=\S+";
        internal const string ParsingPattern = @"^(?P<level>[A-Z]+) \[(?<thread>[^\]]+)\]";


        internal static LogStoreTarget Existing(string storageClass, uint account, string queryUrl = null, string uiUrl = null,
            TimeSpan? retention = null, string nameField = "product", params string[] streamFields) => new()
        {
            ClassName = storageClass,
            WriteUri = new Uri($"https://{WriteHost}/{storageClass}"),
            Write = new LogStoreLogin(WriteUser, WriteSecret),
            AccountId = account,
            ProjectId = 0,
            StreamFields = streamFields.Length > 0 ? streamFields : ["product", "host", "application", "log"],
            NameField = nameField,
            ReadUri = new Uri($"http://vl-{storageClass}.internal:9428"),
            Read = new LogStoreLogin(ReadUser, ReadSecret),
            QueryUri = queryUrl is null ? null : new Uri(queryUrl),
            UiUri = uiUrl is null ? null : new Uri(uiUrl),
            IsBundled = false,
            Retention = retention ?? TimeSpan.FromDays(60),
        };

        internal static LogStoreOptions ExistingStore(params LogStoreTarget[] targets) =>
            new() { Mode = LogStoreMode.Existing, Targets = targets };

        internal static LogStoreOptions StandardStore() => ExistingStore(
            Existing("short", 0, "https://logs.example.com/short", "https://logs.example.com/short/select/vmui", TimeSpan.FromDays(60)),
            Existing("long", 0, "https://logs.example.com/long", null, TimeSpan.FromDays(365)),
            Existing("short", 7, "https://logs.example.com/short", null, TimeSpan.FromDays(60)));

        internal static LogStoreOptions BundledStore()
        {
            LogStoreTarget At(string name) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                Write = new LogStoreLogin("tenant-0-0", $"logs-{name}-0-0"),
                AccountId = 0,
                ProjectId = 0,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
                Retention = TimeSpan.FromDays(name == "short" ? 60 : 365),
            };

            return new() { Mode = LogStoreMode.Bundled, Targets = [At("short"), At("long")] };
        }

        internal static LogProductType StandardType() => new()
        {
            Name = "gateway",
            Revision = 4,
            Sources = [],
            MaskingRules = [new LogMaskingRule { Id = "mask-1", Kind = LogMaskingKind.Regex, Pattern = MaskingPattern, Replacement = "${1}word=***" }],
            ParsingRules =
            [
                new LogParsingRule
                {
                    Id = "rule-1",
                    Application = "gateway*",
                    Log = "*",
                    Steps =
                    [
                        new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Regex, Pattern = ParsingPattern },
                        new LogRuleStep { Kind = LogRuleStepKind.Set, Field = "env", Value = "prod" },
                        new LogRuleStep { Kind = LogRuleStepKind.Rename, Source = "thread", Field = "worker" },
                        new LogRuleStep { Kind = LogRuleStepKind.Convert, Field = "level", To = "lower" },
                        new LogRuleStep { Kind = LogRuleStepKind.Timestamp, Source = "time", Format = "%Y" },
                        new LogRuleStep { Kind = LogRuleStepKind.Drop, Field = "level", Values = ["debug"] },
                    ],
                },
                new LogParsingRule
                {
                    Id = "rule-2",
                    Application = "api",
                    Log = "json?",
                    Steps = [new LogRuleStep { Kind = LogRuleStepKind.Parse, Parser = LogParser.Json }],
                },
            ],
            ClassRoutes = [new LogClassRoute("gateway*", "audit", "long")],
        };

        internal static ProductLogsView StandardView(LogProductType type = null, IReadOnlyList<string> unreadable = null)
        {
            type ??= StandardType();

            var model = new HSMServer.Core.ProductLogs.ProductLogs
            {
                ProductId = ProductId,
                ProductType = type.Name,
                LastSeenOwnName = "billing",
                Names =
                [
                    new LogNameEntry("billing-old", null, LogNameOrigin.FormerName, ObservedAt, "admin"),
                    new LogNameEntry("billing", new LogTenant(7, 0), LogNameOrigin.FormerTenant, ObservedAt, "admin"),
                ],
                Sources =
                [
                    new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Application = "gateway", Log = "fix", Path = SourcePath, Include = [SourceMask] },
                    new LogSource { Id = "audit", Kind = LogSourceKind.Folder, Application = "gateway", Log = "audit", Path = SourcePath, Include = ["audit.log"] },
                    new LogSource { Id = "units", Kind = LogSourceKind.Journal, Application = "api", Log = "journal", Units = ["api.service"] },
                    new LogSource { Id = "off", Kind = LogSourceKind.Journal, Application = "api", Log = "disabled", Units = ["x.service"], Enabled = false },
                ],
                Revision = 3,
            };

            var effective = new List<EffectiveLogSource>
            {
                new(new LogSource { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention }, false, true),
                new(new LogSource { Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention }, false, true),
            };
            effective.AddRange(model.Sources.Select(s => new EffectiveLogSource(s, false, false)));

            return new ProductLogsView(ProductId, "billing", new LogTenant(0, 0), model, effective) { UnreadableRows = unreadable ?? [] };
        }

        internal static LogStreamInventory.Snapshot StandardObserved()
        {
            var t0 = new LogTenant(0, 0);
            var t7 = new LogTenant(7, 0);

            return new LogStreamInventory.Snapshot(ObservedAt,
            [
                new ObservedTarget("short", t0, ObservedAt, null, false,
                [
                    new ObservedLog("short", t0, "billing", "gateway", "fix", 120),
                    new ObservedLog("short", t0, "billing", "gateway", "main", 30),
                    new ObservedLog("short", t0, "billing", "bad name", "fix", 1),
                    new ObservedLog("short", t0, "billing", "", "", 2),
                    new ObservedLog("short", t0, "billing-old", "gateway", "fix", 5),
                    new ObservedLog("short", t0, "someone-else", "gateway", "fix", 999),
                ]),
                new ObservedTarget("long", t0, ObservedAt, null, false,
                [
                    new ObservedLog("long", t0, "billing", "gateway", "audit", 4),
                ]),
                new ObservedTarget("short", t7, ObservedAt, null, false,
                [
                    new ObservedLog("short", t7, "billing", "legacy", "main", 50),
                ]),
            ]);
        }

        internal static LogTypeQueries StandardQueries() => new("gateway",
        [
            new LogSavedQuery { Id = "query-1", Name = "Errors", Description = "Errors of any log", Language = "logsql", Query = "level:error" },
            new LogSavedQuery { Id = "fills", Name = "Fills by venue", Language = "logsql", Query = "msg:\"order filled\" | stats by (venue) count() fills" },
        ], 2);

        internal static ProductLogCatalogDto Standard(LogStoreOptions store = null, ILogQueryAddresses addresses = null)
        {
            store ??= StandardStore();

            return LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, addresses ?? new StoreQueryAddresses(store), StandardObserved(),
                StandardQueries());
        }

        internal static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));


        // === Stores ===

        [Fact]
        public void OneStorePerClassAndTenant_WithOnlyThatTenantsNames()
        {
            var catalog = Standard();

            Assert.Equal(["short 0:0", "long 0:0", "short 7:0"], catalog.Stores.Select(s => $"{s.Class} {s.Tenant}"));

            Assert.Equal("{product in (\"billing\",\"billing-old\")}", catalog.Stores[0].Filter);
            Assert.Equal("{product in (\"billing\",\"billing-old\")}", catalog.Stores[1].Filter);

            // The product's own name kept for the tenant its folder was in before (formerTenant).
            Assert.Equal("{product in (\"billing\")}", catalog.Stores[2].Filter);
            Assert.Equal(("7", "0"), (catalog.Stores[2].Query.Headers.AccountId, catalog.Stores[2].Query.Headers.ProjectId));

            Assert.Equal(["billing 0:0", "billing 7:0", "billing-old 0:0"], catalog.Names.Select(n => $"{n.Name} {n.Tenant}"));
        }

        [Fact]
        public void ATenantTheStoreDoesNotWriteIn_HasNoStore()
        {
            var store = ExistingStore(Existing("short", 0));

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);

            Assert.Equal(["short 0:0"], catalog.Stores.Select(s => $"{s.Class} {s.Tenant}"));
        }

        [Fact]
        public void AnExistingStore_IsQueriedStraight_AtItsQueryAddress_UnderItsOwnAccess()
        {
            var shortStore = Standard().Stores[0];

            Assert.Equal("store", shortStore.Query.Via);
            Assert.Equal("https://logs.example.com/short", shortStore.Query.Url);
            Assert.Equal("https://logs.example.com/short/select/vmui", shortStore.Query.Ui);
            Assert.Equal("storeLogin", shortStore.Query.Auth);
            Assert.Equal("victorialogs", shortStore.Query.Api);
            Assert.Equal("logsql", shortStore.Query.Language);
            Assert.Null(shortStore.Query.Unavailable);
            Assert.Equal(("0", "0"), (shortStore.Query.Headers.AccountId, shortStore.Query.Headers.ProjectId));
            Assert.Equal(60, shortStore.RetentionDays);
            Assert.Equal(365, Standard().Stores[1].RetentionDays);
            Assert.Equal("product", shortStore.NameField);
            Assert.Equal(["product", "host", "application", "log"], shortStore.StreamFields);
        }

        [Fact]
        public void AnExistingStoreWithoutAPublishedAddress_CannotBeQueried_AndNeitherItsReadNorWriteAddressIsShown()
        {
            var store = ExistingStore(Existing("short", 0));

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);
            var query = catalog.Stores[0].Query;

            Assert.Equal(("store", "storeLogin"), (query.Via, query.Auth));
            Assert.Null(query.Url);
            Assert.Null(query.Ui);
            Assert.Equal(StoreQueryAddresses.NoReadAddressUnavailable, query.Unavailable);
            Assert.DoesNotContain("vl-short.internal", Json(catalog));
            Assert.DoesNotContain(WriteHost, Json(catalog));
        }

        [Fact]
        public void TheBundledStore_CannotBeQueriedFromOutside_ExceptThroughTheReadGate()
        {
            var store = BundledStore();
            var addresses = new StoreQueryAddresses(store);

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, addresses, null);

            Assert.Equal(["short 0:0", "long 0:0"], catalog.Stores.Select(s => $"{s.Class} {s.Tenant}"));
            Assert.All(catalog.Stores, s =>
            {
                Assert.Equal("none", s.Query.Via);
                Assert.Null(s.Query.Url);
                Assert.Null(s.Query.Ui);
                Assert.Equal("none", s.Query.Auth);
                Assert.Equal("read only through HSM's read gate", s.Query.Unavailable);
                Assert.Equal("0", s.Query.Headers.AccountId);
            });
            Assert.Equal("none", addresses.ReadPath);
            Assert.Equal("store", new StoreQueryAddresses(StandardStore()).ReadPath);
            Assert.Equal("off", new StoreQueryAddresses(LogStoreOptions.Off).ReadPath);
        }

        [Fact]
        public void TheStoreOff_GivesNoStore_ButTheNamesAndTheDeclaredLogs()
        {
            var store = LogStoreOptions.Off;

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);
            var page = LogCatalogBuilder.Page([catalog], 1, 50, 1, 1, store, new StoreQueryAddresses(store), null);

            Assert.Empty(catalog.Stores);
            Assert.Equal(3, catalog.Names.Count);
            Assert.Null(catalog.DefaultClass);
            Assert.Contains(catalog.Logs, l => l.Application == "gateway" && l.Log == "audit" && l.Class == "long" && l.Declared);
            Assert.Contains(catalog.Logs, l => l.Application == "gateway" && l.Log == "fix" && l.Class == null && l.Declared);
            Assert.Equal("product", catalog.Fields.Stamped[0]);
            Assert.False(page.StoreConfigured);
            Assert.Equal("off", page.ReadPath);
            Assert.Null(page.ObservedAt);
        }


        // === Classes and logs ===

        [Fact]
        public void TheClassOfADeclaredLog_IsTheRoute_ThenTheTypesDefault_ThenTheStores()
        {
            var store = StandardStore();
            var routed = StandardType();
            var withDefault = routed with { DefaultClass = "long", ClassRoutes = [new LogClassRoute("gateway", "fix", "short")] };

            var byRoute = LogCatalogBuilder.Build(StandardView(routed), routed, false, store, new StoreQueryAddresses(store), null);
            var byTypeDefault = LogCatalogBuilder.Build(StandardView(withDefault), withDefault, false, store, new StoreQueryAddresses(store), null);

            string ClassOf(ProductLogCatalogDto catalog, string application, string log) =>
                catalog.Logs.Single(l => l.Application == application && l.Log == log && l.Declared).Class;

            Assert.Equal("long", ClassOf(byRoute, "gateway", "audit"));
            Assert.Equal("short", ClassOf(byRoute, "gateway", "fix"));
            Assert.Equal("short", byRoute.DefaultClass);

            Assert.Equal("short", ClassOf(byTypeDefault, "gateway", "fix"));
            Assert.Equal("long", ClassOf(byTypeDefault, "gateway", "audit"));
            Assert.Equal("long", ClassOf(byTypeDefault, "api", "journal"));
            Assert.Equal("long", byTypeDefault.DefaultClass);

            Assert.Equal([("gateway*", "audit", "long")], byRoute.ClassRoutes.Select(r => (r.Application, r.Log, r.Class)));
        }

        [Fact]
        public void TheConventionalRootAndUnnamedContainers_DeclareNothing_NorDoesADisabledSource()
        {
            var catalog = Standard();

            Assert.Equal(["api journal", "gateway audit", "gateway fix"],
                catalog.Logs.Where(l => l.Declared).Select(l => $"{l.Application} {l.Log}").Order(StringComparer.Ordinal));
            Assert.DoesNotContain(catalog.Logs, l => l.Log == "disabled");
        }

        [Fact]
        public void TheObservedLogs_AreMergedWithTheDeclared_AndUnsafeNamesAreCountedNotShown()
        {
            var catalog = Standard();

            var fix = catalog.Logs.Single(l => l.Application == "gateway" && l.Log == "fix" && l.Tenant == "0:0");
            Assert.True(fix.Declared);
            Assert.True(fix.Observed);
            Assert.Equal(125, fix.Lines);
            Assert.Equal("short", fix.Class);

            var main = catalog.Logs.Single(l => l.Log == "main" && l.Tenant == "0:0");
            Assert.False(main.Declared);
            Assert.True(main.Observed);
            Assert.Equal(30, main.Lines);

            var audit = catalog.Logs.Single(l => l.Log == "audit");
            Assert.True(audit.Declared && audit.Observed);
            Assert.Equal(("long", 4L), (audit.Class, audit.Lines));

            var journal = catalog.Logs.Single(l => l.Log == "journal");
            Assert.True(journal.Declared);
            Assert.False(journal.Observed);
            Assert.Equal(0, journal.Lines);

            // The former tenant's lines are found under the own name there.
            Assert.Contains(catalog.Logs, l => l.Application == "legacy" && l.Tenant == "7:0" && l.Observed && l.Lines == 50);

            // Another product's lines are never counted, and names that are not plain never shown.
            Assert.DoesNotContain(catalog.Logs, l => l.Lines >= 999);
            Assert.Equal(2, catalog.ObservedSkipped);
            Assert.DoesNotContain("bad name", Json(catalog));
        }


        [Fact]
        public void EachStore_SaysWhenItsStreamsWereRead_AndWhetherThatReadWasCutOffOrImpossible()
        {
            var t0 = new LogTenant(0, 0);
            var observed = new LogStreamInventory.Snapshot(ObservedAt,
            [
                new ObservedTarget("short", t0, ObservedAt, null, true, [new ObservedLog("short", t0, "billing", "gateway", "fix", 1)]),
                new ObservedTarget("long", t0, null, "the stream fields of the tenant lack log", false, []),
            ]);
            var store = StandardStore();

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), observed);

            Assert.Equal((ObservedAt, true, null), (catalog.Stores[0].ObservedAt, catalog.Stores[0].ObservedTruncated, catalog.Stores[0].ObservedUnavailable));
            Assert.Equal((null, false), (catalog.Stores[1].ObservedAt, catalog.Stores[1].ObservedTruncated));
            Assert.Contains("lack log", catalog.Stores[1].ObservedUnavailable);

            // A store the inventory never read.
            Assert.Equal((null, false, null), (catalog.Stores[2].ObservedAt, catalog.Stores[2].ObservedTruncated, catalog.Stores[2].ObservedUnavailable));
        }


        // === Fields ===

        [Fact]
        public void TheFields_NameWhatTheRulesAdd_NeverTheirPatterns()
        {
            var fields = Standard().Fields;

            Assert.Equal(["_time", "_msg", "_stream", "_stream_id"], fields.Store);
            Assert.Equal(["product", "product_type", "host", "application", "log"], fields.Stamped);
            Assert.Contains("hsm_masking_failed", fields.Markers);
            Assert.Contains("truncated", fields.Markers);

            // A regex adds its named groups (both spellings); a rename takes its source away; a later step names the field.
            Assert.Equal([("env", "set"), ("worker", "rename"), ("level", "convert")],
                fields.Parsed.Select(p => (p.Name, p.Step)));
            Assert.All(fields.Parsed, p => Assert.Equal(("gateway*", "*"), (p.Application, p.Log)));

            var dynamic = Assert.Single(fields.Dynamic);
            Assert.Equal(("api", "json?", "json"), (dynamic.Application, dynamic.Log, dynamic.Parser));
        }

        [Fact]
        public void AStoreWithItsOwnNameField_IsTheStampedNameField()
        {
            var store = ExistingStore(Existing("short", 0, nameField: "service", streamFields: ["service", "application", "log"]));

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);

            Assert.Equal("service", catalog.Fields.Stamped[0]);
            Assert.Equal("{service in (\"billing\",\"billing-old\")}", catalog.Stores[0].Filter);
        }

        [Fact]
        public void ANameFieldThatIsNoStreamField_GetsTheFieldFilter()
        {
            var store = ExistingStore(Existing("short", 0, nameField: "service", streamFields: ["host"]));

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);

            Assert.Equal("\"service\":in(\"billing\",\"billing-old\")", catalog.Stores[0].Filter);
        }


        // === Saved queries (#2043) ===

        [Fact]
        public void TheTypesSavedQueries_AreGivenWithoutTheirIds_WithALinkPerStore_AndNoneToAStoreNotBundled()
        {
            var catalog = Standard();

            Assert.Equal(["Errors", "Fills by venue"], catalog.SavedQueries.Select(q => q.Name));
            Assert.Equal(("Errors of any log", "logsql", "level:error"),
                (catalog.SavedQueries[0].Description, catalog.SavedQueries[0].Language, catalog.SavedQueries[0].Query));
            Assert.Null(catalog.SavedQueries[1].Description);
            Assert.All(catalog.SavedQueries, q => Assert.Equal(catalog.Stores.Select(s => $"{s.Class} {s.Tenant}"), q.Links.Select(l => $"{l.Class} {l.Tenant}")));

            // An existing store is read under its own access, at its own address: HSM builds no link to it.
            Assert.All(catalog.SavedQueries.SelectMany(q => q.Links), l => Assert.Null(l.Url));
            Assert.DoesNotContain("query-1", Json(catalog));
        }

        [Fact]
        public void EachLink_CarriesTheSavedQuery_LimitedToTheProductInItsStore_ForEveryStore()
        {
            var catalog = Standard();

            // The text to run on that store as it is: the store's filter, then the query's part before its first pipe in
            // parentheses, so that an 'or' in it cannot pull in another product's lines.
            Assert.Equal(catalog.Stores.Select(s => $"{s.Filter} (level:error)"), catalog.SavedQueries[0].Links.Select(l => l.Query));
            Assert.Equal(catalog.Stores.Select(s => $"{s.Filter} (msg:\"order filled\") | stats by (venue) count() fills"),
                catalog.SavedQueries[1].Links.Select(l => l.Query));
            Assert.All(catalog.SavedQueries.SelectMany(q => q.Links), l => Assert.Equal("product", l.Scope));
        }

        [Fact]
        public void ASavedQueryThatCannotBeLimited_IsGivenAsWritten_AndLabelledTypeWide()
        {
            var store = BundledStore();
            var queries = new LogTypeQueries("gateway",
            [
                new LogSavedQuery { Id = "a", Name = "Commented", Language = "logsql", Query = "error # every error" },
                new LogSavedQuery { Id = "b", Name = "Union", Language = "logsql", Query = "error | union (panic)" },
            ], 1);
            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new LogGateQueryAddresses(store), null, queries);

            Assert.All(catalog.SavedQueries, q => Assert.All(q.Links, l =>
            {
                Assert.Equal("type", l.Scope);
                Assert.Equal(q.Query, l.Query);
                Assert.Contains("query=" + Uri.EscapeDataString(q.Query) + "&", l.Url);
            }));
        }

        [Fact]
        public void TheGuideAndTheDescriptions_SayToPutTheSavedQueryInParentheses_AfterTheStoresFilter()
        {
            var rule = LogCatalogGuide.ToDtos().Single(r => r.Id == "saved-queries").Text;

            Assert.Contains("`links[].query`", rule);
            Assert.Contains("`filter (query)`", rule);
            Assert.Contains("before the first `|`", rule);
            Assert.Contains("`type`", rule);

            string Description(Type type, string property) =>
                ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(type.GetProperty(property), typeof(System.ComponentModel.DescriptionAttribute))).Description;

            foreach (var description in new[]
                     {
                         Description(typeof(ProductLogCatalogDto), nameof(ProductLogCatalogDto.SavedQueries)),
                         Description(typeof(LogCatalogSavedQueryDto), nameof(LogCatalogSavedQueryDto.Query)),
                     })
            {
                Assert.Contains("links[].query", description);
                Assert.Contains("filter (query)", description);
                Assert.DoesNotContain("filter before it", description);
            }

            Assert.Contains("filter (query)", Description(typeof(LogCatalogQueryLinkDto), nameof(LogCatalogQueryLinkDto.Query)));
            Assert.Contains("type", Description(typeof(LogCatalogQueryLinkDto), nameof(LogCatalogQueryLinkDto.Scope)));
        }

        [Fact]
        public void ThroughTheReadGate_ASavedQuery_OpensInVmuiOfEachClass_ScopedToTheProduct()
        {
            var store = BundledStore();
            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new LogGateQueryAddresses(store), null, StandardQueries());
            var filter = catalog.Stores[0].Filter;
            var tenant = new LogTenant(0, 0);

            Assert.Equal("{product in (\"billing\",\"billing-old\")}", filter);
            Assert.All(catalog.SavedQueries, q => Assert.Equal(["short 0:0", "long 0:0"], q.Links.Select(l => $"{l.Class} {l.Tenant}")));

            // The query limited to the product: in parentheses after the product's filter, and with pipes only its part
            // before the first pipe. The last hour, in the product's tenant.
            Assert.Equal(HSMServer.LogStore.LogsUiLinks.BuildAt("https://hsm.example.com/logs/short/select/vmui/", $"{filter} (level:error)", tenant, null,
                TimeSpan.FromHours(1)), catalog.SavedQueries[0].Links[0].Url);
            Assert.Equal(HSMServer.LogStore.LogsUiLinks.BuildAt("https://hsm.example.com/logs/long/select/vmui/",
                $"{filter} (msg:\"order filled\") | stats by (venue) count() fills", tenant, null, TimeSpan.FromHours(1)), catalog.SavedQueries[1].Links[1].Url);
            Assert.Equal("https://hsm.example.com/logs/short/select/vmui/#/?query=" + Uri.EscapeDataString($"{filter} (level:error)") +
                         "&g0.range_input=1h&g0.relative_time=last_1_hour&accountID=0&projectID=0", catalog.SavedQueries[0].Links[0].Url);

            // The bundled store without the read gate cannot be read from outside: no link.
            var closed = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null, StandardQueries());

            Assert.All(closed.SavedQueries.SelectMany(q => q.Links), l => Assert.Null(l.Url));
        }

        [Fact]
        public void AnUnreadableRowOfSavedQueries_IsNamed_AndGivesNone()
        {
            var store = StandardStore();

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null, null, queriesUnreadable: true);

            Assert.Equal([ProductLogsService.TypeQueriesRowKey("gateway")], catalog.UnreadableRows);
            Assert.Empty(catalog.SavedQueries);
            Assert.Equal(4, catalog.RulesRevision);
        }


        // === Partial answers and what is never shown ===

        [Fact]
        public void UnreadableRows_GiveAPartialAnswer_NeverARefusal()
        {
            var view = StandardView(unreadable: ["ProductLogs_" + ProductId]);
            var store = StandardStore();

            var catalog = LogCatalogBuilder.Build(view, null, true, store, new StoreQueryAddresses(store), StandardObserved());

            Assert.Equal(["ProductLogs_" + ProductId, ProductLogsService.TypeRowKey("gateway")], catalog.UnreadableRows);
            Assert.Equal(3, catalog.Stores.Count);
            Assert.Null(catalog.RulesRevision);
            Assert.Empty(catalog.ClassRoutes);
            Assert.Equal("gateway", catalog.ProductType);
        }

        [Fact]
        public void AnAddressWithAUserPart_IsNeverShown()
        {
            var store = ExistingStore(Existing("short", 0, "https://u:s3cret-query@logs.example.com", "https://u:s3cret-ui@ui.example.com"));

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, new StoreQueryAddresses(store), null);

            Assert.Null(catalog.Stores[0].Query.Url);
            Assert.Null(catalog.Stores[0].Query.Ui);
            Assert.Contains("user part", catalog.Stores[0].Query.Unavailable);
            Assert.DoesNotContain("s3cret", Json(catalog));
        }

        [Fact]
        public void TheCatalog_HoldsNoWriteAddressLoginSecretPathMaskOrRuleText()
        {
            var json = Json(Standard());

            foreach (var secret in new[] { WriteHost, WriteUser, WriteSecret, ReadUser, ReadSecret, "vl-short.internal", SourcePath, SourceMask, "audit.log",
                                           "api.service", MaskingPattern, JsonEncodedText.Encode(MaskingPattern).ToString(), "word=***", "pass",
                                           JsonEncodedText.Encode(ParsingPattern).ToString(), "rule-1", "mask-1", "prod\"", "debug", "%Y" })
                Assert.DoesNotContain(secret, json);
        }

        [Fact]
        public void AProductNotInUse_HasItsOwnNameOnly()
        {
            var view = new ProductLogsView(ProductId, "quiet", new LogTenant(0, 0),
                new HSMServer.Core.ProductLogs.ProductLogs { ProductId = ProductId, LastSeenOwnName = "quiet" }, []);
            var store = StandardStore();

            var catalog = LogCatalogBuilder.Build(view, null, false, store, new StoreQueryAddresses(store), StandardObserved());

            Assert.False(catalog.LogsInUse);
            Assert.Equal(["quiet 0:0"], catalog.Names.Select(n => $"{n.Name} {n.Tenant}"));
            Assert.Equal(["short", "long"], catalog.Stores.Select(s => s.Class));
            Assert.Empty(catalog.Logs);
            Assert.Null(catalog.ProductType);
            Assert.Empty(catalog.SavedQueries);
        }

        [Fact]
        public void TheEnvelope_CarriesTheGuide_WithEveryRuleId()
        {
            var store = StandardStore();
            var page = LogCatalogBuilder.Page([], 1, 50, 0, 0, store, new StoreQueryAddresses(store), StandardObserved());

            Assert.Equal(["each-store", "native-api", "narrow", "truncation", "untrusted", "secrets", "retention-duplicates", "auth", "parsed-fields", "saved-queries"],
                page.Guide.Select(g => g.Id));
            Assert.All(page.Guide, g => Assert.False(string.IsNullOrWhiteSpace(g.Text)));
            Assert.Equal(LogCatalogGuide.Version, page.GuideVersion);
            Assert.Equal(12, page.GuideVersion.Length);
            Assert.Equal(ObservedAt, page.ObservedAt);
            Assert.True(page.StoreConfigured);
        }



        // === The contract ===

        /// <summary>
        /// The standard catalog, as readers get it: the wire shape people and AI agents build on cannot change unseen.
        /// Regenerate with HSM_UPDATE_GOLDEN=1.
        /// </summary>
        [Fact]
        public void TheStandardCatalog_MatchesTheGoldenFile()
        {
            var json = Golden(new StoreQueryAddresses(StandardStore()));
            var path = Path.Combine(HostConfigurationComposerTests.RepositoryRoot(), "tests", "contracts", "product-logs", "log-catalog.json");

            if (Environment.GetEnvironmentVariable("HSM_UPDATE_GOLDEN") == "1")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, json);
            }

            Assert.True(File.Exists(path), $"{path} is missing: run with HSM_UPDATE_GOLDEN=1");
            Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), json);
        }

        /// <summary>
        /// Step 4's read gate replaces the addresses, not the shape (decision D1): a gate's catalog has exactly the
        /// properties of the store's.
        /// </summary>
        [Fact]
        public void TheReadGate_KeepsTheContract()
        {
            var bundled = BundledStore();
            var store = Paths(JsonNode.Parse(Golden(new StoreQueryAddresses(StandardStore()))));
            var gate = Paths(JsonNode.Parse(Golden(new LogGateQueryAddresses(bundled), bundled)));

            Assert.Equal(store, gate);
            Assert.Contains("\"via\": \"gate\"", Golden(new LogGateQueryAddresses(bundled), bundled));
        }

        /// <summary>
        /// The bundled store is read through HSM's read gate (#2039): the class's route on HSM's own address, vmui beside
        /// it, with an HSM token. Any other store keeps its own address.
        /// </summary>
        [Fact]
        public void TheReadGate_GivesHsmsOwnAddress_ForTheBundledStore_AndLeavesAnyOtherStoreAlone()
        {
            var store = BundledStore();
            var addresses = new LogGateQueryAddresses(store);

            var catalog = LogCatalogBuilder.Build(StandardView(), StandardType(), false, store, addresses, null);

            Assert.Equal("gate", addresses.ReadPath);
            Assert.Collection(catalog.Stores,
                s => Assert.Equal(("gate", "https://hsm.example.com/logs/short", "https://hsm.example.com/logs/short/select/vmui/", "hsmToken", null),
                                  (s.Query.Via, s.Query.Url, s.Query.Ui, s.Query.Auth, s.Query.Unavailable)),
                s => Assert.Equal(("gate", "https://hsm.example.com/logs/long", "https://hsm.example.com/logs/long/select/vmui/", "hsmToken", null),
                                  (s.Query.Via, s.Query.Url, s.Query.Ui, s.Query.Auth, s.Query.Unavailable)));
            Assert.All(catalog.Stores, s => Assert.Equal(("0", "0"), (s.Query.Headers.AccountId, s.Query.Headers.ProjectId)));

            var existing = StandardStore();

            Assert.Equal(Json(new StoreQueryAddresses(existing).Of(existing.Targets[0])), Json(new LogGateQueryAddresses(existing).Of(existing.Targets[0])));
        }


        private static string Golden(ILogQueryAddresses addresses, LogStoreOptions store = null)
        {
            store ??= StandardStore();
            var catalog = Standard(store, addresses);
            var page = LogCatalogBuilder.Page([catalog], 1, 50, 1, 1, store, addresses, StandardObserved());

            return JsonSerializer.Serialize(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).Replace("\r\n", "\n") + "\n";
        }

        private static SortedSet<string> Paths(JsonNode node, string prefix = "$", SortedSet<string> paths = null)
        {
            paths ??= new SortedSet<string>(StringComparer.Ordinal);
            paths.Add(prefix);

            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                        Paths(value, $"{prefix}.{key}", paths);
                    break;
                case JsonArray array:
                    foreach (var item in array)
                        Paths(item, $"{prefix}[]", paths);
                    break;
            }

            return paths;
        }
    }
}
