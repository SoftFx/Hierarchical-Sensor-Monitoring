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
        public const string ProductsTab = "products";

        // The order of the page's tabs; ids of the tab panes and the values of ?tab=.
        public static readonly IReadOnlyList<string> Tabs = [ProductsTab, "names", "types", "store", "hosts", "deletion"];

        // The page's JSON matches the wire of the actions (camelCase, the DTOs' own JsonIgnore rules). The default encoder
        // escapes <, >, & and quotes, so no value can close the script element it is written into.
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);


        public string Tab { get; }

        public Guid? ProductId { get; }

        public string InitialJson { get; }


        public ProductLogsPageViewModel(string tab, Guid? productId, IReadOnlyList<ProductLogsListItemDto> products, IReadOnlyList<string> productTypes)
        {
            Tab = Tabs.FirstOrDefault(t => string.Equals(t, tab, StringComparison.OrdinalIgnoreCase)) ?? ProductsTab;
            ProductId = productId is Guid id && products.Any(p => p.ProductId == id) ? id : null;

            InitialJson = JsonSerializer.Serialize(new ProductLogsPageData
            {
                Tab = Tab,
                ProductId = ProductId,
                Products = products,
                ProductTypes = productTypes,
            }, JsonOptions);
        }


        private sealed record ProductLogsPageData
        {
            public string Tab { get; init; }

            public Guid? ProductId { get; init; }

            public IReadOnlyList<ProductLogsListItemDto> Products { get; init; }

            public IReadOnlyList<string> ProductTypes { get; init; }
        }
    }


    /// <summary>A log name of a product and its tenant, as the page removes it (null tenant: the product's folder's).</summary>
    public sealed record ProductLogNameRequest
    {
        public string Name { get; init; }

        public string Tenant { get; init; }
    }
}
