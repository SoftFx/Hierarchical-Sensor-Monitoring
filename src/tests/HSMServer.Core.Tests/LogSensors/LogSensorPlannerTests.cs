using System;
using System.Linq;
using HSMServer.Core.LogSensors;
using HSMServer.Core.LogStore;
using HSMServer.Core.ProductLogs;
using Xunit;
using static HSMServer.Core.Tests.LogSensors.LogSensorTestData;

namespace HSMServer.Core.Tests.LogSensors
{
    /// <summary>The jobs and windows of the sensors from logs (#2041): a pure plan of the model, the store and the clock.</summary>
    public sealed class LogSensorPlannerTests
    {
        private static readonly TimeSpan Five = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan Settle = TimeSpan.FromMinutes(2);
        private static readonly DateTime Now = new(2026, 12, 5, 10, 7, 30, DateTimeKind.Utc);

        private static LogSensorWindow W(int fromMinute, int toMinute) =>
            new(Now.Date.AddHours(10).AddMinutes(fromMinute), Now.Date.AddHours(10).AddMinutes(toMinute));


        [Fact]
        public void ANewJob_ReadsOnlyTheLatestSettledWindow_OnTheGrid_HalfOpen()
        {
            var windows = LogSensorPlanner.Windows(null, Now, Five, Five, Settle, TimeSpan.FromHours(24), 4, out var skipped, out _);

            // 10:07:30 - 2 min = 10:05:30: the window ending 10:05 is settled, the one ending 10:10 is not.
            Assert.Equal([W(0, 5)], windows);
            Assert.Equal(0, skipped);

            Assert.Equal([W(-55, 5)], LogSensorPlanner.Windows(null, Now, Five, TimeSpan.FromHours(1), Settle, TimeSpan.FromHours(24), 4, out _, out _));
        }

        [Fact]
        public void AJobUpToDate_ReadsNothing_UntilTheNextWindowSettles()
        {
            Assert.Empty(LogSensorPlanner.Windows(W(0, 5).To, Now, Five, Five, Settle, TimeSpan.FromHours(24), 4, out _, out _));
            Assert.Equal([W(5, 10)], LogSensorPlanner.Windows(W(0, 5).To, Now.AddMinutes(5), Five, Five, Settle, TimeSpan.FromHours(24), 4, out _, out _));
        }

        [Fact]
        public void AJobBehind_CatchesUpOldestFirst_AFewWindowsPerTick()
        {
            var cursor = W(-60, -55).To;

            var windows = LogSensorPlanner.Windows(cursor, Now, Five, Five, Settle, TimeSpan.FromHours(24), 4, out var skipped, out _);

            Assert.Equal([W(-55, -50), W(-50, -45), W(-45, -40), W(-40, -35)], windows);
            Assert.Equal(0, skipped);
        }

        [Fact]
        public void ACursorOffTheGrid_ContinuesOnTheGrid()
        {
            var windows = LogSensorPlanner.Windows(W(0, 3).To, Now.AddMinutes(10), Five, Five, Settle, TimeSpan.FromHours(24), 4, out _, out _);

            // The first grid end after the cursor: the window ending 10:05 reads its first minutes again (a period changed).
            Assert.Equal([W(0, 5), W(5, 10), W(10, 15)], windows);
        }

        [Fact]
        public void WindowsBeyondTheHorizon_AreSkippedAndCounted()
        {
            var cursor = Now.AddDays(-3);

            var windows = LogSensorPlanner.Windows(cursor, Now, Five, Five, Settle, TimeSpan.FromHours(1), 4, out var skipped, out var skippedTo);

            // The horizon is the hour before the latest end (10:05): the first window read ends at 09:05.
            Assert.Equal(W(-60, -55), windows[0]);
            Assert.Equal(W(-65, -60).To, skippedTo);
            Assert.Equal((W(-65, -60).To - LogSensorPlanner.Floor(cursor, Five)).Ticks / Five.Ticks, skipped);
        }

        [Fact]
        public void TheHorizon_IsHalfTheRetention_WhenThatIsShorter()
        {
            Assert.Equal(TimeSpan.FromHours(24), LogSensorPlanner.Horizon(Target(), LogSensorOptions.Default));
            Assert.Equal(TimeSpan.FromHours(6), LogSensorPlanner.Horizon(Target(retention: TimeSpan.FromHours(12)), LogSensorOptions.Default));
            Assert.Equal(TimeSpan.FromHours(24), LogSensorPlanner.Horizon(Target(retention: TimeSpan.FromDays(30)), LogSensorOptions.Default));
        }

        [Fact]
        public void Jobs_ArePerClassAndTenantWithNames_AndDefinitionsOnlyForProductsOfTheirType()
        {
            var gateway = Guid.NewGuid();
            var other = Guid.NewGuid();
            var elsewhere = Guid.NewGuid();
            var store = Store(Target("standard"), Target("long"), Target("standard", account: 5));
            var inputs = Inputs(
                [
                    Product(gateway, "gw", "gateway", ("gw-legacy", Tenant)),
                    Product(other, "plain"),
                    new LogSensorProduct(elsewhere, "far", null, [("far", new LogTenant(9, 9))]),
                ],
                ("gateway", [Definition("Errors"), Definition("Slow", LogSensorStat.Max, "latency")]),
                ("unused", [Definition("Nothing")]));

            var jobs = LogSensorPlanner.Jobs(inputs, store, LogSensorOptions.Default);

            Assert.Equal(
                [
                    "streams|standard|0:0", "credentials|standard|0:0", "definition|standard|0:0|gateway|errors", "definition|standard|0:0|gateway|slow",
                    "streams|long|0:0", "credentials|long|0:0", "definition|long|0:0|gateway|errors", "definition|long|0:0|gateway|slow",
                ], jobs.Select(j => j.Key));

            var streams = jobs[0];
            Assert.Equal(["gw", "gw-legacy", "plain"], streams.Owners.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["gw", "gw-legacy"], jobs[2].Owners.Keys.Order(StringComparer.Ordinal));
            Assert.Equal(["gw", "gw-legacy"], streams.NamesOf(gateway));
            Assert.Equal((TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(60)), (jobs[1].Period, jobs[1].Window));
        }

        [Fact]
        public void Jobs_SkipTheSensorsOfATypeWhoseRowCannotBeRead_AndNoneWhileTheStoreIsOff()
        {
            var inputs = Inputs([Product(Guid.NewGuid(), "gw", "gateway")], ("gateway", [Definition("Errors")])) with { UnreadableTypes = ["gateway"] };

            Assert.DoesNotContain(LogSensorPlanner.Jobs(inputs, Store(), LogSensorOptions.Default), j => j.Kind == LogSensorJobKind.Definition);
            Assert.Empty(LogSensorPlanner.Jobs(inputs, LogStoreOptions.Off, LogSensorOptions.Default));
        }
    }
}
