using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Read;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    /// <summary>
    /// The read gate's decision (#2039, ADR-0026 points 21 and 23): who reads which tenant of a class, with what filter.
    /// </summary>
    public sealed class LogReadGateTests
    {
        private static readonly LogTenant T00 = new(0, 0);
        private static readonly LogTenant T70 = new(7, 0);
        private static readonly LogTenant T93 = new(9, 3);


        // The bundled store with two classes; short in 0:0 (default), 7:0 and 9:3, long in 0:0 and 7:0.
        internal static LogStoreOptions Bundled()
        {
            LogStoreTarget At(string name, LogTenant tenant) => new()
            {
                ClassName = name,
                WriteUri = new Uri($"https://hsm.example.com/logs/{name}"),
                Write = new LogStoreLogin($"tenant-{tenant.AccountId}-{tenant.ProjectId}", $"logs-{name}-{tenant.AccountId}-{tenant.ProjectId}"),
                AccountId = tenant.AccountId,
                ProjectId = tenant.ProjectId,
                StreamFields = LogStoreOptions.BundledStreamFields,
                NameField = LogStoreOptions.BundledNameField,
                ReadUri = new Uri($"http://logs-{name}:9428/logs/{name}"),
                IsBundled = true,
            };

            return new LogStoreOptions
            {
                Mode = LogStoreMode.Bundled,
                Targets = [At("short", T00), At("short", T70), At("short", T93), At("long", T00), At("long", T70)],
            };
        }

        private static Dictionary<LogTenant, IReadOnlyList<string>> Names(params (LogTenant Tenant, string[] Names)[] entries) =>
            entries.ToDictionary(e => e.Tenant, e => (IReadOnlyList<string>)e.Names);


        // === The authorization matrix ===

        [Fact]
        public void AReader_ReadsItsNames_InItsTenant_AsAStreamFilter()
        {
            var decision = LogReadGate.Decide(false, Names((T00, ["billing", "billing-old"])), "short", null, Bundled());

            Assert.Equal(LogReadOutcome.Allowed, decision.Outcome);
            Assert.Equal(T00, decision.Tenant);
            Assert.Equal("{product in (\"billing\",\"billing-old\")}", decision.Filter);
            Assert.Equal([T00], decision.Tenants);
        }

        [Fact]
        public void AReaderWithNoNames_IsRefused()
        {
            Assert.Equal(LogReadOutcome.NoAccess, LogReadGate.Decide(false, Names(), "short", null, Bundled()).Outcome);
            Assert.Equal(LogReadOutcome.NoAccess, LogReadGate.Decide(false, null, "short", null, Bundled()).Outcome);
            Assert.Equal(LogReadOutcome.NoAccess, LogReadGate.Decide(false, Names((T00, [])), "short", null, Bundled()).Outcome);
        }

        [Fact]
        public void AReaderWhoseNamesAreInATenantTheClassIsNotWrittenIn_IsRefused()
        {
            // long is not written in 9:3.
            var decision = LogReadGate.Decide(false, Names((T93, ["audit"])), "long", null, Bundled());

            Assert.Equal(LogReadOutcome.NoAccess, decision.Outcome);
            Assert.Null(decision.Filter);
        }

        [Fact]
        public void AnAdministrator_ReadsEveryLine_WithTheExplicitStar_InEveryTenantOfTheClass()
        {
            var decision = LogReadGate.Decide(true, null, "short", null, Bundled());

            Assert.Equal(LogReadOutcome.Allowed, decision.Outcome);
            Assert.Equal("*", decision.Filter);
            Assert.Equal(T00, decision.Tenant);
            Assert.Equal([T00, T70, T93], decision.Tenants);
        }

        [Fact]
        public void AnAdministrator_IsNotNarrowedByNames_UnnamedLinesAndOrphanedNamesIncluded()
        {
            // Whatever names an administrator's products give, the filter stays "*": unnamed lines and the names of
            // deleted products are read only so.
            var decision = LogReadGate.Decide(true, Names((T00, ["billing"])), "long", T70, Bundled());

            Assert.Equal("*", decision.Filter);
            Assert.Equal(T70, decision.Tenant);
            Assert.Equal([T00, T70], decision.Tenants);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("medium")]
        [InlineData("Short")]
        public void AnUnknownClass_IsUnknown_ForEveryone(string className)
        {
            Assert.Equal(LogReadOutcome.UnknownClass, LogReadGate.Decide(true, null, className, null, Bundled()).Outcome);
            Assert.Equal(LogReadOutcome.UnknownClass, LogReadGate.Decide(false, Names((T00, ["billing"])), className, null, Bundled()).Outcome);
        }

        [Fact]
        public void NoStore_IsAnUnknownClass()
        {
            Assert.Equal(LogReadOutcome.UnknownClass, LogReadGate.Decide(true, null, "short", null, LogStoreOptions.Off).Outcome);
            Assert.Equal(LogReadOutcome.UnknownClass, LogReadGate.Decide(true, null, "short", null, null).Outcome);
        }


        // === Tenants ===

        [Fact]
        public void ARequestedTenant_IsTaken_WhereTheReaderHasNames()
        {
            var names = Names((T00, ["billing"]), (T70, ["gamma", "billing"]));

            var decision = LogReadGate.Decide(false, names, "short", T70, Bundled());

            Assert.Equal(T70, decision.Tenant);
            Assert.Equal("{product in (\"billing\",\"gamma\")}", decision.Filter);
            Assert.Equal([T00, T70], decision.Tenants);
        }

        [Fact]
        public void ARequestedTenantWithoutNames_GivesTheReadersFirstTenant_TheDefaultFirst()
        {
            var names = Names((T93, ["nine"]), (T00, ["billing"]));

            // 7:0 holds none of the reader's names: it lands on 0:0, the store's default tenant, listed first.
            var decision = LogReadGate.Decide(false, names, "short", T70, Bundled());

            Assert.Equal(T00, decision.Tenant);
            Assert.Equal("{product in (\"billing\")}", decision.Filter);
            Assert.Equal([T00, T93], decision.Tenants);
        }

        [Fact]
        public void AReaderOnlyInAnotherTenant_LandsThere_WhatEverTenantVmuiAsksFor()
        {
            // vmui asks for 0:0 by default; a reader whose only products are in 7:0 lands on 7:0.
            var decision = LogReadGate.Decide(false, Names((T70, ["gamma"])), "short", T00, Bundled());

            Assert.Equal(T70, decision.Tenant);
            Assert.Equal("{product in (\"gamma\")}", decision.Filter);
            Assert.Equal([T70], decision.Tenants);
        }

        [Fact]
        public void AnAdministrator_AskingForATenantTheClassIsNotWrittenIn_GetsTheDefault()
        {
            Assert.Equal(T00, LogReadGate.Decide(true, null, "long", T93, Bundled()).Tenant);
            Assert.Equal(T00, LogReadGate.Decide(true, null, "short", new LogTenant(42, 0), Bundled()).Tenant);
        }

        [Fact]
        public void TheDefaultTenant_IsListedFirst_WhereverTheSettingsPutIt()
        {
            var options = Bundled();
            var reordered = new LogStoreOptions { Mode = options.Mode, Targets = [options.Targets[1], options.Targets[2], options.Targets[0]] };

            // The first target of the settings is the default tenant (7:0 here).
            Assert.Equal([T70, T93, T00], LogReadGate.Decide(true, null, "short", null, reordered).Tenants);
        }


        // === The filter ===

        [Fact]
        public void TheFilter_IsPrintableAscii_ForAnyName()
        {
            string[] names = ["we\"ird", "back\\slash", "café", "emoji😀", "p{x}", "tab\there", "CR\rLF\n"];

            var decision = LogReadGate.Decide(false, Names((T00, names)), "short", null, Bundled());

            Assert.Equal(LogReadOutcome.Allowed, decision.Outcome);
            Assert.All(decision.Filter, c => Assert.InRange(c, ' ', '~'));
            Assert.Contains("\"caf\\u00e9\"", decision.Filter);
            Assert.Contains("\"emoji\\U0001f600\"", decision.Filter);
            Assert.Contains("\"we\\\"ird\"", decision.Filter);
            Assert.Contains("\"CR\\u000dLF\\u000a\"", decision.Filter);
        }

        [Fact]
        public void TheFilter_IsTheSame_WhateverTheOrderOfTheNames()
        {
            var one = LogReadGate.Decide(false, Names((T00, ["b", "a", "c"])), "short", null, Bundled());
            var two = LogReadGate.Decide(false, Names((T00, ["c", "b", "a", "a"])), "short", null, Bundled());

            Assert.Equal("{product in (\"a\",\"b\",\"c\")}", one.Filter);
            Assert.Equal(one.Filter, two.Filter);
        }

        [Fact]
        public void AThousandNamesOf64Characters_FitTheStoresQueryLimit()
        {
            var names = Enumerable.Range(0, 1000).Select(i => $"n{i:D4}".PadRight(64, 'x')).ToArray();

            var decision = LogReadGate.Decide(false, Names((T00, names)), "short", null, Bundled());

            // The bundled store runs with -search.maxQueryLen=256KiB (docker-compose.yml).
            Assert.Equal(LogReadOutcome.Allowed, decision.Outcome);
            Assert.InRange(decision.Filter.Length, 64_000, 256 * 1024);
        }
    }
}
