using System;
using System.Collections.Generic;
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

        // A LogsQL quoted string read back: \\ and \" unescaped (the patterns hold no other escape at the LogsQL level).
        private static string Unquote(string text, int start, out int end)
        {
            Assert.Equal('"', text[start]);
            var value = new StringBuilder();
            var i = start + 1;

            while (text[i] != '"')
            {
                if (text[i] == '\\')
                    i++;

                value.Append(text[i++]);
            }

            end = i + 1;
            return value.ToString();
        }


        [Fact]
        public void TheWindow_IsHalfOpen_InUtc()
        {
            Assert.Equal("_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z)", LogSensorQueries.TimeFilter(S, E));
        }

        [Fact]
        public void TheStreamQuery_IsTheGoldenText()
        {
            Assert.Equal(
                "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) | stats by (\"product\", application, log) count() lines, sum_len(_msg) bytes, max(_time) last, " +
                "count() if (hsm_rule_failed:*) rule_failed, count() if (hsm_masking_failed:true) masking_failed | limit 10001",
                LogSensorQueries.Streams("product", S, E));
        }

        [Fact]
        public void ANameFieldWithQuotes_IsQuoted()
        {
            var query = LogSensorQueries.Streams("serv\"ice\\name", S, E);

            Assert.Contains("stats by (\"serv\\\"ice\\\\name\", application, log)", query);
        }

        [Fact]
        public void TheCredentialsQuery_CarriesThePatternsExactly()
        {
            var patterns = CredentialPatterns.Default;
            var query = LogSensorQueries.Credentials("service.name", patterns, S, E);

            Assert.StartsWith("_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) (_msg:~\"", query);
            Assert.EndsWith(" | stats by (\"service.name\", application, log) count() lines | limit 10001", query);

            var at = "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) (_msg:~".Length;
            Assert.Equal(patterns.Json, Unquote(query, at, out var end));

            Assert.StartsWith(" OR (_msg:~", query[end..]);
            Assert.Equal(patterns.FixContext, Unquote(query, end + " OR (_msg:~".Length, out end));
            Assert.Equal(patterns.Fix, Unquote(query, end + " _msg:~".Length, out end));

            Assert.Contains(" | extract_regexp ", query);
            Assert.Contains(" | filter (hsm_fix:~\".\" _msg:~", query);
            Assert.Contains("(hsm_cred:~\".\" NOT hsm_cred:~", query);

            var placeholder = query.IndexOf("NOT hsm_cred:~", StringComparison.Ordinal) + "NOT hsm_cred:~".Length;
            Assert.Equal(patterns.Placeholder, Unquote(query, placeholder, out _));
        }

        [Theory]
        [InlineData(LogSensorStat.Count, null, LogSensorGroup.Stream, "level:=error",
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) (level:=error) | stats by (\"product\", application, log) count() v | limit 10001")]
        [InlineData(LogSensorStat.Sum, "bytes", LogSensorGroup.Product, null,
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) \"bytes\":* | stats by (\"product\") sum(\"bytes\") v | limit 10001")]
        [InlineData(LogSensorStat.Avg, "req.ms", LogSensorGroup.Stream, "a OR b",
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) (a OR b) \"req.ms\":* | stats by (\"product\", application, log) avg(\"req.ms\") v | limit 10001")]
        [InlineData(LogSensorStat.Rate, null, LogSensorGroup.Product, "",
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) | stats by (\"product\") rate() v | limit 10001")]
        [InlineData(LogSensorStat.Rate, "n", LogSensorGroup.Product, null,
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) \"n\":* | stats by (\"product\") rate_sum(\"n\") v | limit 10001")]
        [InlineData(LogSensorStat.Min, "x", LogSensorGroup.Product, null,
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) \"x\":* | stats by (\"product\") min(\"x\") v | limit 10001")]
        [InlineData(LogSensorStat.Max, "x", LogSensorGroup.Product, null,
            "_time:[2026-12-05T14:00:00Z,2026-12-05T14:05:00Z) \"x\":* | stats by (\"product\") max(\"x\") v | limit 10001")]
        public void ADefinitionQuery_IsTheGoldenText(LogSensorStat stat, string field, LogSensorGroup group, string filter, string expected)
        {
            var definition = new LogSensorDefinition { Id = "d", Name = "n", Stat = stat, Field = field, Group = group, Filter = filter, PeriodMinutes = 5, WindowMinutes = 5 };

            Assert.Equal(expected, LogSensorQueries.Definition("product", definition, S, E));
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
            var scope = Assert.Single(LogSensorQueries.Scopes(Target("service.name", "host", "application", "log"), ["a\"b"], 8192));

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
            Assert.Contains(Uri.EscapeDataString("{product in (\"web\")} application:=\"nginx\" log:=\"\" (level:=error)"), link);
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
