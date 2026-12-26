using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// A stream of a product as the sensors from logs know it: its path segments (module and kind, sanitized), the
    /// values it came from (for the link), where it was last seen, and its last line.
    /// </summary>
    public sealed class LogStreamState
    {
        public string Module { get; set; }

        public string Kind { get; set; }

        public string Class { get; set; }

        public string Tenant { get; set; }

        // The end of the last window with lines.
        public DateTime Seen { get; set; }

        // The time of the last line; MinValue: unknown.
        public DateTime LastLine { get; set; }
    }


    /// <summary>
    /// The row <see cref="LogSensorState.Fit"/> gives to write: its bytes, whether it is still over the limit (only the
    /// cursors of live jobs keep it there), and how many streams and cursors of gone jobs it forgot.
    /// </summary>
    public sealed record LogSensorFit(LogSensorStateEntity Entity, long Bytes, bool Over, int Streams, int Cursors);


    /// <summary>
    /// Where the sensors from logs stopped (#2041, owner decision 8), kept in one row of the configuration database so a
    /// restart catches up its downtime: the end of the last window each job posted, and the streams of each product. The row
    /// of an earlier build also has the cursors of jobs that are gone (the scheduler forgets them once they are older than
    /// its catch-up horizon) and a list of what those jobs posted (not read). Not thread-safe: the scheduler guards it.
    /// </summary>
    public sealed class LogSensorState
    {
        public Dictionary<string, DateTime> Cursors { get; } = new(StringComparer.Ordinal);

        public Dictionary<(Guid Product, string Module, string Kind), LogStreamState> Streams { get; } = [];


        public int StreamsOf(Guid productId) => Streams.Keys.Count(k => k.Product == productId);

        /// <summary>Forgets the streams unseen since <paramref name="before"/>; returns how many.</summary>
        public int Forget(DateTime before)
        {
            var stale = Streams.Where(s => s.Value.Seen < before).Select(s => s.Key).ToList();

            foreach (var key in stale)
                Streams.Remove(key);

            return stale.Count;
        }

        /// <summary>
        /// Keeps the row within <paramref name="maxBytes"/> where it can: forgets the streams seen longest ago, a tenth at a
        /// time, then the cursors of jobs that no longer exist (<paramref name="liveJobs"/>; null: every job is live), oldest
        /// first, a tenth at a time, measuring the row again after each step. The cursors of live jobs are never forgotten
        /// (without them a restart would post windows again): a row they alone keep over the limit is returned whole and
        /// <see cref="LogSensorFit.Over"/> says so.
        /// </summary>
        public LogSensorFit Fit(long maxBytes, IReadOnlySet<string> liveJobs)
        {
            int streams = 0, cursors = 0;
            var entity = ToEntity();
            var size = Size(entity);

            while (size > maxBytes && Streams.Count > 0)
            {
                var oldest = Streams.OrderBy(s => s.Value.Seen).Take(Math.Max(1, Streams.Count / 10)).Select(s => s.Key).ToList();

                foreach (var key in oldest)
                    Streams.Remove(key);

                streams += oldest.Count;
                entity = ToEntity();
                size = Size(entity);
            }

            while (size > maxBytes && liveJobs is not null)
            {
                var gone = Cursors.Where(c => !liveJobs.Contains(c.Key)).ToList();

                if (gone.Count == 0)
                    break;

                foreach (var cursor in gone.OrderBy(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(Math.Max(1, gone.Count / 10)))
                {
                    Cursors.Remove(cursor.Key);
                    cursors++;
                }

                entity = ToEntity();
                size = Size(entity);
            }

            return new LogSensorFit(entity, size, size > maxBytes, streams, cursors);
        }

        /// <summary>The bytes of the row as the configuration database stores it.</summary>
        public static long Size(LogSensorStateEntity entity) => JsonSerializer.SerializeToUtf8Bytes(entity).LongLength;


        public LogSensorStateEntity ToEntity() => new()
        {
            Cursors = [.. Cursors.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new LogSensorCursorEntity { Job = c.Key, EndTicks = c.Value.Ticks })],
            Streams = [.. Streams.OrderBy(s => s.Key.Product).ThenBy(s => s.Key.Module, StringComparer.Ordinal).ThenBy(s => s.Key.Kind, StringComparer.Ordinal)
                .Select(s => new LogSensorStreamEntity
                {
                    ProductId = s.Key.Product,
                    Module = s.Value.Module,
                    Kind = s.Value.Kind,
                    Class = s.Value.Class,
                    Tenant = s.Value.Tenant,
                    SeenTicks = s.Value.Seen.Ticks,
                    LastLineTicks = s.Value.LastLine.Ticks,
                })],
        };

        public static LogSensorState FromEntity(LogSensorStateEntity entity)
        {
            var state = new LogSensorState();

            if (entity is null)
                return state;

            foreach (var cursor in entity.Cursors ?? [])
                if (cursor?.Job is not null)
                    state.Cursors[cursor.Job] = new DateTime(cursor.EndTicks, DateTimeKind.Utc);

            foreach (var stream in entity.Streams ?? [])
            {
                if (stream is null)
                    continue;

                var value = new LogStreamState
                {
                    Module = stream.Module ?? string.Empty,
                    Kind = stream.Kind ?? string.Empty,
                    Class = stream.Class,
                    Tenant = stream.Tenant,
                    Seen = new DateTime(stream.SeenTicks, DateTimeKind.Utc),
                    LastLine = new DateTime(stream.LastLineTicks, DateTimeKind.Utc),
                };

                state.Streams[(stream.ProductId, LogSensorPaths.Segment(value.Module), LogSensorPaths.Segment(value.Kind))] = value;
            }

            return state;
        }
    }
}
