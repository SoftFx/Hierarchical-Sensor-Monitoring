using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// What an agent of another product says of a product it also ships (#2118 part 6d): the texts as the agents write them
    /// (<c>product_keys.rs</c>, <c>shipper.rs</c>, <c>status.rs</c>, <c>configure.rs</c> of hsm-linux-probe-logs), read for
    /// one product, and the plain sentence each becomes.
    /// </summary>
    public sealed class OtherProductsReportTests
    {
        private const string Current = "00000000000000a2";
        private const string Previous = "00000000000000a1";
        private const string Foreign = "00000000000000b1";
        private const string KeysFile = "/etc/credstore/hsm-linux-probe.product-keys";

        private static readonly string[] Names = ["Gateway", "Archive", "Billing; Old", "Gateway, Billing", "Stage: Billing", "Billing: EU"];


        // product_keys.rs, report and with_products: the products served, each key's problem, then each product's state.
        private static string Text(string served, params string[] parts) => string.Join("; ", parts.Prepend($"serves also: {served}"));

        // product_keys.rs, clean: at most 4000 characters, then the ellipsis.
        private static string Cut(string text) => text.Length <= 4000 ? text : text[..4000] + "…";

        private static AgentLogReport Find(string text, string name = "Billing") =>
            OtherProductsReport.Find(text, name, Names, v => v is Current or Previous, v => v == Foreign);


        [Theory]
        // status.rs, AdditionalStatus::line.
        [InlineData($"applied {Current}", AgentLogReportKind.Applied, Current)]
        [InlineData($"{Current} not fully applied: p0000000a-source-app.json r1 refused: x", AgentLogReportKind.NotApplied, Current)]
        [InlineData("? not fully applied: refused: its tag is not p and 8 lower-case hex digits", AgentLogReportKind.NotApplied, null)]
        // Its configuration could not be read after a restart: what is in effect goes on, of a version not known.
        [InlineData("applied ?", AgentLogReportKind.Unreadable, null)]
        [InlineData($"{Current} not fully applied: left out: Vector did not run with it beside the other products: x; its files in effect stay", AgentLogReportKind.NotApplied, Current)]
        // shipper.rs, states.
        [InlineData($"{Current} handed over to the helper", AgentLogReportKind.HandedOver, Current)]
        [InlineData($"{Current} not handed over to the helper", AgentLogReportKind.NotApplied, Current)]
        [InlineData("nothing to send", AgentLogReportKind.NothingToSend, null)]
        [InlineData("the server refuses the key (403): AccessKey <key> is blocked.; not shipped", AgentLogReportKind.KeyRefused, null)]
        [InlineData("the server refuses the key (401); not shipped", AgentLogReportKind.KeyRefused, null)]
        [InlineData($"not fetched: cannot connect; {Previous} stays in effect", AgentLogReportKind.NotApplied, null)]
        [InlineData($"applied {Current}; cannot write /var/lib/x/additional-configurations.json: no space", AgentLogReportKind.Applied, Current)]
        public void EachStateTheAgentsWrite_IsRead_AloneAndBetweenOthers(string state, AgentLogReportKind kind, string version)
        {
            Assert.Equal((kind, version, state), Of(Find(Text("Billing", $"Billing: {state}"))));
            Assert.Equal((kind, version, state), Of(Find(Text("Archive, Billing, Gateway", $"a key in {KeysFile} line 4: the server does not know this key",
                $"Archive: {Foreign} not fully applied: rolled back: x; y", $"Billing: {state}", $"Gateway: applied {Foreign}"))));

            static (AgentLogReportKind, string, string) Of(AgentLogReport report) => (report.Kind, report.Version, report.Said);
        }

        [Theory]
        [InlineData("serves no other product")]
        [InlineData("serves also: Gateway; Gateway: applied 00000000000000b1")]
        // Of products whose names hold the name asked for, in the list and before a state.
        [InlineData("serves also: Billing EU; Billing EU: applied 00000000000000b1")]
        [InlineData("serves also: Billing; Old; Billing; Old: applied 00000000000000b1")]
        [InlineData("serves also: Gateway, Billing; Gateway, Billing: nothing to send")]
        [InlineData("serves also: Stage: Billing; Stage: Billing: not fetched: no answer")]
        [InlineData("serves also: Billing: EU; Billing: EU: nothing to send")]
        // Another product had the name when the agent last asked: the version says so.
        [InlineData("serves also: Billing; Billing: applied 00000000000000b1")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("Billing: applied 00000000000000a2")]
        public void AnAgentThatDoesNotShipTheProduct_IsNoHostOfIt(string text) => Assert.Null(Find(text));

        // The delimiters in the product's own name; its neighbours' names and reasons hold them too.
        [Theory]
        [InlineData("Billing; Old")]
        [InlineData("Gateway, Billing")]
        [InlineData("Stage: Billing")]
        [InlineData("Billing: EU")]
        public void ANameWithDelimiters_IsFoundWhole(string name)
        {
            var text = Text($"{name}, Archive", $"{name}: {Previous} handed over to the helper", $"Archive: {Foreign} not fully applied: failed: a, b; c: d");

            Assert.Equal((AgentLogReportKind.HandedOver, $"{Previous} handed over to the helper"), (Find(text, name).Kind, Find(text, name).Said));
        }

        [Fact]
        public void AProductStillCalledByItsOldName_IsFoundByItsVersion()
        {
            Assert.Equal(AgentLogReportKind.Applied, Find(Text("Old name, Gateway", $"Old name: applied {Current}", $"Gateway: applied {Foreign}")).Kind);
            Assert.Equal((AgentLogReportKind.NotApplied, $"{Current} not fully applied: failed: x"),
                Find(Text("Old name", $"Old name: {Current} not fully applied: failed: x")) is var found ? (found.Kind, found.Said) : default);
            // Without a version there is nothing to know it by.
            Assert.Null(Find(Text("Old name", "Old name: nothing to send")));
        }

        // A version of the product quoted in another product's reason is not what the agent says of the product.
        [Theory]
        [InlineData("x: applied 00000000000000a2")]
        [InlineData("x; y: applied 00000000000000a2")]
        public void AVersionInAnotherProductsReason_IsNotTheProducts(string reason)
        {
            const string Older = "00000000000000c1";
            var gateway = $"Gateway: {Foreign} not fully applied: {reason}";

            Assert.Equal((AgentLogReportKind.Applied, Older), Find(Text("Billing, Gateway", $"Billing: applied {Older}", gateway)) is var found ? (found.Kind, found.Version) : default);
            // The agent ships Gateway only, or another product had the name.
            Assert.Null(Find(Text("Gateway", gateway)));
            Assert.Null(Find(Text("Billing, Gateway", $"Billing: applied {Foreign}", gateway)));
        }

        [Fact]
        public void ProductsThatSwappedNames_AreEachFoundByVersion()
        {
            var text = Text("Billing, Gateway", $"Billing: applied {Foreign}", $"Gateway: {Current} not fully applied: failed: x");

            Assert.Equal((AgentLogReportKind.NotApplied, Current), (Find(text).Kind, Find(text).Version));
            Assert.Equal((AgentLogReportKind.Applied, Foreign),
                OtherProductsReport.Find(text, "Gateway", ["Billing"], v => v == Foreign, v => v == Current) is var other ? (other.Kind, other.Version) : default);
            // The earlier name may hold the delimiters too.
            Assert.Equal(AgentLogReportKind.Applied, Find(Text("Old; a: b", $"Old; a: b: applied {Current}")).Kind);
        }

        // product_keys.rs, clean: a name is cut at 200 characters, and an emoji is one, not two.
        [Theory]
        [InlineData(101)]
        [InlineData(200)]
        [InlineData(201)]
        public void ALongName_IsCutAsTheAgentsCutIt(int length)
        {
            var name = string.Concat(Enumerable.Repeat("\U0001F4C8", length));
            var kept = length <= 200 ? name : name[..400] + "…";

            Assert.Equal(AgentLogReportKind.Applied, Find(Text(kept, $"{kept}: applied 00000000000000c1"), name).Kind);
        }

        // A value cut at its limit: what is left of the product's state is not guessed from.
        [Fact]
        public void ACutText_IsNeverReadAsApplied()
        {
            var long_ = new string('x', 4000);

            Assert.Equal(AgentLogReportKind.Unreadable, Find(Cut(Text("Gateway, Billing 2, Billing", $"Gateway: {Foreign} not fully applied: {long_}", $"Billing: applied {Current}"))).Kind);

            var whole = Text("Billing", $"Billing: applied {Current}");

            for (var length = whole.Length - Current.Length; length < whole.Length; length++)
                Assert.Equal(AgentLogReportKind.Unreadable, Find(whole[..length] + "…").Kind);

            Assert.Equal(AgentLogReportKind.Unreadable, Find("serves also: Billing…").Kind);
            Assert.Equal(AgentLogReportKind.Applied, Find(whole + "…").Kind);
        }

        [Fact]
        public void TwoPlacesThatCouldBeTheProducts_AreUnreadable() =>
            Assert.Equal(AgentLogReportKind.Unreadable, Find(Text("Unknown; Billing, Billing", "Unknown; Billing: nothing to send", "Billing: not fetched: no answer")).Kind);

        [Fact]
        public void AKeyThatMayNotSendLogs_IsReadFromTheKeysProblem()
        {
            var problem = $"; a key in {KeysFile} line 2: the key of 'Billing' may not send logs: give it canSendLogs on the server";

            Assert.Equal(AgentLogReportKind.KeyRefused, Find("serves no other product" + problem).Kind);
            Assert.Null(Find("serves no other product" + problem.Replace("Billing", "Billing EU")));
            // Another key of the product on the host is taken.
            Assert.Equal(AgentLogReportKind.Applied, Find(Text("Billing", problem[2..], $"Billing: applied {Current}")).Kind);
        }


        // === The plain sentences ===

        private static readonly HostComposition Composed = new(HostCompositionOutcome.Composed, new HostConfiguration { Version = Current, Files = [], Secrets = new Dictionary<string, string>() }, null, []);

        private static readonly LogModuleFolder[] Modules =
        [
            new() { Module = "Api", Folder = "/srv/billing/api/", Origin = LogSourceOrigin.Administrator },
            new() { Module = "Worker", Folder = @"D:\Logs\Billing\Worker", Origin = LogSourceOrigin.Administrator },
        ];

        private static ProductLogHost Row(string state, HostComposition composition = null) =>
            ProductLogHosts.Of("web-1", Find(Text("Billing", $"Billing: {state}")), [composition ?? Composed], null, true, Modules, DateTime.UtcNow, DateTime.UtcNow);

        [Theory]
        [InlineData($"applied {Current}", ProductLogHostState.Applied, "The host runs the current configuration.")]
        // report.rs, problem_of: complete, with a restart in place of a reload; with more after it, not complete.
        [InlineData($"{Current} not fully applied: the reload was not confirmed; Vector was restarted", ProductLogHostState.Applied, "The host runs the current configuration.")]
        [InlineData($"{Current} not fully applied: the reload was not confirmed; Vector was restarted; p0000000a-pipeline.json r2 refused: x", ProductLogHostState.Refused,
            "The host did not take the whole configuration; the agent's log on the host says why.")]
        [InlineData($"applied {Previous}", ProductLogHostState.Waiting, "The host still runs the previous configuration.")]
        [InlineData($"{Previous} not fully applied: failed: x", ProductLogHostState.Waiting, "The host did not accept the previous configuration and has not reported the current one yet.")]
        [InlineData($"{Current} handed over to the helper", ProductLogHostState.Waiting, "The agent has the configuration and has not reported the result yet.")]
        [InlineData($"{Current} not fully applied: not applied yet", ProductLogHostState.Waiting, "The agent has the configuration and has not reported the result yet.")]
        [InlineData("nothing to send", ProductLogHostState.Waiting, "There was nothing to send when the agent last asked; it asks again every minute.")]
        [InlineData($"not fetched: GET https://hsm.example.com failed: timeout; {Previous} stays in effect", ProductLogHostState.Waiting,
            "The agent could not get the configuration from the server; it asks again. The host keeps what worked before.")]
        [InlineData("not fetched: the server answered 503: The log store has no storage class.", ProductLogHostState.Waiting, "The agent could not get the configuration from the server; it asks again.")]
        [InlineData("not fetched: the server's answer is refused: unknown field `x`", ProductLogHostState.Refused, "The agent does not accept the server's configuration; it may be too old.")]
        [InlineData("not fetched: the configurations of the products served together would be larger than 4194304 bytes; this one is 5000000 bytes", ProductLogHostState.Refused,
            "The configuration is too large for the agent on this host.")]
        [InlineData($"{Current} handed over to the helper; cannot write /var/lib/x.json: denied", ProductLogHostState.Refused, "The agent could not save the configuration on this host.")]
        [InlineData("the server refuses the key (403): The key may not receive the log configuration: x; not shipped", ProductLogHostState.Refused,
            "This product's key on the host is blocked, expired or may not send logs. Nothing is shipped.")]
        [InlineData("the server refuses the key (401); not shipped", ProductLogHostState.Refused, "The server does not know this product's key on the host. Nothing is shipped.")]
        // configure.rs, hold.
        [InlineData($"{Current} not fully applied: left out: Vector did not run with it beside the other products: x; {Previous} stays in effect", ProductLogHostState.Refused,
            "Vector did not run with the configuration. The host keeps what worked before.")]
        [InlineData($"{Current} not fully applied: left out: Vector did not run with it beside the other products: x; its files in effect stay", ProductLogHostState.Refused,
            "Vector did not run with the configuration. The host keeps what worked before.")]
        [InlineData("applied ?", ProductLogHostState.Waiting,
            "The agent has not reported this product's configuration in a way the server can read; the agent's log on the host says what it did.")]
        [InlineData($"{Current} not fully applied: rolled back: x", ProductLogHostState.Refused, "Vector did not run with the configuration. The host keeps what worked before.")]
        [InlineData($"{Current} not fully applied: logins refused: x", ProductLogHostState.Refused, "Vector on this host does not run with the log store's logins.")]
        [InlineData($"{Current} not fully applied: p0000000a-source-x.json r1 refused: vector validate exited 78: Transform \"p0000000a-p-x-parse\"; error[E203]: syntax error", ProductLogHostState.Refused,
            "The host refused the parsing code of a kind of this product.")]
        [InlineData($"{Current} not fully applied: p0000000a-pipeline.json r1 refused: sink 'p0000000a-store-short': sink host 'x' is not in sinkHosts of /etc/p.json", ProductLogHostState.Refused,
            "The address of the log store is not allowed on this host.")]
        [InlineData($"{Current} not fully applied: p0000000a-source-x.json r1 refused: held: the local Vector configuration is invalid: x", ProductLogHostState.Refused,
            "The Vector configuration made by hand on this host is broken: changes wait until it is fixed.")]
        [InlineData($"{Current} not fully applied: p0000000a-source-x.json r1 refused: source 'p0000000a-src-x': '/srv/billing/api' is not under readRoots of /etc/p.json", ProductLogHostState.Refused,
            "The folder /srv/billing/api/ is not allowed on this host.")]
        [InlineData($@"{Current} not fully applied: p0000000a-source-x.json r1 refused: source 'p0000000a-src-x': 'D:\Logs\Billing\Worker\in' is not under readRoots of C:\p.json", ProductLogHostState.Refused,
            @"The folder D:\Logs\Billing\Worker is not allowed on this host.")]
        // A folder that is none of the module table's is not named.
        [InlineData($"{Current} not fully applied: p0000000a-source-x.json r1 refused: source 'p0000000a-src-x': '/srv/billing/api2' is not under readRoots of /etc/p.json", ProductLogHostState.Refused,
            "A log folder of this product is not allowed on this host.")]
        [InlineData("? not fully applied: refused: the tag p0000000a is given twice", ProductLogHostState.Refused, "The host did not take the whole configuration; the agent's log on the host says why.")]
        public void EachStateBecomesAFixedSentence(string state, ProductLogHostState expected, string text) =>
            Assert.Equal((expected, text), Row(state) is var row ? (row.State, row.Text) : default);

        // A reason of the next product is not this one's: what follows its state is cut off before it is mapped.
        [Fact]
        public void AReasonOfTheNextProduct_IsNotTheProducts()
        {
            var report = Find(Text("Billing, Gateway", $"Billing: {Current} not fully applied: odd", $"Gateway: {Foreign} not fully applied: source 'x': '/srv/billing/api' is not under readRoots of /etc/p.json"));
            var row = ProductLogHosts.Of("web-1", report, [Composed], null, true, Modules, DateTime.UtcNow, DateTime.UtcNow);

            Assert.Equal("The host did not take the whole configuration; the agent's log on the host says why.", row.Text);
            Assert.Empty(row.RefusedFolders);
        }

        [Fact]
        public void WithNoConfigurationToSend_TheRowSaysWhy()
        {
            var nothing = HostComposition.Nothing("The product's logs are not in use.");

            Assert.Equal((ProductLogHostState.Waiting, "There is nothing to send: The product's logs are not in use."), Row("nothing to send", nothing) is var row ? (row.State, row.Text) : default);
            Assert.Equal((ProductLogHostState.Waiting, "The server cannot make this host's configuration now; the server's log says why."),
                Row($"applied {Previous}", HostComposition.Refuse("source 'p0000000a-src-x' is broken")) is var refused ? (refused.State, refused.Text) : default);
        }
    }
}
