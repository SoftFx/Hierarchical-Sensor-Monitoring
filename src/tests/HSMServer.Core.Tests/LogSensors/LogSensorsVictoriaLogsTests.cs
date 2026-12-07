using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.Tests.ProductLogs;
using Xunit;
using Xunit.Abstractions;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    public sealed class VictoriaLogsFactAttribute : FactAttribute
    {
        public const string Image = "victoriametrics/victoria-logs:v1.55.0";

        public VictoriaLogsFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HSM_VICTORIALOGS_TESTS") != "1")
                Skip = $"Set HSM_VICTORIALOGS_TESTS=1 to run the sensors from logs against a real VictoriaLogs ({Image}, through Docker)";
        }
    }


    /// <summary>The cost of the credentials check over about a million lines: minutes of ingestion, so gated twice.</summary>
    public sealed class VictoriaLogsPerformanceFactAttribute : FactAttribute
    {
        public VictoriaLogsPerformanceFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HSM_VICTORIALOGS_TESTS") != "1" || Environment.GetEnvironmentVariable("HSM_VICTORIALOGS_PERF") != "1")
                Skip = "Set HSM_VICTORIALOGS_TESTS=1 and HSM_VICTORIALOGS_PERF=1 to time the credentials check over a million lines";
        }
    }


    /// <summary>One VictoriaLogs container for the class, on a free local port, removed at the end.</summary>
    public sealed class VictoriaLogsContainer : IAsyncLifetime
    {
        public string Id { get; private set; }

        public Uri Address { get; private set; }

        public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromMinutes(5) };


        public async Task InitializeAsync()
        {
            if (Environment.GetEnvironmentVariable("HSM_VICTORIALOGS_TESTS") != "1")
                return;

            Id = Docker($"run -d --rm -p 127.0.0.1::9428 {VictoriaLogsFactAttribute.Image} -retentionPeriod=30d").Trim();
            var port = Docker($"port {Id} 9428").Trim().Split('\n')[0].Split(':')[^1].Trim();
            Address = new Uri($"http://127.0.0.1:{port}");

            for (var i = 0; i < 100; i++)
            {
                try
                {
                    using var health = await Http.GetAsync(new Uri(Address, "/health"));

                    if (health.IsSuccessStatusCode)
                        return;
                }
                catch (HttpRequestException)
                {
                }

                await Task.Delay(200);
            }

            throw new InvalidOperationException($"VictoriaLogs did not start at {Address}");
        }

        public Task DisposeAsync()
        {
            if (Id is not null)
                Docker($"rm -f {Id}");

            Http.Dispose();
            return Task.CompletedTask;
        }


        public LogStoreTarget Target(uint account = 0, uint project = 0) => new()
        {
            ClassName = "standard",
            WriteUri = new Uri(Address, "/insert/jsonline"),
            AccountId = account,
            ProjectId = project,
            StreamFields = LogStoreOptions.BundledStreamFields,
            NameField = LogStoreOptions.BundledNameField,
            ReadUri = Address,
            UiUri = new Uri("https://logs.example.com/vmui/"),
            IsBundled = false,
        };

        public VictoriaLogsClient Client() => new(new HttpClient(), new NoSecrets());

        /// <summary>Writes lines into a tenant, as the hosts do (product, host, application, log are the stream fields), and makes them searchable.</summary>
        public async Task WriteAsync(LogTenant tenant, IEnumerable<IReadOnlyDictionary<string, object>> lines)
        {
            var body = new StringBuilder();
            var count = 0;

            foreach (var line in lines)
            {
                body.Append(JsonSerializer.Serialize(line)).Append('\n');

                if (++count % 50_000 == 0)
                {
                    await PostAsync(tenant, body.ToString());
                    body.Clear();
                }
            }

            if (body.Length > 0)
                await PostAsync(tenant, body.ToString());

            using var flush = await Http.PostAsync(new Uri(Address, "/internal/force_flush"), null);
            flush.EnsureSuccessStatusCode();
        }

        private async Task PostAsync(LogTenant tenant, string body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(Address, "/insert/jsonline?_stream_fields=product,host,application,log&_time_field=_time&_msg_field=_msg"))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/stream+json"),
            };
            request.Headers.Add("AccountID", tenant.AccountId.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("ProjectID", tenant.ProjectId.ToString(CultureInfo.InvariantCulture));

            using var response = await Http.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        public void Pause() => Docker($"pause {Id}");

        public void Unpause() => Docker($"unpause {Id}");

        public static Dictionary<string, object> Line(string product, string application, string log, DateTime time, string message,
            params (string Key, object Value)[] fields)
        {
            var line = new Dictionary<string, object>
            {
                ["_time"] = time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["product"] = product,
                ["host"] = "h1",
                ["_msg"] = message,
            };

            if (application is not null)
                line["application"] = application;

            if (log is not null)
                line["log"] = log;

            foreach (var (key, value) in fields)
                line[key] = value;

            return line;
        }

        private static string Docker(string arguments)
        {
            using var process = Process.Start(new ProcessStartInfo("docker", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"docker {arguments}: {error}");

            return output;
        }


        private sealed class NoSecrets : ILogStoreSecrets
        {
            public bool TryRead(string name, out string value)
            {
                value = null;
                return false;
            }
        }
    }


    /// <summary>
    /// The sensors from logs against a real VictoriaLogs (#2041): the windows are half-open and tenant-isolated, the scope
    /// selects the products' lines, the credentials corpus runs in the store's own RE2, each statistic is answered, a
    /// query the store cannot parse is refused, a long scope is accepted, a paused store times out and the next tick
    /// catches up, and the cost of the credentials check over a million lines. Docker runs as a child process, so the
    /// class runs alone (see <see cref="VectorAloneCollection"/>).
    /// </summary>
    [Collection(VectorAloneCollection.Name)]
    public sealed class LogSensorsVictoriaLogsTests(VictoriaLogsContainer store, ITestOutputHelper output) : IClassFixture<VictoriaLogsContainer>
    {
        private static readonly TimeSpan Five = TimeSpan.FromMinutes(5);

        // An hour aligned to every period, two hours back: inside the store's retention, never in the future.
        private static readonly DateTime Base = LogSensorPlanner.Floor(DateTime.UtcNow - TimeSpan.FromHours(2), TimeSpan.FromHours(1));


        [VictoriaLogsFact]
        public async Task Streams_ThroughTheScheduler_AreCountedHalfOpen_InTheirTenantOnly_AndScopedToTheProductsNames()
        {
            var product = Guid.NewGuid();
            var name = Unique("gw");
            var other = Unique("other");

            await store.WriteAsync(Tenant,
            [
                VictoriaLogsContainer.Line(name, "gateway", "main", Base, "first é"),
                VictoriaLogsContainer.Line(name, "gateway", "main", Base + Five - TimeSpan.FromMilliseconds(1), "last of the window"),
                VictoriaLogsContainer.Line(name, "gateway", "main", Base + Five, "next window"),
                VictoriaLogsContainer.Line(name, "gateway", "main", Base + TimeSpan.FromMinutes(1), "a rule failed", ("hsm_rule_failed", "parse_json")),
                VictoriaLogsContainer.Line(name, null, null, Base + TimeSpan.FromMinutes(2), "no application, no log"),
                VictoriaLogsContainer.Line(other, "gateway", "main", Base + TimeSpan.FromMinutes(1), "another product"),
            ]);
            await store.WriteAsync(new LogTenant(1, 0), [VictoriaLogsContainer.Line(name, "gateway", "main", Base, "another tenant")]);

            var values = new RecordingValues();
            var client = new RowsSeen(store.Client());
            var scheduler = new LogSensorScheduler(new LogStoreOptions { Mode = LogStoreMode.Existing, Targets = [store.Target()] }, client, null,
                () => Inputs([Product(product, name)]), values, null, null, () => Base + TimeSpan.FromMinutes(7.5));

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.Equal(0, scheduler.TakeCounters().FailedQueries);
            Assert.Equal(3, values.Int(product, ".logs/gateway/main/Lines"));
            Assert.Equal(1, values.Int(product, ".logs/gateway/main/Rule failures"));
            Assert.Equal(1, values.Int(product, ".logs/-/-/Lines"));
            // UTF-8 bytes of the messages, not characters: "first é" is 8 bytes, then 18 and 13.
            Assert.Equal(39d, ((DoubleSensorValue)values.Last(product, ".logs/gateway/main/Bytes")).Value);
            Assert.Equal(22d, ((DoubleSensorValue)values.Last(product, ".logs/-/-/Bytes")).Value);
            Assert.Equal(TimeSpan.FromMilliseconds(1),
                ((TimeSpanSensorValue)values.Last(product, ".logs/gateway/main/Last line")).Value);

            // The scope is the store's: it answers no row of the other product (whose lines are in the window), not the
            // scheduler dropping rows of names it does not own.
            Assert.Contains(client.Rows, r => r.GetValueOrDefault("product") == name);
            Assert.DoesNotContain(client.Rows, r => r.GetValueOrDefault("product") == other);
        }

        [VictoriaLogsFact]
        public async Task TheCredentialsCorpus_InTheStoresRe2_CountsEveryPositiveOnce_AndNoNegative()
        {
            var name = Unique("corpus");
            var lines = CredentialCorpus.Positives.Select((p, i) => VictoriaLogsContainer.Line(name, $"p{i}", "main", Base + TimeSpan.FromSeconds(i), p.Line))
                .Concat(CredentialCorpus.Negatives.Select((n, i) => VictoriaLogsContainer.Line(name, $"n{i}", "main", Base + TimeSpan.FromSeconds(i), n.Line)))
                .ToList();
            await store.WriteAsync(Tenant, lines);

            var rows = await QueryAsync(LogSensorQueries.Credentials("product", CredentialPatterns.Default, Base, Base + TimeSpan.FromHours(1)), name);
            var counted = rows.ToDictionary(r => r["application"], r => long.Parse(r["lines"], CultureInfo.InvariantCulture));

            var missed = CredentialCorpus.Positives.Select((p, i) => (p, i)).Where(x => counted.GetValueOrDefault($"p{x.i}") != 1).Select(x => x.p.Reason).ToList();
            var wrong = CredentialCorpus.Negatives.Select((n, i) => (n, i)).Where(x => counted.ContainsKey($"n{x.i}")).Select(x => x.n.Reason).ToList();

            Assert.True(missed.Count == 0, "Positives not counted once: " + string.Join("; ", missed));
            Assert.True(wrong.Count == 0, "Negatives counted: " + string.Join("; ", wrong));
        }

        [VictoriaLogsFact]
        public async Task EveryStatistic_IsAnsweredByTheStore_OverTheLinesWithTheField()
        {
            var name = Unique("stats");
            await store.WriteAsync(Tenant,
            [
                VictoriaLogsContainer.Line(name, "api", "main", Base, "a", ("level", "error"), ("latency", 10)),
                VictoriaLogsContainer.Line(name, "api", "main", Base + TimeSpan.FromMinutes(1), "b", ("level", "error"), ("latency", 30)),
                VictoriaLogsContainer.Line(name, "api", "main", Base + TimeSpan.FromMinutes(2), "c", ("level", "error")),
                VictoriaLogsContainer.Line(name, "api", "main", Base + TimeSpan.FromMinutes(3), "d", ("level", "info"), ("latency", 1000)),
            ]);

            async Task<double> Stat(LogSensorStat stat, string field)
            {
                var definition = Definition("S", stat, field);
                var row = Assert.Single(await QueryAsync(LogSensorQueries.Definition("product", definition, Base, Base + Five), name));
                return double.Parse(row[LogSensorQueries.Value], CultureInfo.InvariantCulture);
            }

            Assert.Equal(3, await Stat(LogSensorStat.Count, null));
            Assert.Equal(40, await Stat(LogSensorStat.Sum, "latency"));
            Assert.Equal(10, await Stat(LogSensorStat.Min, "latency"));
            Assert.Equal(30, await Stat(LogSensorStat.Max, "latency"));
            Assert.Equal(20, await Stat(LogSensorStat.Avg, "latency"));
            Assert.Equal(3 / 300d, await Stat(LogSensorStat.Rate, null), 6);
            Assert.Equal(40 / 300d, await Stat(LogSensorStat.Rate, "latency"), 6);

            // No line matches: no row, so no value.
            var none = Definition("S") with { Filter = "level:fatal" };
            Assert.Empty(await QueryAsync(LogSensorQueries.Definition("product", none, Base, Base + Five), name));
        }

        // A filter that closes the parentheses the server puts it in (the validator refuses it; here it reaches the scheduler
        // as if a stored row held it) cannot count lines outside the window: the store bounds the query by the window's
        // start and end as well.
        [VictoriaLogsFact]
        public async Task AFilterThatEscapesItsParentheses_StillCountsOnlyTheWindow()
        {
            var product = Guid.NewGuid();
            var name = Unique("escape");
            await store.WriteAsync(Tenant,
            [
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(1), "in the window", ("level", "error")),
                VictoriaLogsContainer.Line(name, "app", "main", Base - TimeSpan.FromMinutes(30), "before", ("level", "info")),
                VictoriaLogsContainer.Line(name, "app", "main", Base - TimeSpan.FromMinutes(40), "before", ("level", "info")),
            ]);

            var escape = Definition("Escape", group: LogSensorGroup.Product) with { Filter = "level:error) OR * OR (level:error" };
            Assert.NotNull(LogSensorValidator.CheckFilter(escape.Filter));

            var values = new RecordingValues();
            var scheduler = new LogSensorScheduler(new LogStoreOptions { Mode = LogStoreMode.Existing, Targets = [store.Target()] }, store.Client(), null,
                () => Inputs([Product(product, name, "gateway")], ("gateway", [escape])), values, null, null, () => Base + TimeSpan.FromMinutes(7.5));

            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.Equal(0, scheduler.TakeCounters().FailedQueries);
            Assert.Equal(1, values.Int(product, ".logs/Escape"));
        }

        [VictoriaLogsFact]
        public async Task AQueryTheStoreCannotParse_IsRefused_AndAScopeOf12KbIsAccepted()
        {
            var client = store.Client();
            var target = store.Target();
            var bad = Definition("S") with { Filter = "level:(" };

            var refused = await client.QueryAsync(target, LogSensorQueries.Definition("product", bad, Base, Base + Five), LogStoreScope.None,
                LogSensorQueries.RowLimit + 1, TimeSpan.FromSeconds(10), default);
            Assert.Equal(LogStoreCallStatus.Refused, refused.Status);

            var names = Enumerable.Range(0, 400).Select(i => $"product-with-a-long-name-{i:D4}").ToList();
            var scope = Assert.Single(LogSensorQueries.Scopes(target, names, 16 * 1024));
            Assert.True(Encoding.UTF8.GetByteCount(scope.ExtraStreamFilters) > 12 * 1024);

            var accepted = await client.QueryAsync(target, LogSensorQueries.Streams("product", Base, Base + Five), scope, LogSensorQueries.RowLimit + 1,
                TimeSpan.FromSeconds(10), default);
            Assert.True(accepted.IsOk, accepted.Message);
        }

        [VictoriaLogsFact]
        public async Task APausedStore_TimesOut_AndTheNextTickCatchesUpTheMissedWindow()
        {
            var product = Guid.NewGuid();
            var name = Unique("pause");
            await store.WriteAsync(Tenant,
            [
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(1), "w0"),
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(6), "w1"),
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(7), "w1"),
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(11), "w2"),
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(12), "w2"),
                VictoriaLogsContainer.Line(name, "app", "main", Base + TimeSpan.FromMinutes(13), "w2"),
            ]);

            var now = Base + TimeSpan.FromMinutes(7.5);
            var values = new RecordingValues();
            var options = LogSensorOptions.Default with { QueryTimeout = TimeSpan.FromSeconds(2) };
            var scheduler = new LogSensorScheduler(new LogStoreOptions { Mode = LogStoreMode.Existing, Targets = [store.Target()] }, store.Client(), null,
                () => Inputs([Product(product, name)]), values, null, options, () => now);
            var job = LogSensorPlanner.StreamsKey("standard", Tenant);

            await scheduler.TickAsync();
            Assert.Equal(Base + Five, scheduler.CursorOf(job));

            store.Pause();

            try
            {
                now += Five;
                await scheduler.TickAsync();

                Assert.True(scheduler.TakeCounters().FailedQueries > 0);
                Assert.StartsWith("Timeout", Assert.Single(scheduler.Targets()).LastError);
                Assert.Equal(Base + Five, scheduler.CursorOf(job));
            }
            finally
            {
                store.Unpause();
            }

            now += Five;
            await scheduler.TickAsync();
            await scheduler.WhenPosted();

            Assert.Equal(Base + TimeSpan.FromMinutes(15), scheduler.CursorOf(job));
            Assert.Equal([1, 2, 3], values.Ints(product, ".logs/app/main/Lines"));
            Assert.Null(Assert.Single(scheduler.Targets()).LastError);
        }

        [VictoriaLogsPerformanceFact]
        public async Task TheCredentialsCheck_OverAMillionLines_IsTimed()
        {
            const int total = 1_000_000;
            var name = Unique("perf");
            var random = new Random(2041);
            var planted = 0;

            IEnumerable<IReadOnlyDictionary<string, object>> Lines()
            {
                for (var i = 0; i < total; i++)
                {
                    var time = Base + TimeSpan.FromMilliseconds(i * 3600_000d / total);
                    var message = (i % 1000) switch
                    {
                        0 => $"{{\"user\":\"u{i}\",\"password\":\"real-pass-{i}\"}}",
                        < 50 => $"8=FIX.4.4|35=D|49=CLIENT|56=BROKER|11=ord{i}|55=EURUSD|54=1|38={random.Next(1, 100)}|10=123",
                        < 100 => $"{{\"user\":\"u{i}\",\"password\":\"***\",\"action\":\"login\"}}",
                        _ => $"{{\"level\":\"info\",\"path\":\"/api/orders/{i}\",\"latency\":{random.Next(1, 500)},\"user\":\"u{i % 5000}\",\"status\":200}}",
                    };

                    if (i % 1000 == 0)
                        planted++;

                    yield return VictoriaLogsContainer.Line(name, $"app{i % 10}", "main", time, message);
                }
            }

            var ingest = Stopwatch.StartNew();
            await store.WriteAsync(Tenant, Lines());
            output.WriteLine($"Ingested {total} lines in {ingest.Elapsed.TotalSeconds:0.0} s");

            var query = LogSensorQueries.Credentials("product", CredentialPatterns.Default, Base, Base + TimeSpan.FromHours(1));
            var times = new List<double>();
            long counted = 0;

            for (var run = 0; run < 3; run++)
            {
                var watch = Stopwatch.StartNew();
                var rows = await QueryAsync(query, name, TimeSpan.FromMinutes(2));
                times.Add(watch.Elapsed.TotalMilliseconds);
                counted = rows.Sum(r => long.Parse(r["lines"], CultureInfo.InvariantCulture));
            }

            output.WriteLine($"The credentials check over {total} lines (an hour): {string.Join(", ", times.Select(t => $"{t:0} ms"))}; counted {counted} of {planted} planted");
            Assert.Equal(planted, counted);
        }


        // A saved query of a product type (#2043) as the log catalog gives it per store: the store parses it, and it reads
        // only the product's lines although the read sees the whole tenant; the filter and the query side by side (what a
        // reader would compose without the parentheses) take the other product's 'panic' line in.
        [VictoriaLogsFact]
        public async Task ASavedQuery_LimitedToTheProduct_ParsesInTheStore_AndReadsOnlyTheProductsLines()
        {
            var name = Unique("saved");
            var other = Unique("other");
            var mark = Unique("case");
            await store.WriteAsync(Tenant,
            [
                VictoriaLogsContainer.Line(name, "api", "main", Base, "error one", ("case", mark)),
                VictoriaLogsContainer.Line(name, "api", "main", Base + TimeSpan.FromMinutes(1), "panic two", ("case", mark)),
                VictoriaLogsContainer.Line(name, "api", "main", Base + TimeSpan.FromMinutes(2), "info three", ("case", mark)),
                VictoriaLogsContainer.Line(other, "api", "main", Base + TimeSpan.FromMinutes(1), "panic four", ("case", mark)),
                VictoriaLogsContainer.Line(other, "api", "main", Base + TimeSpan.FromMinutes(2), "error | five", ("case", mark)),
            ]);

            var filter = HSMServer.Core.ProductLogs.LogsQl.LogsQlFilter.NameFilter("product", LogStoreOptions.BundledStreamFields, [name]);
            var query = $"case:\"{mark}\" error or case:\"{mark}\" panic";

            async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> Read(string text)
            {
                var answer = await store.Client().QueryAsync(store.Target(), "_time:1d " + text, LogStoreScope.None, 100, TimeSpan.FromSeconds(30), default);
                Assert.True(answer.IsOk, $"{text}: {answer.Status}: {answer.Message}");
                return answer.Value.Rows;
            }

            var plain = await Read(HSMServer.Core.ProductLogs.LogsQl.LogsQlFilter.ScopeQuery(filter, query));
            Assert.Equal(["error one", "panic two"], plain.Select(r => r["_msg"]).Order());
            Assert.All(plain, r => Assert.Equal(name, r["product"]));

            var counted = Assert.Single(await Read(HSMServer.Core.ProductLogs.LogsQl.LogsQlFilter.ScopeQuery(filter, query + " | stats count() lines")));
            Assert.Equal("2", counted["lines"]);

            // A pipe in a quoted string is text: the scope still holds.
            var quoted = await Read(HSMServer.Core.ProductLogs.LogsQl.LogsQlFilter.ScopeQuery(filter,
                $"case:\"{mark}\" \"error | five\" or case:\"{mark}\" panic | limit 10"));
            Assert.Equal(["panic two"], quoted.Select(r => r["_msg"]));

            var sideBySide = await Read($"{filter} {query}");
            Assert.Contains(sideBySide, r => r["product"] == other);
        }

        private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..20];

        private async Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string query, string name, TimeSpan? timeout = null)
        {
            var client = store.Client();
            var target = store.Target();
            var scope = Assert.Single(LogSensorQueries.Scopes(target, [name], 8 * 1024));

            var result = await client.QueryAsync(target, query, scope, LogSensorQueries.RowLimit + 1, timeout ?? TimeSpan.FromSeconds(30), default);

            Assert.True(result.IsOk, $"{result.Status}: {result.Message}");
            return result.Value.Rows;
        }


        // The real client, keeping every row the store answered.
        private sealed class RowsSeen(ILogStoreClient inner) : ILogStoreClient
        {
            public ConcurrentQueue<IReadOnlyDictionary<string, string>> Rows { get; } = new();

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => inner.GetHealthAsync(target, token);

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                CancellationToken token) => inner.GetFieldValuesAsync(target, field, fromUtc, toUtc, limit, token);

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => inner.GetDropCountersAsync(target, token);

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token) =>
                inner.GetStreamsAsync(target, fromUtc, toUtc, limit, token);

            public async Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                CancellationToken token)
            {
                var answer = await inner.QueryAsync(target, query, scope, maxRows, timeout, token);

                if (answer.IsOk)
                    foreach (var row in answer.Value.Rows)
                        Rows.Enqueue(row);

                return answer;
            }
        }


        private sealed class RecordingValues : IServerSensorValues
        {
            private readonly ConcurrentQueue<(Guid Product, ServerSensorValue Value)> _posted = new();

            public IReadOnlyList<ServerSensorValue> All() => [.. _posted.Select(p => p.Value)];

            public SensorValueBase Last(Guid product, string path) =>
                _posted.Where(p => p.Product == product && p.Value.Value.Path == path).Select(p => p.Value.Value).Last();

            public long Int(Guid product, string path) => ((IntSensorValue)Last(product, path)).Value;

            // The values of a window, without the baseline a created sensor starts with.
            public IReadOnlyList<int> Ints(Guid product, string path) =>
                [.. _posted.Where(p => p.Product == product && p.Value.Value.Path == path).Select(p => ((IntSensorValue)p.Value.Value).Value)];

            public Task<Dictionary<string, string>> AddServerValuesAsync(Guid productId, IReadOnlyList<ServerSensorValue> values, CancellationToken token = default)
            {
                foreach (var value in values)
                    _posted.Enqueue((productId, value));

                return Task.FromResult(new Dictionary<string, string>());
            }
        }
    }
}
