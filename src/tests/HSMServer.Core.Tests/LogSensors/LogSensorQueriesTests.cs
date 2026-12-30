using System;
using System.Linq;
using System.Text;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using Xunit;

namespace HSMServer.Core.Tests.LogSensors
{
    // The LogsQL of the sensors from logs (#2041): golden text, quoting, the half-open window, the scopes and the link.
    public class LogSensorQueriesTests
    {
        private static readonly DateTime S = new(2026, 12, 5, 14, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime E = new(2026, 12, 5, 14, 5, 0, DateTimeKind.Utc);


        private static LogStoreTarget Target(string nameField = "product", params string[] streamFields) => new()
        {
            ClassName = "short",
            WriteUri = new Uri("https://hsm.example.com/logs/short"),
            AccountId = 0,
            ProjectId = 0,
            StreamFields = streamFields.Length == 0 ? LogStoreOptions.BundledStreamFields : streamFields,
            NameField = nameField,
            ReadUri = new Uri("http://logs-short:9428/logs/short"),
            IsBundled = true,
        };


        [Fact]
        public void TheWindow_IsHalfOpen_InUtc()
        {
            Assert.Equal("_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z)", LogSensorQueries.TimeFilter(S, E));
        }

        [Fact]
        public void TheStreamQuery_IsTheGoldenText()
        {
            Assert.Equal(
                "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) | stats by (\"product\", module, kind) count() lines, sum_len(_msg) bytes, max(_time) last, " +
                "count() if (hsm_rule_failed:*) rule_failed, count() if (hsm_masking_failed:true) masking_failed | limit 10001",
                LogSensorQueries.Streams("product", S, E));
        }

        [Fact]
        public void ANameFieldWithQuotes_IsQuoted()
        {
            var query = LogSensorQueries.Streams("serv\"ice\\name", S, E);

            Assert.Contains("stats by (\"serv\\\"ice\\\\name\", module, kind)", query);
        }

        [Fact]
        public void TheScope_OfAStreamField_IsAStreamFilter()
        {
            var scope = Assert.Single(LogSensorQueries.Scopes(Target(), ["web", "billing", "web"], 8192));

            Assert.Null(scope.ExtraFilters);
            Assert.Equal("{product in (\"billing\",\"web\")}", scope.ExtraStreamFilters);
        }

        [Fact]
        public void TheScope_OfAnOrdinaryField_IsAnExtraFilter()
        {
            var scope = Assert.Single(LogSensorQueries.Scopes(Target("service.name", "host", "module", "kind"), ["a\"b"], 8192));

            Assert.Equal("\"service.name\":in(\"a\\\"b\")", scope.ExtraFilters);
            Assert.Null(scope.ExtraStreamFilters);
        }

        [Fact]
        public void ManyNames_AreChunked_EachUnderTheLimit_EveryNameOnce()
        {
            var names = Enumerable.Range(0, 500).Select(i => $"product-{i:D4}-{new string('x', 20)}").ToList();

            var scopes = LogSensorQueries.Scopes(Target(), names, 1024);

            Assert.True(scopes.Count > 10);
            Assert.All(scopes, s => Assert.True(Encoding.UTF8.GetByteCount(s.ExtraStreamFilters) <= 1024));

            var seen = scopes.SelectMany(s => s.ExtraStreamFilters.Split('"').Where((_, i) => i % 2 == 1)).ToList();
            Assert.Equal(names.Order(StringComparer.Ordinal), seen);
        }

        [Fact]
        public void NoNames_AreNoScope()
        {
            Assert.Empty(LogSensorQueries.Scopes(Target(), [], 1024));
        }

        [Fact]
        public void TheLink_OpensTheWindowInTheUi_ForTheStreamAndTenant()
        {
            var link = LogSensorQueries.Link("https://logs.example.com/select/vmui/", new LogTenant(7, 3), "{product in (\"web\")}", "nginx", "",
                "level:=error", S, E);

            Assert.StartsWith("https://logs.example.com/select/vmui/#/?query=", link);
            Assert.Contains(Uri.EscapeDataString("{product in (\"web\")} module:=\"nginx\" kind:=\"\" (level:=error)"), link);
            Assert.Contains("&g0.range_input=5m&g0.end_input=2026-12-05T14%3A05%3A00Z&g0.relative_time=none&accountID=7&projectID=3", link);
        }

        [Fact]
        public void ALinkTooLongWithTheFilter_GoesWithoutIt_AndOneTooLongEvenSo_IsNone()
        {
            var longFilter = new string('a', 3000);

            var link = LogSensorQueries.Link("https://ui", LogTenant.Default, "{product in (\"web\")}", null, null, longFilter, S, E);

            Assert.NotNull(link);
            Assert.DoesNotContain("aaaa", link);
            Assert.True(link.Length <= LogSensorQueries.MaxLinkLength);

            Assert.Null(LogSensorQueries.Link("https://ui", LogTenant.Default, new string('b', 3000), null, null, null, S, E));
            Assert.Null(LogSensorQueries.Link(null, LogTenant.Default, "{product in (\"web\")}", null, null, null, S, E));
        }
    }
}
