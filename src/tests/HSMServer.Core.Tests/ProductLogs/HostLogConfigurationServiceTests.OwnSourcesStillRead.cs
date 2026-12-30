using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    // A product with a type that still has sources of its own (written before what to read had one owner, #2118 server
    // 3.46.17) is read exactly as before until they are moved: the page only stops showing them among the type's
    // categories. The golden file was composed by the server of 3.46.16 (commit 18427ca5d) from the same fixture with this
    // same snapshot code; the composer is untouched since, and this pins it.
    public sealed partial class HostLogConfigurationServiceTests
    {
        private const string OwnSourcesGolden = "typed-product-own-sources.golden.json";

        [Fact]
        public async Task ATypedProductsOwnSources_AreReadUntilMoved_ExactlyAsTheServerOf34616ComposedThem()
        {
            var snapshot = await TypedProductWithOwnSourcesSnapshotAsync();
            var path = Path.Combine(GoldenFolder(), OwnSourcesGolden);

            if (Environment.GetEnvironmentVariable("HSM_WRITE_PRODUCT_LOGS_GOLDEN") == "1")
                File.WriteAllText(path, snapshot);

            Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), snapshot);
        }

        // The own sources of a typed product, composed: a file and a component each, on every platform and answer that
        // takes their kind, none of them skipped for being the product's own.
        [Fact]
        public async Task ATypedProductsOwnSources_EachHasItsFileAndComponent()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var product = await AddProductAsync(logs, type);
            var set = logs.SetProductSources(product.Id, OwnSourcesOfATypedProduct(), null, Admin);
            Assert.True(set.Success, set.Message);

            var linux = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Own);
            Assert.Equal(HostCompositionOutcome.Composed, linux.Outcome);

            foreach (var source in OwnSourcesOfATypedProduct().Where(s => !LogSource.IsConventionId(s.Id)))
            {
                var entry = Assert.Single(linux.Sources, e => e.SourceId == source.Id);
                Assert.Null(entry.Skipped);
                Assert.False(entry.FromProductType);
                Assert.Contains(linux.Configuration.Files, f => f.Name == entry.FileName && f.Spec["sources"]?[entry.ComponentId] is not null);
            }
        }

        // A move whose product write failed and whose type could not be put back leaves the same ids on the product and its
        // type: one component and one file each, as before the move.
        [Fact]
        public async Task ASourceIdBothTheProductAndItsTypeHold_IsComposedOnce_FromTheProduct()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var product = await AddProductAsync(logs, type);
            var own = OwnSourcesOfATypedProduct();
            Assert.True(logs.SetProductSources(product.Id, own, null, Admin).Success);
            var before = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Own);

            var typeWrites = 0;
            _database.ShouldFailProductLogsOp = op => op == nameof(Infrastructure.FailingDatabaseCore.PutProductLogs) ||
                (op == nameof(Infrastructure.FailingDatabaseCore.PutLogProductType) && ++typeWrites > 1);
            Assert.Equal(ProductLogsOutcome.Conflict, logs.MoveSourcesToType(product.Id, Admin).Outcome);
            _database.ShouldFailProductLogsOp = null;

            Assert.Equal(own.Count(s => !LogSource.IsConventionId(s.Id)), logs.GetProductType(type).Value.Sources.Count);

            var after = hosts.Get(product.Id, HostPlatform.Linux, HostConfigurationVariant.Own);

            Assert.Equal(HostCompositionOutcome.Composed, after.Outcome);
            Assert.Equal(after.Sources.Count, after.Sources.Select(e => e.SourceId).Distinct().Count());
            Assert.Equal(before.Configuration.ToJson(knownSources: true), after.Configuration.ToJson(knownSources: true));
        }

        private static IReadOnlyList<LogSource> OwnSourcesOfATypedProduct() =>
        [
            new()
            {
                Id = LogSource.ConventionContainersId, Kind = LogSourceKind.Containers, Origin = LogSourceOrigin.Convention,
                IncludeNames = ["web-", "db-", "cache-"], ExcludeNames = ["log-store-"],
            },
            new()
            {
                Id = "0a1b2c3d4e5f40718293a4b5c6d7e8f9", Kind = LogSourceKind.Journal, Origin = LogSourceOrigin.Administrator,
                Module = "journal", LogKind = "system", Units = ["init.scope", "cron.service"],
            },
            new()
            {
                Id = "718293a4b5c6479889f0a1b2c3d4e5f6", Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Administrator,
                Module = "var-log", LogKind = "files", Path = "/var/log", Include = ["*.log"],
            },
            new()
            {
                Id = "8293a4b5c6d7489980a1b2c3d4e5f607", Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Administrator,
                Module = "app-server", LogKind = "all", Path = "/srv/app-server-logs", Include = ["app-all-log.txt", "Archives/app-all-log*.zip"],
            },
        ];

        // Every platform and answer of a typed product with own sources (the type with rules and a source of its own), as
        // text: outcome, reason, per-source entries and the configuration without its versions and secret values. The
        // product's and the type's names, the product's id and its tag are replaced, as they are new in every run.
        private async Task<string> TypedProductWithOwnSourcesSnapshotAsync()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var typeSources = logs.SetTypeSources(type,
            [
                new() { Id = "shop", Kind = LogSourceKind.Folder, Module = "shop", LogKind = "main", Path = "/srv/shop/logs", Include = ["*.log"] },
            ], Admin);
            Assert.True(typeSources.Success, typeSources.Message);

            var product = await AddProductAsync(logs, type);
            var set = logs.SetProductSources(product.Id, OwnSourcesOfATypedProduct(), null, Admin);
            Assert.True(set.Success, set.Message);

            return Snapshot(hosts, product, type);
        }

        // Every platform and answer of a product, as text: outcome, reason, per-source entries and the configuration without
        // its versions and secret values. The product's and the type's names, the product's id and its tag are replaced, as
        // they are new in every run.
        // agentVersion: the agent the compositions are for (#2118, server 3.46.19: module containers from Linux agent 0.18.18).
        private static string Snapshot(HostLogConfigurationService hosts, HSMServer.Core.Model.ProductModel product, string type, string agentVersion = null)
        {
            var text = new StringBuilder();

            foreach (var platform in new[] { HostPlatform.Linux, HostPlatform.Windows })
                foreach (var variant in new[] { HostConfigurationVariant.Own, HostConfigurationVariant.Additional })
                {
                    var composition = hosts.Get(product.Id, platform, variant).For(platform, agentVersion);

                    text.Append($"== {platform} {variant}: {composition.Outcome} {composition.Reason}\n");

                    foreach (var e in composition.Sources)
                        text.Append($"source {e.SourceId} {e.Kind} {e.ComponentId} {e.FileName} fromType={e.FromProductType} skipped={e.Skipped}\n");

                    if (composition.Configuration is not { } configuration)
                        continue;

                    var json = HashLongStrings(JsonNode.Parse(Neutral(configuration.ToJson(knownSources: true))))!.AsObject();
                    json.Remove("version");

                    if (json["secrets"] is JsonObject secrets)
                        json["secrets"] = new JsonArray([.. secrets.Select(s => (JsonNode)JsonValue.Create(s.Key)).OrderBy(k => k!.GetValue<string>(), StringComparer.Ordinal)]);

                    if (json["files"] is JsonArray files)
                        foreach (var file in files.OfType<JsonObject>())
                            file.Remove("version");

                    text.Append(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).Append('\n');
                }

            // When the product listed a module container is the time of the test's write (#2118, agent 0.18.18): pinned as a
            // placeholder, so the golden files do not follow the clock.
            return EnteredAt().Replace(Neutral(text.ToString()), "\"enteredAt\": \"<time>\"").ReplaceLineEndings("\n");

            string Neutral(string value) => value
                .Replace(product.DisplayName, "<product>")
                .Replace(type, "<type>")
                .Replace(product.Id.ToString(), "<product-id>")
                .Replace(product.Id.ToString("N"), "<product-id>")
                .Replace(HostNaming.TagOf(product.Id), "<tag>");
        }

        [System.Text.RegularExpressions.GeneratedRegex("\"enteredAt\": \"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9:.]+Z\"")]
        private static partial System.Text.RegularExpressions.Regex EnteredAt();

        // The masking and parsing programs are long and repeat in every file: they are pinned by their hash, not spelled out.
        private static JsonNode HashLongStrings(JsonNode node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var key in obj.Select(p => p.Key).ToList())
                        obj[key] = HashLongStrings(obj[key]?.DeepClone());
                    return obj;
                case JsonArray array:
                    var items = array.Select(i => HashLongStrings(i?.DeepClone())).ToList();
                    array.Clear();
                    foreach (var item in items)
                        array.Add(item);
                    return array;
                case JsonValue value when value.TryGetValue<string>(out var text) && text.Length > 200:
                    return JsonValue.Create($"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()} ({text.Length} chars)");
                default:
                    return node;
            }
        }

        private static string GoldenFolder([CallerFilePath] string file = "") => Path.Combine(Path.GetDirectoryName(file)!, "Golden");
    }
}
