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
            var windows = LogSensorPlanner.Windows(null, Now, Five, Settle, TimeSpan.FromHours(24), 4, out var skipped, out _);

            // 10:07:30 - 2 min = 10:05:30: the window ending 10:05 is settled, the one ending 10:10 is not.
            Assert.Equal([W(0, 5)], windows);
            Assert.Equal(0, skipped);
        }

        [Fact]
        public void AJobUpToDate_ReadsNothing_UntilTheNextWindowSettles()
        {
            Assert.Empty(LogSensorPlanner.Windows(W(0, 5).To, Now, Five, Settle, TimeSpan.FromHours(24), 4, out _, out _));
            Assert.Equal([W(5, 10)], LogSensorPlanner.Windows(W(0, 5).To, Now.AddMinutes(5), Five, Settle, TimeSpan.FromHours(24), 4, out _, out _));
        }

        [Fact]
        public void AJobBehind_CatchesUpOldestFirst_AFewWindowsPerTick()
        {
            var cursor = W(-60, -55).To;

            var windows = LogSensorPlanner.Windows(cursor, Now, Five, Settle, TimeSpan.FromHours(24), 4, out var skipped, out _);

            Assert.Equal([W(-55, -50), W(-50, -45), W(-45, -40), W(-40, -35)], windows);
            Assert.Equal(0, skipped);
        }

        [Fact]
        public void ACursorOffTheGrid_ContinuesOnTheGrid()
        {
            var windows = LogSensorPlanner.Windows(W(0, 3).To, Now.AddMinutes(10), Five, Settle, TimeSpan.FromHours(24), 4, out _, out _);

            // The first grid end after the cursor: the window ending 10:05 reads its first minutes again (a period changed).
            Assert.Equal([W(0, 5), W(5, 10), W(10, 15)], windows);
        }

        [Fact]
        public void WindowsBeyondTheHorizon_AreSkippedAndCounted()
        {
            var cursor = Now.AddDays(-3);

            var windows = LogSensorPlanner.Windows(cursor, Now, Five, Settle, TimeSpan.FromHours(1), 4, out var skipped, out var skippedTo);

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
        public void Jobs_AreOnePerClassAndTenantWithNames_AndNoneWhileTheStoreIsOff()
        {
            var gateway = Guid.NewGuid();
            var store = Store(Target("standard"), Target("long"), Target("standard", account: 5));
            LogSensorProduct[] products =
            [
                Product(gateway, "gw", ("gw-legacy", Tenant)),
                Product(Guid.NewGuid(), "plain"),
                new LogSensorProduct(Guid.NewGuid(), "far", [("far", new LogTenant(9, 9))]),
            ];

            var jobs = LogSensorPlanner.Jobs(products, store, LogSensorOptions.Default);

            // Tenant 5:0 holds no name, and tenant 9:9 is not one of the store's.
            Assert.Equal(["streams|standard|0:0", "streams|long|0:0"], jobs.Select(j => j.Key));
            Assert.All(jobs, j => Assert.Equal(["gw", "gw-legacy", "plain"], j.Owners.Keys.Order(StringComparer.Ordinal)));
            Assert.All(jobs, j => Assert.Equal(["gw", "gw-legacy"], j.NamesOf(gateway)));
            Assert.All(jobs, j => Assert.Equal(TimeSpan.FromMinutes(5), j.Period));

            Assert.Empty(LogSensorPlanner.Jobs(products, LogStoreOptions.Off, LogSensorOptions.Default));
        }
    }
}
