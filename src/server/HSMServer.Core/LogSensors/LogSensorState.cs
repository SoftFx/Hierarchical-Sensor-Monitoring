using System;
using System.Collections.Generic;
using System.Linq;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;

namespace HSMServer.Core.LogSensors
{
    /// <summary>
    /// A stream of a product as the sensors from logs know it: its path segments (application and log, sanitized), the
    /// values it came from (for the link), where it was last seen, its last line, and the sensors posted every window once
    /// created (credentials and count definitions).
    /// </summary>
    public sealed class LogStreamState
    {
        public string Application { get; set; }

        public string Log { get; set; }

        public string Class { get; set; }

        public string Tenant { get; set; }

        // The end of the last window with lines.
        public DateTime Seen { get; set; }

        // The time of the last line; MinValue: unknown.
        public DateTime LastLine { get; set; }

        public HashSet<string> Posting { get; } = new(StringComparer.Ordinal);
    }


    /// <summary>
    /// Where the sensors from logs stopped (#2041, owner decision 8), kept in one row of the configuration database so a
    /// restart catches up its downtime: the end of the last window each job posted, the streams of each product, and the
    /// product-level sensors posted every window once created. Not thread-safe: the scheduler guards it.
    /// </summary>
    public sealed class LogSensorState
    {
        public const string CredentialsKey = "credentials";


        public Dictionary<string, DateTime> Cursors { get; } = new(StringComparer.Ordinal);

        public Dictionary<(Guid Product, string Application, string Log), LogStreamState> Streams { get; } = [];

        public HashSet<(Guid Product, string Key)> ProductPosting { get; } = [];


        public static string DefinitionKey(string type, string id) => $"d/{type}/{id}";

        public int StreamsOf(Guid productId) => Streams.Keys.Count(k => k.Product == productId);

        /// <summary>Forgets the streams unseen since <paramref name="before"/>; returns how many.</summary>
        public int Forget(DateTime before)
        {
            var stale = Streams.Where(s => s.Value.Seen < before).Select(s => s.Key).ToList();

            foreach (var key in stale)
                Streams.Remove(key);

            return stale.Count;
        }


        public LogSensorStateEntity ToEntity() => new()
        {
            Cursors = [.. Cursors.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new LogSensorCursorEntity { Job = c.Key, EndTicks = c.Value.Ticks })],
            Streams = [.. Streams.OrderBy(s => s.Key.Product).ThenBy(s => s.Key.Application, StringComparer.Ordinal).ThenBy(s => s.Key.Log, StringComparer.Ordinal)
                .Select(s => new LogSensorStreamEntity
                {
                    ProductId = s.Key.Product,
                    Application = s.Value.Application,
                    Log = s.Value.Log,
                    Class = s.Value.Class,
                    Tenant = s.Value.Tenant,
                    SeenTicks = s.Value.Seen.Ticks,
                    LastLineTicks = s.Value.LastLine.Ticks,
                    Posting = [.. s.Value.Posting.Order(StringComparer.Ordinal)],
                })],
            Products = [.. ProductPosting.OrderBy(p => p.Product).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new LogSensorPostingEntity { ProductId = p.Product, Key = p.Key })],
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
                    Application = stream.Application ?? string.Empty,
                    Log = stream.Log ?? string.Empty,
                    Class = stream.Class,
                    Tenant = stream.Tenant,
                    Seen = new DateTime(stream.SeenTicks, DateTimeKind.Utc),
                    LastLine = new DateTime(stream.LastLineTicks, DateTimeKind.Utc),
                };

                foreach (var key in stream.Posting ?? [])
                    value.Posting.Add(key);

                state.Streams[(stream.ProductId, LogSensorPaths.Segment(value.Application), LogSensorPaths.Segment(value.Log))] = value;
            }

            foreach (var posting in entity.Products ?? [])
                if (posting?.Key is not null)
                    state.ProductPosting.Add((posting.ProductId, posting.Key));

            return state;
        }
    }
}
