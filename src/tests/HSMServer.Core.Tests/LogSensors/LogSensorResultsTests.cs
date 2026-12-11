using System;
using System.Collections.Generic;
using System.Linq;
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


        private LogSensorJob Job(string storageClass = "standard", params LogSensorProduct[] products)
        {
            products = products.Length == 0 ? [Product(_gateway, "gw", ("gw-legacy", Tenant))] : products;
            var owners = products.SelectMany(p => p.LogNames.Select(n => (n.Name, p))).ToDictionary(n => n.Name, n => n.p, StringComparer.Ordinal);

            return new LogSensorJob(LogSensorPlanner.StreamsKey(storageClass, Tenant), Target(storageClass), Tenant, TimeSpan.FromMinutes(5), owners);
        }

        private LogSensorResults Results(LogSensorOptions options = null) => new(_state, options ?? LogSensorOptions.Default);

        private static Dictionary<string, ServerSensorValue> ByPath(Dictionary<Guid, List<ServerSensorValue>> values, Guid product) =>
            values.GetValueOrDefault(product, []).ToDictionary(v => v.Value.Path, StringComparer.Ordinal);

        private static int Int(ServerSensorValue value) => ((IntSensorValue)value.Value).Value;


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
        [InlineData("Log sensors", "main", ".logs/Log sensors (module)/main/Lines")]
        [InlineData("Order latency", "main", ".logs/Order latency/main/Lines")]
        public void StreamSegments_AreSanitized_AndKeptApartFromTheProductsDiagnostic(string module, string kind, string path)
        {
            var values = Results().Streams(Job(), Window, [StreamRow("gw", module, kind, 1)], Ui);

            Assert.Contains(path, ByPath(values, _gateway).Keys);
        }

        [Fact]
        public void AModuleNamedLikeTheDiagnostic_SurvivesARestart_AsOneStream_UnderItsSuffixedPath()
        {
            Results().Streams(Job(), Window, [StreamRow("gw", "Log sensors", "main", 2, "2026-12-05T10:04:00Z")], Ui);

            // The state as a restart reads it back.
            var restored = LogSensorState.FromEntity(System.Text.Json.JsonSerializer.Deserialize<HSMDatabase.AccessManager.DatabaseEntities.ProductLogs.LogSensorStateEntity>(
                System.Text.Json.JsonSerializer.Serialize(_state.ToEntity())));
            Assert.Equal(_state.Streams.Keys, restored.Streams.Keys);

            var next = new LogSensorWindow(Window.From.AddMinutes(5), Window.To.AddMinutes(5));
            var values = new LogSensorResults(restored, LogSensorOptions.Default).Streams(Job(), next, [], Ui);

            Assert.Single(restored.Streams);
            Assert.Equal([".logs/Log sensors (module)/main/Last line"], ByPath(values, _gateway).Keys);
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
            Assert.Contains(Uri.EscapeDataString("module:=\"gateway\""), link);
            Assert.True(link.Length <= LogSensorQueries.MaxLinkLength);

            var none = ByPath(new LogSensorResults(new LogSensorState(), LogSensorOptions.Default)
                .Streams(Job(), Window, [StreamRow("gw", "gateway", "main", 1)], null), _gateway);
            Assert.EndsWith(LogSensorResults.NoUi, none[".logs/gateway/main/Lines"].Value.Comment);
        }

        [Fact]
        public void ALinkWithAManyNamedProduct_StaysWithin2KB_OrIsLeftOut()
        {
            var names = Enumerable.Range(0, 400).Select(i => ($"name-{i:000}-{new string('x', 20)}", Tenant)).ToArray();
            var product = Product(_gateway, "gw", names);

            var values = Results().Streams(Job(products: product), Window, [StreamRow("gw", "gateway", "main", 1)], Ui);
            var comment = ByPath(values, _gateway)[".logs/gateway/main/Lines"].Value.Comment;

            Assert.EndsWith(LogSensorResults.NoUi, comment);
            Assert.True(comment.Length < LogSensorQueries.MaxLinkLength);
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
    }
}
