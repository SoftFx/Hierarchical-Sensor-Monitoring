using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HSMServer.Model.ManagementApi.ProductLogs;

namespace HSMServer.Model.ProductLogsPage
{
    /// <summary>
    /// The product logs administration page (#2043): the tab to open, the product to select, and the data the page starts
    /// from, serialized once for a <c>&lt;script type="application/json"&gt;</c> block. Names in it come from outside (any
    /// write-login holder can write any log name), so they reach the page as JSON only, never as markup.
    /// </summary>
    public sealed class ProductLogsPageViewModel
    {
        public const string ModulesTab = "modules";

        public const string ProductsTab = "products";

        // The order of the page's tabs; ids of the tab panes and the values of ?tab=. The first two are the simple path of
        // #2118 (a product's module folders, a type's modules and kinds), and the first is the one opened by default (owner,
        // 2026-12-08); every other tab stays reachable by its own link.
        public static readonly IReadOnlyList<string> Tabs = [ModulesTab, "kinds", ProductsTab, "names", "types", "hosts"];

        // The tabs in the tab strip (owner, 2026-12-12: the first version shows only the two tabs of the simple path). The
        // others are hidden, not removed: their pane, scripts, actions and ?tab= address work as before, and a tab opened by
        // its address shows in the strip. To show a tab again, add it here.
        public static readonly IReadOnlyList<string> ShownTabs = [ModulesTab, "kinds"];

        /// <summary>Whether the tab is in the tab strip: one of <see cref="ShownTabs"/>, or the tab the address opened.</summary>
        public bool IsInStrip(string tab) => ShownTabs.Contains(tab) || tab == Tab;

        // The sections of a product type on the types tab; the values of ?section=. The first opens by default.
        public static readonly IReadOnlyList<string> TypeSections = ["rules", "sources", "masking"];

        // The page's JSON matches the wire of the actions (camelCase, the DTOs' own JsonIgnore rules). The default encoder
        // escapes <, >, & and quotes, so no value can close the script element it is written into.
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);


        public string Tab { get; }

        // The product to select on the products tab, and the product filter of the hosts tab.
        public Guid? ProductId { get; }

        // The product type to open on the types tab: one of the types (compared exactly, as names are), or null. On the tab
        // "Logs of a type" also a product without a type, "product:<id>" (#2118): it owns what it reads.
        public string TypeName { get; }

        public const string TypelessProductPrefix = "product:";

        public string Section { get; }

        // The platform and state filters of the hosts tab (step 8.6): one of the values the hosts list takes, or null.
        public string HostPlatform { get; }

        public string HostState { get; }

        private static bool IsTypelessProduct(string value, IReadOnlyList<ProductLogsListItemDto> products) =>
            value.StartsWith(TypelessProductPrefix, StringComparison.Ordinal) && Guid.TryParse(value.AsSpan(TypelessProductPrefix.Length), out var id) &&
            products.Any(p => p.ProductId == id && p.ProductType is null);

        public string InitialJson { get; }


        public ProductLogsPageViewModel(string tab, Guid? productId, IReadOnlyList<ProductLogsListItemDto> products, IReadOnlyList<string> productTypes,
            string typeName = null, string section = null, string hostPlatform = null, string hostState = null)
        {
            Tab = Tabs.FirstOrDefault(t => string.Equals(t, tab, StringComparison.OrdinalIgnoreCase)) ?? ModulesTab;
            ProductId = productId is Guid id && products.Any(p => p.ProductId == id) ? id : null;
            TypeName = typeName is not null && (productTypes.Contains(typeName, StringComparer.Ordinal) || IsTypelessProduct(typeName, products)) ? typeName : null;
            Section = TypeSections.FirstOrDefault(s => string.Equals(s, section, StringComparison.OrdinalIgnoreCase)) ?? TypeSections[0];
            HostPlatform = ProductLogsAdministrationService.HostPlatformFilters.FirstOrDefault(p => p == hostPlatform);
            HostState = ProductLogsAdministrationService.HostStates.FirstOrDefault(s => s == hostState);

            InitialJson = JsonSerializer.Serialize(new ProductLogsPageData
            {
                Tab = Tab,
                ProductId = ProductId,
                Products = products,
                ProductTypes = productTypes,
                TypeName = TypeName,
                Section = Section,
                HostPlatform = HostPlatform,
                HostState = HostState,
            }, JsonOptions);
        }


        private sealed record ProductLogsPageData
        {
            public string Tab { get; init; }

            public Guid? ProductId { get; init; }

            public IReadOnlyList<ProductLogsListItemDto> Products { get; init; }

            public IReadOnlyList<string> ProductTypes { get; init; }

            public string TypeName { get; init; }

            public string Section { get; init; }

            public string HostPlatform { get; init; }

            public string HostState { get; init; }
        }
    }


    /// <summary>A log name of a product and its tenant, as the page removes it (null tenant: the product's folder's).</summary>
    public sealed record ProductLogNameRequest
    {
        public string Name { get; init; }

        public string Tenant { get; init; }
    }
}
