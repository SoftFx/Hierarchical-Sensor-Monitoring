using System;
using System.Collections.Generic;
using System.Linq;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache;
using HSMServer.Core.LogSensors;
using HSMServer.Core.Model;
using Xunit;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>
    /// The values the rows of a window make (#2041): merged per product and path, the paths sanitized, the streams capped,
    /// the posting rules of each sensor, and a comment that ends with the link to the window and never holds a value.
    /// </summary>
    public sealed class LogSensorResultsTests
    {
        private const string Ui = "https://logs.example.com/select/vmui";

        private static readonly DateTime End = new(2026, 12, 5, 10, 5, 0, DateTimeKind.Utc);
        private static readonly LogSensorWindow Window = new(End.AddMinutes(-5), End);

        private readonly Guid _gateway = Guid.NewGuid();
        private readonly LogSensorState _state = new();


        private LogSensorJob Job(LogSensorJobKind kind = LogSensorJobKind.Streams, LogSensorDefinition definition = null, string storageClass = "standard",
            params LogSensorProduct[] products)
        {
            products = products.Length == 0 ? [Product(_gateway, "gw", "gateway", ("gw-legacy", Tenant))] : products;
            var owners = products.SelectMany(p => p.LogNames.Select(n => (n.Name, p))).ToDictionary(n => n.Name, n => n.p, StringComparer.Ordinal);
            var period = definition is null ? TimeSpan.FromMinutes(kind == LogSensorJobKind.Credentials ? 15 : 5) : TimeSpan.FromMinutes(definition.PeriodMinutes);
            var window = kind == LogSensorJobKind.Credentials ? TimeSpan.FromHours(1) : period;

            return new LogSensorJob($"{kind}|{definition?.Id}", kind, Target(storageClass), Tenant, period, window, owners, definition is null ? null : "gateway", definition);
        }

        private LogSensorResults Results(LogSensorOptions options = null, params LogSensorDefinition[] typeSensors) =>
            new(_state, options ?? LogSensorOptions.Default,
                new Dictionary<string, LogTypeSensors> { ["gateway"] = new LogTypeSensors("gateway", typeSensors, 1) });

        private static Dictionary<string, ServerSensorValue> ByPath(Dictionary<Guid, List<ServerSensorValue>> values, Guid product) =>
            values.GetValueOrDefault(product, []).ToDictionary(v => v.Value.Path, StringComparer.Ordinal);

        private static int Int(ServerSensorValue value) => ((IntSensorValue)value.Value).Value;

        private static IReadOnlyDictionary<string, string> CredentialRow(string name, string application, string log, long lines) =>
            Row(("product", name), ("application", application), ("log", log), ("lines", lines.ToString()));


        // === Streams ===

        [Fact]
        public void Streams_MergeTheNamesOfOneProduct_PostLinesAndFailuresAboveZero_AndTheAgeOfTheLastLine()
        {
            var values = Results().Streams(Job(), Window,
            [
                StreamRow("gw", "gateway", "main", 10, "2026-12-05T10:03:00.123456789Z", failed: 2),
                StreamRow("gw-legacy", "gateway", "main", 5, "2026-12-05T10:04:00Z"),
                StreamRow("gw", "gateway", "audit", 3, "2026-12-05T10:01:00Z"),
            ], Ui);

            var paths = ByPath(values, _gateway);

            Assert.Equal(15, Int(paths[".logs/gateway/main/Lines"]));
            Assert.Equal(2, Int(paths[".logs/gateway/main/Rule failures"]));
            Assert.Equal(TimeSpan.FromMinutes(1), ((TimeSpanSensorValue)paths[".logs/gateway/main/Last line"].Value).Value);
            Assert.Equal(TimeSpan.FromMinutes(4), ((TimeSpanSensorValue)paths[".logs/gateway/audit/Last line"].Value).Value);
            Assert.False(paths.ContainsKey(".logs/gateway/audit/Rule failures"));
            Assert.All(paths.Values, v => Assert.Equal(End, v.Value.Time));
            Assert.All(paths.Values, v => Assert.True(v.Defaults.DisableTtl));
            Assert.All(paths.Values, v => Assert.Null(v.Defaults.AlertTemplate));
            Assert.Equal(Unit.Count, paths[".logs/gateway/main/Lines"].Unit);
        }

        [Fact]
        public void Streams_PostTheBytesOfTheMessages_BesideLines_MergedAsADouble_InBytes()
        {
            var results = Results();
            var values = results.Streams(Job(), Window,
            [
                StreamRow("gw", "gateway", "main", 10, "2026-12-05T10:03:00Z", bytes: "3000000000"),
                StreamRow("gw-legacy", "gateway", "main", 5, "2026-12-05T10:04:00Z", bytes: "1500"),
            ], Ui);

            var paths = ByPath(values, _gateway);
            var bytes = paths[".logs/gateway/main/Bytes"];

            // Above the largest int: kept exactly, not clamped.
            Assert.Equal(3_000_001_500d, ((DoubleSensorValue)bytes.Value).Value);
            Assert.Equal(Unit.bytes, bytes.Unit);
            Assert.Equal(End, bytes.Value.Time);
            Assert.True(bytes.Defaults.DisableTtl);
            Assert.Null(bytes.Defaults.AlertTemplate);
            Assert.StartsWith("Bytes of the messages from 10:00 to 10:05 UTC: " + Ui, bytes.Value.Comment);
            Assert.Equal(15, Int(paths[".logs/gateway/main/Lines"]));
            Assert.Equal(0, results.BytesMissing);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not a number")]
        public void AStreamRowWithoutReadableBytes_PostsItsLines_AndCountsTheBytesNotPosted(string missing)
        {
            var results = Results();
            var values = results.Streams(Job(), Window,
            [
                StreamRow("gw", "gateway", "main", 10, "2026-12-05T10:03:00Z", bytes: "100"),
                StreamRow("gw-legacy", "gateway", "main", 5, "2026-12-05T10:04:00Z", bytes: missing),
                StreamRow("gw", "gateway", "audit", 3, "2026-12-05T10:01:00Z", bytes: "40"),
            ], Ui);

            var paths = ByPath(values, _gateway);

            // A partial sum would understate the stream: its Bytes is not posted at all.
            Assert.Equal(15, Int(paths[".logs/gateway/main/Lines"]));
            Assert.False(paths.ContainsKey(".logs/gateway/main/Bytes"));
            Assert.Contains(".logs/gateway/main/Last line", paths.Keys);
            Assert.Equal(40d, ((DoubleSensorValue)paths[".logs/gateway/audit/Bytes"].Value).Value);
            Assert.Equal(1, results.BytesMissing);
        }

        [Fact]
        public void AStreamSeenEarlier_PostsOnlyItsLastLineAge_InItsOwnClass_UntilItIsForgotten()
        {
            var results = Results();
            results.Streams(Job(), Window, [StreamRow("gw", "gateway", "main", 1, "2026-12-05T10:00:00Z")], Ui);

            var later = new LogSensorWindow(Window.From.AddHours(1), Window.To.AddHours(1));
            var paths = ByPath(results.Streams(Job(), later, [], Ui), _gateway);

            Assert.Equal([".logs/gateway/main/Last line"], paths.Keys);
            Assert.Equal(TimeSpan.FromMinutes(65), ((TimeSpanSensorValue)paths[".logs/gateway/main/Last line"].Value).Value);

            Assert.Empty(results.Streams(Job(storageClass: "long"), later, [], Ui));

            var week = new LogSensorWindow(Window.From.AddDays(7).AddMinutes(5), Window.To.AddDays(7).AddMinutes(5));
            Assert.Empty(results.Streams(Job(), week, [], Ui));
        }

        [Theory]
        [InlineData("a/b", "main", ".logs/a_b/main/Lines")]
        [InlineData("a\\b", "x\ty", ".logs/a_b/x_y/Lines")]
        [InlineData("", "", ".logs/-/-/Lines")]
        [InlineData("   ", "main", ".logs/-/main/Lines")]
        [InlineData("Log sensors", "main", ".logs/Log sensors (application)/main/Lines")]
        [InlineData("Order latency", "main", ".logs/Order latency (application)/main/Lines")]
        public void StreamSegments_AreSanitized_AndKeptApartFromTheProductsOwnSensors(string application, string log, string path)
        {
            var values = Results(null, Definition("Order latency", LogSensorStat.Avg, "latency", LogSensorGroup.Product))
                .Streams(Job(), Window, [StreamRow("gw", application, log, 1)], Ui);

            Assert.Contains(path, ByPath(values, _gateway).Keys);
        }

        [Fact]
        public void ASuffixedStream_SurvivesARestart_AsOneStream_UnderItsSuffixedPath()
        {
            var latency = Definition("api", LogSensorStat.Avg, "latency", LogSensorGroup.Product);
            Results(null, latency).Credentials(Job(LogSensorJobKind.Credentials), Window, [CredentialRow("gw", "api", "main", 2)], Ui);

            // The state as a restart reads it back.
            var restored = LogSensorState.FromEntity(System.Text.Json.JsonSerializer.Deserialize<HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.LogSensorStateEntity>(
                System.Text.Json.JsonSerializer.Serialize(_state.ToEntity())));
            Assert.Equal(_state.Streams.Keys, restored.Streams.Keys);

            var next = new LogSensorWindow(Window.From.AddMinutes(15), Window.To.AddMinutes(15));
            var values = new LogSensorResults(restored, LogSensorOptions.Default,
                    new Dictionary<string, LogTypeSensors> { ["gateway"] = new LogTypeSensors("gateway", [latency], 1) })
                .Credentials(Job(LogSensorJobKind.Credentials), next, [], Ui);

            Assert.Single(restored.Streams);
            Assert.Equal([".logs/api (application)/main/Credentials in logs"], ByPath(values, _gateway).Keys);
            Assert.Equal(0, Int(ByPath(values, _gateway)[".logs/api (application)/main/Credentials in logs"]));
        }

        [Fact]
        public void AProductLevelSensorNamedLikeAStreamsApplication_MovesTheStream_WithoutASecondOne()
        {
            Results().Credentials(Job(LogSensorJobKind.Credentials), Window, [CredentialRow("gw", "api", "main", 2)], Ui);

            var next = new LogSensorWindow(Window.From.AddMinutes(15), Window.To.AddMinutes(15));
            var values = Results(null, Definition("api", LogSensorStat.Avg, "latency", LogSensorGroup.Product))
                .Credentials(Job(LogSensorJobKind.Credentials), next, [CredentialRow("gw", "api", "main", 1)], Ui);

            Assert.Single(_state.Streams);
            Assert.Equal([".logs/api (application)/main/Credentials in logs"], ByPath(values, _gateway).Keys);
            Assert.Equal(1, Int(ByPath(values, _gateway)[".logs/api (application)/main/Credentials in logs"]));
        }

        [Fact]
        public void AnApplicationOfMoreThan64Characters_IsCut()
        {
            var values = Results().Streams(Job(), Window, [StreamRow("gw", new string('a', 100), "main", 1)], Ui);

            Assert.Contains($".logs/{new string('a', 64)}/main/Lines", ByPath(values, _gateway).Keys);
        }

        [Fact]
        public void StreamsWhoseSegmentsCollide_AreMerged()
        {
            var values = Results().Streams(Job(), Window, [StreamRow("gw", "a/b", "main", 2), StreamRow("gw", "a_b", "main", 3)], Ui);

            Assert.Equal(5, Int(ByPath(values, _gateway)[".logs/a_b/main/Lines"]));
        }

        [Fact]
        public void AProduct_PostsAtMostItsCapOfStreams_AndTheRestAreCounted()
        {
            var results = Results(LogSensorOptions.Default with { MaxStreamsPerProduct = 2 });

            var values = results.Streams(Job(), Window, [StreamRow("gw", "a", "1", 1), StreamRow("gw", "b", "1", 1), StreamRow("gw", "c", "1", 1)], Ui);

            Assert.Equal(2, ByPath(values, _gateway).Keys.Count(k => k.EndsWith("/Lines")));
            Assert.Equal(1, results.Excess[_gateway]);
        }

        [Fact]
        public void TheComment_EndsWithTheLinkToTheWindow_OrSaysNoUiIsSet()
        {
            var paths = ByPath(Results().Streams(Job(), Window, [StreamRow("gw", "gateway", "main", 1)], Ui), _gateway);
            var comment = paths[".logs/gateway/main/Lines"].Value.Comment;
            var link = comment.Split(' ')[^1];

            Assert.StartsWith(Ui + "/#/?query=", link);
            Assert.Contains("g0.range_input=5m", link);
            Assert.Contains(Uri.EscapeDataString("application:=\"gateway\""), link);
            Assert.True(link.Length <= LogSensorQueries.MaxLinkLength);

            var none = ByPath(new LogSensorResults(new LogSensorState(), LogSensorOptions.Default, null)
                .Streams(Job(), Window, [StreamRow("gw", "gateway", "main", 1)], null), _gateway);
            Assert.EndsWith(LogSensorResults.NoUi, none[".logs/gateway/main/Lines"].Value.Comment);
        }

        [Fact]
        public void ALinkWithAManyNamedProduct_StaysWithin2KB_OrIsLeftOut()
        {
            var names = Enumerable.Range(0, 400).Select(i => ($"name-{i:000}-{new string('x', 20)}", Tenant)).ToArray();
            var product = Product(_gateway, "gw", "gateway", names);

            var values = Results().Streams(Job(products: product), Window, [StreamRow("gw", "gateway", "main", 1)], Ui);
            var comment = ByPath(values, _gateway)[".logs/gateway/main/Lines"].Value.Comment;

            Assert.EndsWith(LogSensorResults.NoUi, comment);
            Assert.True(comment.Length < LogSensorQueries.MaxLinkLength);
        }


        // === The credentials check ===

        [Fact]
        public void Credentials_AreCreatedOnTheFirstLine_InError_WithTheDefaultAlertAndABaseline_ThenPostedEveryWindow()
        {
            var results = Results();
            var job = Job(LogSensorJobKind.Credentials);
            var hour = new LogSensorWindow(End.AddHours(-1), End);

            Assert.Empty(results.Credentials(job, hour, [], Ui));

            var first = ByPath(results.Credentials(job, hour,
                [Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("lines", "2")),
                 Row(("product", "gw-legacy"), ("application", "gateway"), ("log", "main"), ("lines", "1"))], Ui), _gateway);

            var value = first[".logs/gateway/main/Credentials in logs"];
            Assert.Equal(3, Int(value));
            Assert.Equal(SensorStatus.Error, value.Value.Status);
            Assert.Equal(LogSensorResults.CredentialsTemplate, value.Defaults.AlertTemplate);
            Assert.Equal(hour.From, value.Defaults.Baseline.Time);
            Assert.Equal(0, ((IntSensorValue)value.Defaults.Baseline).Value);
            Assert.True(value.Defaults.DisableTtl);

            var next = new LogSensorWindow(hour.From.AddMinutes(15), hour.To.AddMinutes(15));
            var zero = ByPath(results.Credentials(job, next, [], Ui), _gateway)[".logs/gateway/main/Credentials in logs"];
            Assert.Equal(0, Int(zero));
            Assert.Equal(SensorStatus.Ok, zero.Value.Status);
            Assert.Equal(next.To, zero.Value.Time);
        }

        [Fact]
        public void TheCommentOfTheCredentialsCheck_NeverHoldsALineOrAValue()
        {
            var values = Results().Credentials(Job(LogSensorJobKind.Credentials), Window,
                [Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("lines", "1"), ("hsm_cred", "Sup3rS3cret!"))], Ui);

            var comment = ByPath(values, _gateway)[".logs/gateway/main/Credentials in logs"].Value.Comment;

            Assert.DoesNotContain("Sup3rS3cret", comment);
            Assert.DoesNotContain("Sup3rS3cret", Uri.UnescapeDataString(comment));
        }


        // === Log-based sensors ===

        [Fact]
        public void ACountDefinition_IsCreatedAboveZero_ThenPostedEveryWindow()
        {
            var definition = Definition("Errors");
            var results = Results(null, definition);
            var job = Job(LogSensorJobKind.Definition, definition);

            Assert.Empty(results.Definition(job, Window, [Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("v", "0"))], Ui));

            var first = ByPath(results.Definition(job, Window, [Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("v", "4"))], Ui), _gateway);
            Assert.Equal(4, Int(first[".logs/gateway/main/Errors"]));
            Assert.Null(first[".logs/gateway/main/Errors"].Defaults.AlertTemplate);
            Assert.Equal(Unit.Count, first[".logs/gateway/main/Errors"].Unit);

            var next = new LogSensorWindow(Window.From.AddMinutes(5), Window.To.AddMinutes(5));
            Assert.Equal(0, Int(ByPath(results.Definition(job, next, [], Ui), _gateway)[".logs/gateway/main/Errors"]));
        }

        [Theory]
        [InlineData(LogSensorStat.Avg, 30.0)]
        [InlineData(LogSensorStat.Max, 30.0)]
        [InlineData(LogSensorStat.Min, 10.0)]
        [InlineData(LogSensorStat.Sum, 40.0)]
        [InlineData(LogSensorStat.Rate, 40.0)]
        public void AStatisticOfAField_MergesTheNamesOfOneProduct(LogSensorStat stat, double expected)
        {
            var definition = Definition("Latency", stat, "latency");
            var values = Results(null, definition).Definition(Job(LogSensorJobKind.Definition, definition), Window,
            [
                Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("v", "10")),
                Row(("product", "gw-legacy"), ("application", "gateway"), ("log", "main"), ("v", "30")),
            ], Ui);

            Assert.Equal(expected, ((DoubleSensorValue)ByPath(values, _gateway)[".logs/gateway/main/Latency"].Value).Value);
        }

        [Fact]
        public void AStatisticWithoutAValue_IsNotPosted()
        {
            var definition = Definition("Latency", LogSensorStat.Min, "latency");
            var values = Results(null, definition).Definition(Job(LogSensorJobKind.Definition, definition), Window,
                [Row(("product", "gw"), ("application", "gateway"), ("log", "main"), ("v", "")), Row(("product", "gw"), ("application", "x"), ("log", "y"), ("v", "NaN"))], Ui);

            Assert.Empty(values);
        }

        [Fact]
        public void AProductLevelDefinition_IsPostedUnderTheProduct_AndItsAlertMakesAnError()
        {
            var definition = Definition("Order latency", LogSensorStat.Avg, "latency", LogSensorGroup.Product,
                alert: new LogSensorAlert(LogSensorAlertOperation.GreaterThanOrEqual, 250));
            var values = Results(null, definition).Definition(Job(LogSensorJobKind.Definition, definition), Window, [Row(("product", "gw"), ("v", "300"))], Ui);

            var value = ByPath(values, _gateway)[".logs/Order latency"];
            Assert.Equal(SensorStatus.Error, value.Value.Status);
            Assert.Equal(LogSensorResults.DefinitionTemplate, value.Defaults.AlertTemplate);
            Assert.NotNull(value.Defaults.Baseline);
            Assert.Contains(">= 250", value.Value.Comment);
            Assert.Contains(Uri.EscapeDataString("(level:error)"), value.Value.Comment);

            var ok = Results(null, definition).Definition(Job(LogSensorJobKind.Definition, definition), Window, [Row(("product", "gw"), ("v", "100"))], Ui);
            Assert.Equal(SensorStatus.Ok, ByPath(ok, _gateway)[".logs/Order latency"].Value.Status);
        }


        // === Row values ===

        [Theory]
        [InlineData("2026-12-05T10:03:00.123456789Z", 2026, 12, 5, 10, 3, 0, 1234567)]
        [InlineData("2026-12-05T10:03:00Z", 2026, 12, 5, 10, 3, 0, 0)]
        [InlineData("2026-12-05T10:03:00.5Z", 2026, 12, 5, 10, 3, 0, 5000000)]
        public void TheStoresTimes_AreReadToTheTick(string text, int y, int mo, int d, int h, int mi, int s, long ticks)
        {
            Assert.True(LogSensorResults.TryTime(text, out var time));
            Assert.Equal(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Utc).AddTicks(ticks), time);
            Assert.Equal(DateTimeKind.Utc, time.Kind);
        }

        [Fact]
        public void TheMerge_AddsCountsAndSums_TakesTheLargestOfMaximaAndAverages_AndTheSmallestOfMinima()
        {
            Assert.Equal(5, LogSensorResults.Merge(LogSensorStat.Count, 2, 3));
            Assert.Equal(3, LogSensorResults.Merge(LogSensorStat.Avg, 2, 3));
            Assert.Equal(2, LogSensorResults.Merge(LogSensorStat.Min, 2, 3));
        }
    }
}
