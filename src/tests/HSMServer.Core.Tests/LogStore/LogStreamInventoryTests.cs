using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.LogStore
{
    // The observed stream inventory (#2042, decision D3): the streams of the last 7 days of every class and tenant,
    // grouped by (name, application, log) with the hosts' lines added up; a class and tenant that fails keeps its last
    // read; one whose stream fields cannot tell logs apart is unavailable without a request.
    public class LogStreamInventoryTests
    {
        private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);


        private static LogStoreTarget Target(string storageClass, uint account, string nameField = "product", params string[] streamFields) => new()
        {
            ClassName = storageClass,
            WriteUri = new Uri($"https://{storageClass}.example.com"),
            AccountId = account,
            ProjectId = 0,
            StreamFields = streamFields.Length > 0 ? streamFields : ["product", "host", "application", "log"],
            NameField = nameField,
            ReadUri = new Uri($"https://{storageClass}.example.com"),
            IsBundled = false,
        };

        private static LogStoreOptions Options(params LogStoreTarget[] targets) => new() { Mode = LogStoreMode.Existing, Targets = targets };

        private static LogStoreStream Stream(string product, string host, string application, string log, long hits) =>
            new(new Dictionary<string, string> { ["product"] = product, ["host"] = host, ["application"] = application, ["log"] = log }, hits);


        private sealed class FakeClient : ILogStoreClient
        {
            public Func<LogStoreTarget, LogStoreResult<LogStoreStreams>> Answer { get; set; }

            public List<(LogStoreTarget Target, DateTime From, DateTime To, int Limit)> Calls { get; } = [];

            public Task<LogStoreResult<LogStoreStreams>> GetStreamsAsync(LogStoreTarget target, DateTime fromUtc, DateTime toUtc, int limit, CancellationToken token)
            {
                Calls.Add((target, fromUtc, toUtc, limit));
                return Task.FromResult(Answer(target));
            }

            public Task<LogStoreResult<LogStoreHealth>> GetHealthAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreFieldValues>> GetFieldValuesAsync(LogStoreTarget target, string field, DateTime fromUtc, DateTime toUtc, int limit,
                                                                                 CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreDropCounters>> GetDropCountersAsync(LogStoreTarget target, CancellationToken token) => throw new NotSupportedException();

            public Task<LogStoreResult<LogStoreRows>> QueryAsync(LogStoreTarget target, string query, LogStoreScope scope, int maxRows, TimeSpan timeout,
                                                                 CancellationToken token) => throw new NotSupportedException();
        }

        private static LogStoreResult<LogStoreStreams> Streams(params LogStoreStream[] streams) =>
            LogStoreResult<LogStoreStreams>.Ok(new LogStoreStreams(streams, false));


        [Fact]
        public async Task TheStreamsOfAClassAndTenant_AreGroupedByNameApplicationAndLog_TheHostsAddedUp()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient
            {
                Answer = _ => Streams(
                    Stream("billing", "h1", "gateway", "fix", 10),
                    Stream("billing", "h2", "gateway", "fix", 5),
                    Stream("billing", "h1", "gateway", "main", 1),
                    Stream("web", "h1", "nginx", "access", 7)),
            };

            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now);

            var snapshot = inventory.Last;
            Assert.Equal(Now, snapshot.ObservedAt);

            Assert.Equal(
            [
                new ObservedLog("short", new LogTenant(0, 0), "billing", "gateway", "fix", 15),
                new ObservedLog("short", new LogTenant(0, 0), "billing", "gateway", "main", 1),
            ], snapshot.Of(new LogTenant(0, 0), "billing"));

            Assert.Single(snapshot.Of(new LogTenant(0, 0), "web"));
            Assert.Empty(snapshot.Of(new LogTenant(1, 0), "billing"));

            var call = Assert.Single(client.Calls);
            Assert.Equal(Now - TimeSpan.FromDays(7), call.From);
            Assert.Equal(Now, call.To);
            Assert.Equal(LogStreamInventory.StreamLimit, call.Limit);
        }

        [Fact]
        public async Task EveryClassAndTenant_IsReadOnItsOwn_UnderItsOwnNameField()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient
            {
                Answer = t => t.ClassName == "long"
                    ? Streams(new LogStoreStream(new Dictionary<string, string> { ["service"] = "billing", ["application"] = "gw", ["log"] = "audit" }, 3))
                    : Streams(Stream("billing", "h", "gw", "fix", 2)),
            };

            await inventory.RefreshAsync(Options(Target("short", 0), Target("long", 0, "service", "service", "application", "log")), client, default, Now);

            Assert.Equal(["long", "short"], inventory.Last.Of(new LogTenant(0, 0), "billing").Select(l => l.Class).Order());
        }

        [Fact]
        public async Task AFailure_KeepsTheLastSnapshot()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient { Answer = _ => Streams(Stream("billing", "h", "gw", "fix", 2)) };

            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now);
            var last = inventory.Last;

            client.Answer = _ => LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.Unreachable, "away");
            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now.AddHours(1));

            Assert.Same(last, inventory.Last);
            Assert.Equal(Now, inventory.Last.ObservedAt);
        }

        [Fact]
        public async Task OneClassFailing_KeepsItsLastRead_AndTheOthersAreReadAgain()
        {
            var inventory = new LogStreamInventory();
            var options = Options(Target("short", 0), Target("long", 0));
            var client = new FakeClient { Answer = t => Streams(Stream("billing", "h", "gw", t.ClassName, 1)) };

            await inventory.RefreshAsync(options, client, default, Now);

            client.Answer = t => t.ClassName == "long"
                ? LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.Timeout, "slow")
                : Streams(Stream("billing", "h", "gw", "short", 9));
            await inventory.RefreshAsync(options, client, default, Now.AddHours(1));

            var logs = inventory.Last.Of(new LogTenant(0, 0), "billing");
            Assert.Equal(9, logs.Single(l => l.Class == "short").Lines);
            Assert.Equal(1, logs.Single(l => l.Class == "long").Lines);
            Assert.Equal(Now, inventory.Last.TargetOf("long", new LogTenant(0, 0)).ObservedAt);
            Assert.Equal(Now.AddHours(1), inventory.Last.ObservedAt);
        }

        [Fact]
        public async Task AFirstReadThatFails_ListsTheTargetAsUnavailable_WithTheStatusOnly()
        {
            var inventory = new LogStreamInventory();
            var options = Options(Target("short", 0), Target("long", 0));
            var client = new FakeClient
            {
                Answer = t => t.ClassName == "long"
                    ? LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.Refused, "https://reader:secret@long.example.com answered 400")
                    : Streams(Stream("billing", "h", "gw", "fix", 1)),
            };

            await inventory.RefreshAsync(options, client, default, Now);

            var refused = inventory.Last.TargetOf("long", new LogTenant(0, 0));
            Assert.NotNull(refused);
            Assert.Null(refused.ObservedAt);
            Assert.Equal("the streams could not be read (Refused)", refused.Unavailable);
            Assert.Empty(refused.Logs);
            Assert.Null(inventory.Last.TargetOf("short", new LogTenant(0, 0)).Unavailable);

            // Nothing answers at all on the first read: both are listed, still never read.
            client.Answer = _ => LogStoreResult<LogStoreStreams>.Fail(LogStoreCallStatus.Unreachable, "away");
            var fresh = new LogStreamInventory();
            await fresh.RefreshAsync(options, client, default, Now);

            Assert.All(new[] { "short", "long" }, c => Assert.Equal("the streams could not be read (Unreachable)", fresh.Last.TargetOf(c, new LogTenant(0, 0)).Unavailable));
            Assert.Null(fresh.Last.ObservedAt);
        }

        [Fact]
        public async Task AClientThatThrows_IsAFailure_NotACrash()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient { Answer = _ => throw new InvalidOperationException("boom") };

            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now);

            Assert.Null(inventory.Last.ObservedAt);
            Assert.Empty(inventory.Last.Of(new LogTenant(0, 0), "billing"));
        }

        [Theory]
        [InlineData("product,host")]
        [InlineData("product,host,application")]
        [InlineData("host,application,log")]
        public async Task ATenantWhoseStreamFieldsCannotTellLogsApart_IsUnavailable_WithoutARequest(string streamFields)
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient { Answer = _ => throw new InvalidOperationException("must not be asked") };

            await inventory.RefreshAsync(Options(Target("short", 0, "product", streamFields.Split(','))), client, default, Now);

            var target = inventory.Last.TargetOf("short", new LogTenant(0, 0));
            Assert.Contains("stream fields of the tenant lack", target.Unavailable);
            Assert.Empty(target.Logs);
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task ATruncatedAnswer_IsMarked()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient
            {
                Answer = _ => LogStoreResult<LogStoreStreams>.Ok(new LogStoreStreams([Stream("billing", "h", "gw", "fix", 1)], true)),
            };

            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now);

            Assert.True(inventory.Last.TargetOf("short", new LogTenant(0, 0)).Truncated);
        }

        [Fact]
        public async Task AStreamWithoutTheApplicationOrLog_IsGroupedUnderEmptyValues()
        {
            var inventory = new LogStreamInventory();
            var client = new FakeClient
            {
                Answer = _ => Streams(new LogStoreStream(new Dictionary<string, string> { ["product"] = "billing", ["host"] = "h" }, 4)),
            };

            await inventory.RefreshAsync(Options(Target("short", 0)), client, default, Now);

            var log = Assert.Single(inventory.Last.Of(new LogTenant(0, 0), "billing"));
            Assert.Equal(("", "", 4L), (log.Application, log.Log, log.Lines));
        }
    }
}
