using HSMServer.Core.LogStore;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The read client of the store (#2036): the tenant in the headers, the read login as basic auth, every expected
    // failure as a status, and no password in any message.
    public class VictoriaLogsClientTests
    {
        private const string Password = "read-password-for-tests";


        private sealed class FakeSecrets(Dictionary<string, string> values) : ILogStoreSecrets
        {
            public bool TryRead(string name, out string value) => values.TryGetValue(name, out value);
        }

        private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Requests.Add(request);
                return answer(request, token);
            }
        }


        private static LogStoreTarget Target(bool bundled = false, LogStoreLogin read = null, params string[] streamFields) => new()
        {
            ClassName = "short",
            WriteUri = new Uri("https://hsm.example.com/logs/short"),
            AccountId = 7,
            ProjectId = 3,
            StreamFields = streamFields,
            NameField = "product",
            ReadUri = new Uri(bundled ? "http://logs-short:9428/logs/short/" : "https://store.example.com/vl"),
            Read = read,
            IsBundled = bundled,
        };

        private static LogStoreLogin Reader => new("reader", "short-read");

        private static (VictoriaLogsClient Client, FakeHandler Handler) Client(Func<HttpRequestMessage, HttpResponseMessage> answer,
                                                                               Dictionary<string, string> secrets = null)
        {
            var handler = new FakeHandler((request, _) => Task.FromResult(answer(request)));
            var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

            return (new VictoriaLogsClient(http, new FakeSecrets(secrets ?? new() { ["short-read"] = Password })), handler);
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static string Query(HttpRequestMessage request, string name) =>
            request.RequestUri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
                   .Where(p => p[0] == name).Select(p => Uri.UnescapeDataString(p[1])).SingleOrDefault();


        [Fact]
        public async Task FieldValues_ReadsTheTenantWithTheReadLogin()
        {
            var (client, handler) = Client(_ => Json("""{"values":[{"value":"billing","hits":12},{"value":"web","hits":3}]}"""));
            var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            var result = await client.GetNameValuesAsync(Target(read: Reader), from, from.AddHours(1), 10, CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Equal([new LogStoreFieldValue("billing", 12), new LogStoreFieldValue("web", 3)], result.Value.Values);
            Assert.False(result.Value.Truncated);

            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/vl/select/logsql/field_values", request.RequestUri.AbsolutePath);
            Assert.Equal("product", Query(request, "field"));
            Assert.Equal("*", Query(request, "query"));
            Assert.Equal("1796083200", Query(request, "start"));
            Assert.Equal("1796086800", Query(request, "end"));
            Assert.Equal("10", Query(request, "limit"));
            Assert.Equal("7", Assert.Single(request.Headers.GetValues("AccountID")));
            Assert.Equal("3", Assert.Single(request.Headers.GetValues("ProjectID")));
            Assert.Equal("Basic", request.Headers.Authorization.Scheme);
            Assert.Equal($"reader:{Password}", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter)));
        }

        [Fact]
        public async Task FieldValues_OfAStreamField_UseStreamFieldValues_WithoutALogin()
        {
            var (client, handler) = Client(_ => Json("""{"values":[]}"""));

            var result = await client.GetFieldValuesAsync(Target(bundled: true, read: null, "product", "host"), "product",
                                                          DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 5, CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Empty(result.Value.Values);

            var request = Assert.Single(handler.Requests);
            Assert.Equal("/logs/short/select/logsql/stream_field_values", request.RequestUri.AbsolutePath);
            Assert.Null(request.Headers.Authorization);
        }

        [Fact]
        public async Task FieldValues_AsManyAsTheLimit_AreTruncated()
        {
            var (client, _) = Client(_ => Json("""{"values":[{"value":"a","hits":1},{"value":"b","hits":1}]}"""));

            var result = await client.GetNameValuesAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 2, CancellationToken.None);

            Assert.True(result.Value.Truncated);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(VictoriaLogsClient.MaxLimit + 1)]
        public async Task FieldValues_LimitOutOfRange_Throws(int limit)
        {
            var (client, _) = Client(_ => Json("""{"values":[]}"""));

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                client.GetNameValuesAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, limit, CancellationToken.None));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, LogStoreCallStatus.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden, LogStoreCallStatus.Unauthorized)]
        [InlineData(HttpStatusCode.BadRequest, LogStoreCallStatus.Refused)]
        [InlineData(HttpStatusCode.NotFound, LogStoreCallStatus.Refused)]
        [InlineData(HttpStatusCode.TooManyRequests, LogStoreCallStatus.Busy)]
        [InlineData(HttpStatusCode.ServiceUnavailable, LogStoreCallStatus.Busy)]
        [InlineData(HttpStatusCode.BadGateway, LogStoreCallStatus.BadStatus)]
        [InlineData(HttpStatusCode.InternalServerError, LogStoreCallStatus.BadStatus)]
        public async Task ErrorStatus_IsAnswered_WithoutThePassword(HttpStatusCode status, LogStoreCallStatus expected)
        {
            var (client, _) = Client(_ => Json($"refused {Password}", status));

            var result = await client.GetNameValuesAsync(Target(read: Reader), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 10, CancellationToken.None);

            Assert.Equal(expected, result.Status);
            Assert.Contains(((int)status).ToString(), result.Message);
            Assert.Contains("class short tenant 7:3", result.Message);

            if (expected == LogStoreCallStatus.Unauthorized)
                Assert.DoesNotContain(Password, result.Message);
        }

        [Fact]
        public async Task NotAValueList_IsInvalidResponse()
        {
            var (client, _) = Client(_ => Json("<html>proxy page</html>"));

            var result = await client.GetNameValuesAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 10, CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.InvalidResponse, result.Status);
        }

        [Fact]
        public async Task OversizedAnswer_IsInvalidResponse()
        {
            var (client, _) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[VictoriaLogsClient.MaxResponseBytes + 1])),
            });

            var result = await client.GetNameValuesAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 10, CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.InvalidResponse, result.Status);
            Assert.Contains("more than", result.Message);
        }

        [Fact]
        public async Task MissingSecret_IsAnswered_WithoutASend()
        {
            var (client, handler) = Client(_ => Json("""{"values":[]}"""), secrets: []);

            var result = await client.GetNameValuesAsync(Target(read: Reader), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 10, CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.MissingSecret, result.Status);
            Assert.Contains("short-read", result.Message);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task Unreachable_IsAnswered()
        {
            var handler = new FakeHandler((_, _) => throw new HttpRequestException("Name or service not known"));
            var client = new VictoriaLogsClient(new HttpClient(handler), new FakeSecrets([]));

            var result = await client.GetHealthAsync(Target(), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.Unreachable, result.Status);
            Assert.Contains("Name or service not known", result.Message);
        }

        [Fact]
        public async Task Timeout_IsAnswered_ButTheCallersCancellationIsThrown()
        {
            var handler = new FakeHandler(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });
            var client = new VictoriaLogsClient(new HttpClient(handler), new FakeSecrets([]));

            var timedOut = await client.GetHealthAsync(Target(), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.Timeout, timedOut.Status);

            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetHealthAsync(Target(), cancelled.Token));
        }

        [Fact]
        public async Task Health_Bundled_ReadsHealthThenFieldNames()
        {
            var (client, handler) = Client(request => request.RequestUri.AbsolutePath.EndsWith("/health")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK") }
                : Json("""{"values":[{"value":"_msg","hits":1}]}"""));

            var result = await client.GetHealthAsync(Target(bundled: true), CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Equal(["/logs/short/health", "/logs/short/select/logsql/field_names"], handler.Requests.Select(r => r.RequestUri.AbsolutePath));
        }

        [Fact]
        public async Task Health_Existing_DoesNotAskForHealth()
        {
            var (client, handler) = Client(_ => Json("""{"values":[]}"""));

            var result = await client.GetHealthAsync(Target(read: Reader), CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Equal("/vl/select/logsql/field_names", Assert.Single(handler.Requests).RequestUri.AbsolutePath);
        }

        [Fact]
        public async Task Health_Bundled_DownStore_IsNotOk()
        {
            var (client, handler) = Client(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") });

            var result = await client.GetHealthAsync(Target(bundled: true), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.Busy, result.Status);
            Assert.Single(handler.Requests);
        }

        [Fact]
        public async Task DropCounters_AreReadFromMetrics()
        {
            var (client, handler) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    # HELP vl_rows_dropped_total rows dropped
                    vl_rows_dropped_total{reason="too_big_timestamp"} 4
                    vl_rows_dropped_total{reason="too_many_fields"} 0
                    vl_too_long_lines_skipped_total 2
                    """),
            });

            var result = await client.GetDropCountersAsync(Target(bundled: true), CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.True(result.Value.Found);
            Assert.Equal(6, result.Value.Total);
            Assert.Equal("/logs/short/metrics", Assert.Single(handler.Requests).RequestUri.AbsolutePath);
        }

        [Fact]
        public void ParseDropCounters_AddsUpSeriesOfAReason_AndIgnoresTheRest()
        {
            var counters = VictoriaLogsClient.ParseDropCounters(
                "# TYPE vl_rows_dropped_total counter\n" +
                "vl_rows_dropped_total{reason=\"debug\"} 1\r\n" +
                "vl_rows_dropped_total{path=\"/insert/jsonline\",reason=\"too_big_timestamp\"} 3\n" +
                "vl_rows_dropped_total{reason=\"too_big_timestamp\",path=\"/insert/loki\"} 2\n" +
                "vl_rows_dropped_total_other{reason=\"debug\"} 100\n" +
                "vl_rows_ingested_total{type=\"jsonline\"} 999\n" +
                "vl_too_long_lines_skipped_total 7 1764547200000\n" +
                "vl_rows_dropped_total{reason=\"broken\"} not-a-number\n");

            Assert.True(counters.Found);
            Assert.Equal(new Dictionary<string, long> { ["debug"] = 1, ["too_big_timestamp"] = 5 }, counters.RowsDroppedByReason);
            Assert.Equal(7, counters.TooLongLinesSkipped);
            Assert.Equal(13, counters.Total);
        }

        // As VictoriaLogs v1.55.0 answers them (#2038).
        [Fact]
        public void ParseDropCounters_ReadsTheDiskOfTheSameAnswer()
        {
            var counters = VictoriaLogsClient.ParseDropCounters(
                "vl_rows_dropped_total{reason=\"too_many_fields\"} 0\n" +
                "vl_free_disk_space_bytes{path=\"victoria-logs-data\"} 746442649600\n" +
                "vl_total_disk_space_bytes{path=\"victoria-logs-data\"} 1081101176832\n" +
                "vl_storage_is_read_only{path=\"victoria-logs-data\"} 1\n" +
                "vl_data_size_bytes{type=\"indexdb\"} 1000\n" +
                "vl_data_size_bytes{type=\"storage\"} 24000\n");

            Assert.True(counters.Found);
            Assert.Equal(0, counters.Total);
            Assert.Equal(746442649600, counters.FreeDiskBytes);
            Assert.Equal(1081101176832, counters.TotalDiskBytes);
            Assert.Equal(25000, counters.StoredBytes);
            Assert.True(counters.ReadOnly);
        }

        [Fact]
        public void ParseDropCounters_OfSomethingElse_IsNotFound()
        {
            var counters = VictoriaLogsClient.ParseDropCounters("<html>not metrics</html>");

            Assert.False(counters.Found);
            Assert.Equal(0, counters.Total);
            Assert.Null(counters.FreeDiskBytes);
            Assert.Null(counters.StoredBytes);
            Assert.False(counters.ReadOnly);
        }

        [Fact]
        public void BuildUri_KeepsThePrefix_AndEscapesTheQuery()
        {
            var uri = VictoriaLogsClient.BuildUri(new Uri("https://store.example.com/vl/"), "/select/logsql/field_values",
                                                  [("query", "product:\"a b\" & x"), ("field", "product")]);

            Assert.Equal("https://store.example.com/vl/select/logsql/field_values?query=product%3A%22a%20b%22%20%26%20x&field=product", uri.AbsoluteUri);
        }

        [Fact]
        public async Task TenantNameValues_AddUpTheClassesOfTheTenant()
        {
            LogStoreTarget At(string name, uint account) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                AccountId = account,
                ProjectId = 0,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = "product",
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };
            var options = new LogStoreOptions { Mode = LogStoreMode.Bundled, Targets = [At("short", 0), At("long", 0), At("short", 7)] };
            var (client, handler) = Client(request => request.RequestUri.AbsolutePath.StartsWith("/logs/short/")
                ? Json("""{"values":[{"value":"web","hits":5},{"value":"billing","hits":1}]}""")
                : Json("""{"values":[{"value":"web","hits":2}]}"""));

            var result = await client.GetTenantNameValuesAsync(options, 0, 0, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 100, CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Equal([new LogStoreFieldValue("billing", 1), new LogStoreFieldValue("web", 7)], result.Value.Values);
            Assert.All(handler.Requests, r => Assert.Equal("0", Assert.Single(r.Headers.GetValues("AccountID"))));
            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task TenantNameValues_OneClassAway_FailsTheAnswer()
        {
            var options = new LogStoreOptions
            {
                Mode = LogStoreMode.Existing,
                Targets = [Target(), new LogStoreTarget
                {
                    ClassName = "long",
                    WriteUri = new Uri("https://long.example.com"),
                    AccountId = 7,
                    ProjectId = 3,
                    StreamFields = [],
                    NameField = "product",
                    ReadUri = new Uri("https://long.example.com"),
                    IsBundled = false,
                }],
            };
            var (client, _) = Client(request => request.RequestUri.Host == "long.example.com"
                ? Json("", HttpStatusCode.BadGateway)
                : Json("""{"values":[{"value":"web","hits":5}]}"""));

            var result = await client.GetTenantNameValuesAsync(options, 7, 3, DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 100, CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.BadStatus, result.Status);
        }
    

        // === The streams (#2042) ===

        [Fact]
        public async Task Streams_ReadsEveryStreamOfTheTenant_WithItsFieldsAndLines()
        {
            var (client, handler) = Client(_ => Json(
                """{"values":[{"value":"{application=\"web\",host=\"h1\",log=\"access\",product=\"billing\"}","hits":12},{"value":"{application=\"\",log=\"x\"}","hits":1}]}"""));
            var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

            var result = await client.GetStreamsAsync(Target(read: Reader), from, from.AddDays(7), 10, CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.False(result.Value.Truncated);
            Assert.Equal(2, result.Value.Streams.Count);
            Assert.Equal(12, result.Value.Streams[0].Hits);
            Assert.Equal(new Dictionary<string, string> { ["application"] = "web", ["host"] = "h1", ["log"] = "access", ["product"] = "billing" },
                         result.Value.Streams[0].Fields);
            Assert.Equal("", result.Value.Streams[1].Fields["application"]);

            var request = Assert.Single(handler.Requests);
            Assert.Equal("/vl/select/logsql/streams", request.RequestUri.AbsolutePath);
            Assert.Equal("*", Query(request, "query"));
            Assert.Equal("1796083200", Query(request, "start"));
            Assert.Equal("1796688000", Query(request, "end"));
            Assert.Equal("10", Query(request, "limit"));
            Assert.Equal("7", Assert.Single(request.Headers.GetValues("AccountID")));
            Assert.Equal("Basic", request.Headers.Authorization.Scheme);
        }

        [Fact]
        public async Task Streams_AsManyAsTheLimit_AreTruncated()
        {
            var (client, _) = Client(_ => Json("""{"values":[{"value":"{a=\"1\"}","hits":1},{"value":"{a=\"2\"}","hits":1}]}"""));

            var result = await client.GetStreamsAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 2, CancellationToken.None);

            Assert.True(result.Value.Truncated);
        }

        [Fact]
        public async Task Streams_ThatAreNoStreams_AreInvalidResponse()
        {
            var (client, _) = Client(_ => Json("""{"values":[{"value":"not a stream","hits":1}]}"""));

            var result = await client.GetStreamsAsync(Target(), DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, 10, CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.InvalidResponse, result.Status);
        }

        [Theory]
        [InlineData("{}", new string[0])]
        [InlineData("{a=\"x\"}", new[] { "a", "x" })]
        [InlineData("{a=\"x,y=\\\"z\\\"}\",b=\"\"}", new[] { "a", "x,y=\"z\"}", "b", "" })]
        [InlineData("{a=\"\\u041f\\x41\\101\\n\\t\\\\\"}", new[] { "a", "\u041fAA\n\t\\" })]
        [InlineData("{a=\"\\U0001F600\"}", new[] { "a", "\U0001F600" })]
        [InlineData("{a=\"Привет\"}", new[] { "a", "Привет" })]
        public void TryParseStream_ReadsGoQuotedValues(string text, string[] pairs)
        {
            Assert.True(VictoriaLogsClient.TryParseStream(text, out var fields));

            var expected = new Dictionary<string, string>();

            for (var i = 0; i < pairs.Length; i += 2)
                expected[pairs[i]] = pairs[i + 1];

            Assert.Equal(expected, fields);
        }

        [Theory]
        [InlineData("")]
        [InlineData("a=\"x\"")]
        [InlineData("{a=x}")]
        [InlineData("{a=\"x}")]
        [InlineData("{a=\"x\"b=\"y\"}")]
        [InlineData("{=\"x\"}")]
        [InlineData("{a=\"\\q\"}")]
        [InlineData("{a=\"\\uD800\"}")]
        public void TryParseStream_RefusesWhatIsNoStream(string text)
        {
            Assert.False(VictoriaLogsClient.TryParseStream(text, out _));
        }
    

        // === Queries (#2041) ===

        private static string Form(HttpRequestMessage request, string name)
        {
            var body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();

            return body.Split('&').Select(p => p.Split('=', 2))
                       .Where(p => p[0] == name).Select(p => Uri.UnescapeDataString(p[1].Replace('+', ' '))).SingleOrDefault();
        }

        [Fact]
        public async Task Query_IsAFormPost_WithTheScopeAndTheTenant_AnsweredAsRows()
        {
            string query = null, extra = null, extraStream = null;
            var (client, handler) = Client(request =>
            {
                query = Form(request, "query");
                extra = Form(request, "extra_filters");
                extraStream = Form(request, "extra_stream_filters");

                return Json("{\"product\":\"billing\",\"lines\":\"12\"}\n{\"product\":\"web\",\"lines\":\"3\",\"n\":4}\n\n");
            });

            var result = await client.QueryAsync(Target(read: Reader), "* | stats by (product) count() lines",
                new LogStoreScope("product:in(\"billing\")", "{product in (\"billing\")}"), 100, TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.False(result.Value.Truncated);
            Assert.Equal(2, result.Value.Rows.Count);
            Assert.Equal("billing", result.Value.Rows[0]["product"]);
            Assert.Equal("12", result.Value.Rows[0]["lines"]);
            Assert.Equal("4", result.Value.Rows[1]["n"]);

            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/vl/select/logsql/query", request.RequestUri.AbsolutePath);
            Assert.Equal("", request.RequestUri.Query);
            Assert.Equal("application/x-www-form-urlencoded", request.Content.Headers.ContentType.MediaType);
            Assert.Equal("* | stats by (product) count() lines", query);
            Assert.Equal("product:in(\"billing\")", extra);
            Assert.Equal("{product in (\"billing\")}", extraStream);
            Assert.Equal("7", Assert.Single(request.Headers.GetValues("AccountID")));
            Assert.Equal("3", Assert.Single(request.Headers.GetValues("ProjectID")));
            Assert.Equal($"reader:{Password}", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter)));
        }

        // The window as the query's start and end too (#2041): the store bounds the query by them whatever its text says.
        [Fact]
        public async Task Query_WithAWindow_SendsItsStartAndEnd()
        {
            string start = null, end = null;
            var (client, _) = Client(request =>
            {
                start = Form(request, "start");
                end = Form(request, "end");
                return Json("");
            });

            var scope = new LogStoreScope(null, "{product in (\"billing\")}")
            {
                Start = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc),
                End = new DateTime(2026, 12, 5, 10, 5, 0, DateTimeKind.Utc),
            };

            Assert.True((await client.QueryAsync(Target(), "*", scope, 10, TimeSpan.FromSeconds(5), CancellationToken.None)).IsOk);
            Assert.Equal("2026-12-05T10:00:00Z", start);
            Assert.Equal("2026-12-05T10:05:00Z", end);
        }

        [Fact]
        public async Task Query_WithoutAScope_SendsNoExtraFilters()
        {
            string body = null;
            var (client, _) = Client(request =>
            {
                body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json("");
            });

            var result = await client.QueryAsync(Target(), "*", LogStoreScope.None, 10, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.True(result.IsOk);
            Assert.Empty(result.Value.Rows);
            Assert.Equal("query=%2A", body);
        }

        [Fact]
        public async Task Query_MoreRowsThanAskedFor_KeepsTheFirst_AndIsTruncated()
        {
            var (client, _) = Client(_ => Json(string.Join("\n", Enumerable.Range(1, 5).Select(i => $"{{\"i\":\"{i}\"}}"))));

            var result = await client.QueryAsync(Target(), "*", LogStoreScope.None, 3, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.True(result.Value.Truncated);
            Assert.Equal(["1", "2", "3"], result.Value.Rows.Select(r => r["i"]));
        }

        [Fact]
        public async Task Query_ExactlyTheRowsAskedFor_IsNotTruncated()
        {
            var (client, _) = Client(_ => Json("{\"i\":\"1\"}\n{\"i\":\"2\"}"));

            var result = await client.QueryAsync(Target(), "*", LogStoreScope.None, 2, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.False(result.Value.Truncated);
            Assert.Equal(2, result.Value.Rows.Count);
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("[1,2]")]
        [InlineData("{\"a\":\"1\"}\n{broken")]
        public async Task Query_ThatIsNotNdjson_IsInvalidResponse(string body)
        {
            var (client, _) = Client(_ => Json(body));

            var result = await client.QueryAsync(Target(), "*", LogStoreScope.None, 10, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.InvalidResponse, result.Status);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, LogStoreCallStatus.Refused)]
        [InlineData(HttpStatusCode.TooManyRequests, LogStoreCallStatus.Busy)]
        [InlineData(HttpStatusCode.ServiceUnavailable, LogStoreCallStatus.Busy)]
        [InlineData(HttpStatusCode.Unauthorized, LogStoreCallStatus.Unauthorized)]
        [InlineData(HttpStatusCode.InternalServerError, LogStoreCallStatus.BadStatus)]
        public async Task Query_ErrorStatus_IsAStatus_TheStoresReasonKept_NeverThePassword(HttpStatusCode status, LogStoreCallStatus expected)
        {
            var (client, _) = Client(_ => Json("cannot parse `query` arg: unexpected end of query", status));

            var result = await client.QueryAsync(Target(read: Reader), "bad (((", LogStoreScope.None, 10, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(expected, result.Status);
            Assert.Contains("class short tenant 7:3", result.Message);
            Assert.DoesNotContain(Password, result.Message);

            if (expected == LogStoreCallStatus.Refused)
                Assert.Contains("cannot parse", result.Message);
        }

        [Fact]
        public async Task Query_Timeout_IsItsOwn_TheCallersCancellationIsThrown()
        {
            var handler = new FakeHandler(async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return null;
            });
            var client = new VictoriaLogsClient(new HttpClient(handler), new FakeSecrets(new() { ["short-read"] = Password }));

            var timedOut = await client.QueryAsync(Target(read: Reader), "*", LogStoreScope.None, 10, TimeSpan.FromMilliseconds(100), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.Timeout, timedOut.Status);
            Assert.DoesNotContain(Password, timedOut.Message);

            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.QueryAsync(Target(), "*", LogStoreScope.None, 10, TimeSpan.FromSeconds(30), cancelled.Token));
        }

        [Fact]
        public async Task Query_MissingSecret_SendsNothing()
        {
            var (client, handler) = Client(_ => Json(""), secrets: []);

            var result = await client.QueryAsync(Target(read: Reader), "*", LogStoreScope.None, 10, TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(LogStoreCallStatus.MissingSecret, result.Status);
            Assert.Empty(handler.Requests);
        }

        // === Deletion by filter (#2043, step 8.7) ===

        [Fact]
        public async Task StartDelete_PostsTheFilterToTheReadAddress_InTheTenant_WithTheDeleteLoginNotTheReadLogin()
        {
            string filter = null;
            var (client, handler) = Client(request =>
            {
                filter = Form(request, "filter");
                return Json("""{"task_id":"1796519614856303368"}""");
            }, secrets: new() { ["short-read"] = Password, ["short-delete"] = "delete-password" });
            var target = Target(read: Reader);
            target = new LogStoreTarget
            {
                ClassName = target.ClassName, WriteUri = target.WriteUri, AccountId = target.AccountId, ProjectId = target.ProjectId,
                StreamFields = target.StreamFields, NameField = target.NameField, ReadUri = target.ReadUri, Read = target.Read, IsBundled = false,
                Delete = new LogStoreLogin("deleter", "short-delete"),
            };

            var result = await client.StartDeleteAsync(target, "{product in (\"a\")} AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z)", CancellationToken.None);

            Assert.Equal("1796519614856303368", result.Value);
            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://store.example.com/vl/delete/run_task", request.RequestUri.GetLeftPart(UriPartial.Path));
            Assert.Equal("{product in (\"a\")} AND _time:[2026-12-01T00:00:00Z,2026-12-02T00:00:00Z)", filter);
            Assert.Equal(("7", "3"), (Assert.Single(request.Headers.GetValues("AccountID")), Assert.Single(request.Headers.GetValues("ProjectID"))));
            Assert.Equal("deleter:delete-password", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter)));
        }

        [Fact]
        public async Task TheBundledStore_IsAskedWithoutALogin_UnderItsPrefix()
        {
            var (client, handler) = Client(_ => Json("""[{"task_id":"12","tenant_ids":[{"account_id":7,"project_id":3}],"filter":"{product=~\"a\"} old","start_time":"2026-12-06T01:25:03.603689272Z"}]"""));

            var tasks = await client.GetDeleteTasksAsync(Target(bundled: true), CancellationToken.None);

            var task = Assert.Single(tasks.Value);
            Assert.Equal(("12", "{product=~\"a\"} old"), (task.TaskId, task.Filter));
            Assert.Equal([new HSMServer.Core.ProductLogs.LogTenant(7, 3)], task.Tenants);
            Assert.Equal(new DateTime(2026, 12, 6, 1, 25, 3, DateTimeKind.Utc), task.StartedAt.Value.AddTicks(-task.StartedAt.Value.Ticks % TimeSpan.TicksPerSecond));

            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("http://logs-short:9428/logs/short/delete/active_tasks", request.RequestUri.ToString());
            Assert.Null(request.Headers.Authorization);
        }

        [Fact]
        public async Task StopDelete_PostsTheTaskId_AndRefusesWhatIsNoTaskId()
        {
            var (client, handler) = Client(_ => Json("""{"status":"ok"}"""));

            Assert.True((await client.StopDeleteAsync(Target(bundled: true), "12", CancellationToken.None)).Value);

            var request = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://logs-short:9428/logs/short/delete/stop_task?task_id=12", request.RequestUri.ToString());

            await Assert.ThrowsAsync<ArgumentException>(() => client.StopDeleteAsync(Target(bundled: true), "12&task_id=13", CancellationToken.None));
        }

        [Theory]
        [InlineData("""{"task_id":"abc"}""")]
        [InlineData("""{"status":"ok"}""")]
        [InlineData("""[]""")]
        [InlineData("""not json""")]
        public async Task StartDelete_AnAnswerWithoutATaskId_IsInvalid(string body)
        {
            var (client, _) = Client(_ => Json(body));

            Assert.Equal(LogStoreCallStatus.InvalidResponse, (await client.StartDeleteAsync(Target(bundled: true), "x", CancellationToken.None)).Status);
        }

        [Fact]
        public async Task StartDelete_ARefusal_IsAStatus()
        {
            var (client, _) = Client(_ => Json("cannot parse filter: unexpected pipes", HttpStatusCode.BadRequest));

            Assert.Equal(LogStoreCallStatus.Refused, (await client.StartDeleteAsync(Target(bundled: true), "x", CancellationToken.None)).Status);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(VictoriaLogsClient.MaxLimit + 1)]
        public async Task Query_RowsOutOfRange_Throws(int rows)
        {
            var (client, _) = Client(_ => Json(""));

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                client.QueryAsync(Target(), "*", LogStoreScope.None, rows, TimeSpan.FromSeconds(5), CancellationToken.None));
        }
    }
}
