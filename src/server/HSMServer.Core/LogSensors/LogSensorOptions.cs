using System;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// The schedule and limits of the sensors from logs (#2041), from the <c>LogStore:Sensors</c> section. The defaults are
    /// the plan's: streams every 5 minutes, the credentials check every 15 minutes over the last hour, a window closes 2
    /// minutes after its end, at most 2 queries at a time and 1 per class, 30 s per query, 50 s per tick, a day of catch-up.
    /// </summary>
    public sealed record LogSensorOptions
    {
        public static LogSensorOptions Default { get; } = new();

        public TimeSpan StreamPeriod { get; init; } = TimeSpan.FromMinutes(5);

        public TimeSpan CredentialsPeriod { get; init; } = TimeSpan.FromMinutes(15);

        public TimeSpan CredentialsWindow { get; init; } = TimeSpan.FromMinutes(60);

        // How long after its end a window is first read: lines arrive late (the agents batch, the store indexes).
        public TimeSpan Settle { get; init; } = TimeSpan.FromMinutes(2);

        public int MaxConcurrentQueries { get; init; } = 2;

        public int MaxConcurrentQueriesPerClass { get; init; } = 1;

        public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(30);

        // No query starts later than this after the tick began; the rest wait for the next tick.
        public TimeSpan TickBudget { get; init; } = TimeSpan.FromSeconds(50);

        // How far back a job catches up after a downtime (also at most half the retention of its class).
        public TimeSpan CatchUpHorizon { get; init; } = TimeSpan.FromHours(24);

        public int MaxWindowsPerJobPerTick { get; init; } = 4;

        public int MaxStreamsPerProduct { get; init; } = 500;

        // A stream unseen for this long stops being posted and is forgotten.
        public TimeSpan StreamForgetAfter { get; init; } = TimeSpan.FromDays(7);

        // The extra filters of one query (the names in scope) are cut into chunks of at most this many bytes.
        public int MaxScopeBytes { get; init; } = 8 * 1024;

        // How often the per-product diagnostic is posted when it does not change.
        public TimeSpan DiagnosticRepeat { get; init; } = TimeSpan.FromHours(1);

        // The batches a product's lane holds while its queue does not answer.
        public int MaxPendingBatches { get; init; } = 60;

        // The most bytes of the state row (LogSensorState_): past it the streams seen longest ago are forgotten, reported.
        public long MaxStateBytes { get; init; } = 16 * 1024 * 1024;


        /// <summary>The problems of the options, each naming its key; empty when they are valid.</summary>
        public string[] Problems()
        {
            var problems = new System.Collections.Generic.List<string>();

            void Minutes(string key, TimeSpan value, int min, int max)
            {
                if (value.TotalMinutes < min || value.TotalMinutes > max || value.Ticks % TimeSpan.TicksPerMinute != 0)
                    problems.Add($"{key} = {value.TotalMinutes} must be whole minutes from {min} to {max}.");
            }

            Minutes(nameof(StreamPeriod) + "Minutes", StreamPeriod, 1, 60);
            Minutes(nameof(CredentialsPeriod) + "Minutes", CredentialsPeriod, 1, 60);
            Minutes(nameof(CredentialsWindow) + "Minutes", CredentialsWindow, 1, 1440);
            Minutes(nameof(Settle) + "Minutes", Settle, 0, 60);

            if (CredentialsWindow < CredentialsPeriod)
                problems.Add($"{nameof(CredentialsWindow)}Minutes must not be shorter than {nameof(CredentialsPeriod)}Minutes.");

            if (MaxConcurrentQueries is < 1 or > 16)
                problems.Add($"{nameof(MaxConcurrentQueries)} = {MaxConcurrentQueries} must be from 1 to 16.");

            if (MaxConcurrentQueriesPerClass < 1 || MaxConcurrentQueriesPerClass > MaxConcurrentQueries)
                problems.Add($"{nameof(MaxConcurrentQueriesPerClass)} = {MaxConcurrentQueriesPerClass} must be from 1 to {nameof(MaxConcurrentQueries)}.");

            if (QueryTimeout < TimeSpan.FromSeconds(1) || QueryTimeout > TimeSpan.FromMinutes(5))
                problems.Add($"{nameof(QueryTimeout)}Seconds = {QueryTimeout.TotalSeconds} must be from 1 to 300.");

            if (TickBudget < TimeSpan.FromSeconds(1) || TickBudget > TimeSpan.FromMinutes(5))
                problems.Add($"{nameof(TickBudget)}Seconds = {TickBudget.TotalSeconds} must be from 1 to 300.");

            if (CatchUpHorizon < TimeSpan.Zero || CatchUpHorizon > TimeSpan.FromDays(7))
                problems.Add($"{nameof(CatchUpHorizon)}Hours = {CatchUpHorizon.TotalHours} must be from 0 to 168.");

            if (MaxWindowsPerJobPerTick is < 1 or > 100)
                problems.Add($"{nameof(MaxWindowsPerJobPerTick)} = {MaxWindowsPerJobPerTick} must be from 1 to 100.");

            if (MaxStreamsPerProduct is < 1 or > 10_000)
                problems.Add($"{nameof(MaxStreamsPerProduct)} = {MaxStreamsPerProduct} must be from 1 to 10000.");

            return [.. problems];
        }
    }
}
