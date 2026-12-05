using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
    /// The row <see cref="LogSensorState.Fit"/> gives to write: its bytes, whether it is still over the limit (only the
    /// cursors of live jobs keep it there), and how many streams, product-level postings and cursors of gone jobs it forgot.
    /// </summary>
    public sealed record LogSensorFit(LogSensorStateEntity Entity, long Bytes, bool Over, int Streams, int Postings, int Cursors);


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

        /// <summary>
        /// Drops the postings nothing owns any more (#2041): the product-level ones of a product whose logs are not in use
        /// (or that is gone), and, for the products in use, the definitions their type no longer has or that belong to
        /// another type, in the product-level postings and in their streams' postings. A type whose sensors cannot be read
        /// keeps its definitions. The streams themselves go by <see cref="Forget"/>. Returns how many entries went.
        /// </summary>
        public int Prune(IReadOnlyList<LogSensorProduct> products, IReadOnlyDictionary<string, LogTypeSensors> types, IEnumerable<string> unreadableTypes)
        {
            var live = new Dictionary<Guid, string>();

            foreach (var product in products ?? [])
                live.TryAdd(product.ProductId, product.ProductType);

            var unreadable = (unreadableTypes ?? []).ToHashSet(StringComparer.Ordinal);
            var keys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            bool Keeps(string type, string key)
            {
                if (key == CredentialsKey)
                    return true;

                if (type is null)
                    return false;

                if (unreadable.Contains(type))
                    return key.StartsWith(DefinitionKey(type, string.Empty), StringComparison.Ordinal);

                if (!keys.TryGetValue(type, out var set))
                    keys[type] = set = types is not null && types.TryGetValue(type, out var sensors)
                        ? sensors.Definitions.Select(d => DefinitionKey(type, d.Id)).ToHashSet(StringComparer.Ordinal)
                        : [];

                return set.Contains(key);
            }

            var removed = ProductPosting.RemoveWhere(p => !live.TryGetValue(p.Product, out var type) || !Keeps(type, p.Key));

            foreach (var (key, stream) in Streams)
                if (live.TryGetValue(key.Product, out var type))
                    removed += stream.Posting.RemoveWhere(k => !Keeps(type, k));

            return removed;
        }

        /// <summary>
        /// Keeps the row within <paramref name="maxBytes"/> where it can: forgets the streams seen longest ago, a tenth at a
        /// time, then the product-level postings, then the cursors of jobs that no longer exist (<paramref name="liveJobs"/>;
        /// null: every job is live), oldest first, a tenth at a time, measuring the row again after each step. The cursors of
        /// live jobs are never forgotten (without them a restart would post windows again): a row they alone keep over the
        /// limit is returned whole and <see cref="LogSensorFit.Over"/> says so.
        /// </summary>
        public LogSensorFit Fit(long maxBytes, IReadOnlySet<string> liveJobs)
        {
            int streams = 0, postings = 0, cursors = 0;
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

            if (size > maxBytes && ProductPosting.Count > 0)
            {
                postings = ProductPosting.Count;
                ProductPosting.Clear();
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

            return new LogSensorFit(entity, size, size > maxBytes, streams, postings, cursors);
        }

        /// <summary>The bytes of the row as the configuration database stores it.</summary>
        public static long Size(LogSensorStateEntity entity) => JsonSerializer.SerializeToUtf8Bytes(entity).LongLength;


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
