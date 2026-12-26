using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NLog;

namespace HSMServer.Core.Cache
{
    /// <summary>
    /// What became of a batch of server values (<see cref="ServerValueLanes"/>): the values the product's queue did not add,
    /// by path, or a failure of the whole batch (the product is gone, the post threw, the batch was dropped from a full lane).
    /// </summary>
    public sealed record ServerValuesOutcome(IReadOnlyDictionary<string, string> NotAdded, string Failure, bool Dropped)
    {
        /// <summary>Why the value on <paramref name="path"/> was not added; null when it was.</summary>
        public string ErrorOf(string path) => NotAdded?.GetValueOrDefault(path) ?? Failure;
    }


    /// <summary>
    /// One batch of server values for a product, with what to do once it is posted (or dropped). <paramref name="Done"/> is
    /// called once, on the lane's thread; an exception it throws is logged and the lane goes on.
    /// </summary>
    public sealed record ServerValuesBatch(DateTime Time, IReadOnlyList<ServerSensorValue> Values, Action<ServerValuesOutcome> Done = null);


    /// <summary>
    /// Bounded per-product lanes for the values the server posts itself (#1847, #2041): a batch handed over returns at once,
    /// each product's lane posts its batches in order through <see cref="IServerSensorValues"/>, so a slow product queue
    /// delays only that product. A lane holds at most <c>maxPending</c> batches behind the one being posted; past it the
    /// oldest is dropped (its <see cref="ServerValuesBatch.Done"/> told so), with an Error once per stall (rule 8). A lane
    /// ends when it holds nothing; batches left at a stop are not posted.
    /// </summary>
    public sealed class ServerValueLanes
    {
        private readonly IServerSensorValues _values;
        private readonly string _owner;
        private readonly int _maxPending;
        private readonly Logger _logger;

        private readonly object _lock = new();
        private readonly Dictionary<Guid, Lane> _lanes = [];


        public ServerValueLanes(IServerSensorValues values, string owner, int maxPending, Logger logger = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPending);

            _values = values;
            _owner = owner;
            _maxPending = maxPending;
            _logger = logger ?? LogManager.GetCurrentClassLogger();
        }


        public int MaxPending => _maxPending;


        /// <summary>Hands a batch to the product's lane; returns at once.</summary>
        public void Enqueue(Guid productId, ServerValuesBatch batch, CancellationToken token)
        {
            ServerValuesBatch dropped = null;

            lock (_lock)
            {
                if (!_lanes.TryGetValue(productId, out var lane))
                    _lanes[productId] = lane = new Lane();

                lane.Pending.Enqueue(batch);

                // A lane that is not running starts with its first batch taken out: the bound below counts only the
                // batches waiting behind the one being posted.
                if (!lane.Active)
                {
                    var first = lane.Pending.Dequeue();
                    lane.Active = true;
                    lane.Running = Task.Run(() => RunAsync(productId, lane, first, token));
                }

                if (lane.Pending.Count > _maxPending)
                {
                    dropped = lane.Pending.Dequeue();

                    if (!lane.OverflowLogged)
                    {
                        lane.OverflowLogged = true;
                        _logger.Error($"{_owner}: the queue of product {productId} has not taken the values of {_maxPending} periods; " +
                                      $"the oldest are dropped, first the period ending {dropped.Time:O} (logged once until the queue answers again)");
                    }
                }
            }

            if (dropped is not null)
                Report(dropped, new ServerValuesOutcome(null, "dropped: the product's queue did not take it in time", Dropped: true));
        }

        /// <summary>The posts of a product's lane: done when it holds nothing.</summary>
        public Task WhenPosted(Guid productId)
        {
            lock (_lock)
                return _lanes.TryGetValue(productId, out var lane) ? lane.Running : Task.CompletedTask;
        }

        /// <summary>The posts of every lane: done when they hold nothing.</summary>
        public Task WhenIdle()
        {
            lock (_lock)
                return Task.WhenAll(_lanes.Values.Select(l => l.Running).ToList());
        }

        /// <summary>The batches a product's lane holds: the one being posted and those waiting behind it.</summary>
        public int Held(Guid productId)
        {
            lock (_lock)
                return _lanes.TryGetValue(productId, out var lane) ? lane.Pending.Count + (lane.Active ? 1 : 0) : 0;
        }


        // One loop over the lane's own bounded queue; it ends when the queue is empty.
        private async Task RunAsync(Guid productId, Lane lane, ServerValuesBatch batch, CancellationToken token)
        {
            while (true)
            {
                ServerValuesOutcome outcome;

                try
                {
                    var answer = await _values.AddServerValuesAsync(productId, batch.Values, token);
                    outcome = new ServerValuesOutcome(answer, answer?.GetValueOrDefault(productId.ToString()), Dropped: false);

                    lock (_lock)
                        lane.OverflowLogged = false;
                }
                catch (Exception ex)
                {
                    outcome = new ServerValuesOutcome(null, token.IsCancellationRequested ? "the server stops" : ex.Message, Dropped: false);

                    if (!token.IsCancellationRequested)
                        _logger.Error(ex, $"{_owner}: the values of product {productId} for the period ending {batch.Time:O} were not posted");
                }

                Report(batch, outcome);

                lock (_lock)
                {
                    if (lane.Pending.Count == 0 || token.IsCancellationRequested)
                    {
                        // Batches left at a stop are not posted (the server stops).
                        lane.Active = false;
                        lane.Pending.Clear();
                        _lanes.Remove(productId);
                        return;
                    }

                    batch = lane.Pending.Dequeue();
                }
            }
        }

        private void Report(ServerValuesBatch batch, ServerValuesOutcome outcome)
        {
            try
            {
                batch.Done?.Invoke(outcome);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, $"{_owner}: handling the outcome of the values of the period ending {batch.Time:O} failed");
            }
        }


        private sealed class Lane
        {
            public readonly Queue<ServerValuesBatch> Pending = new();
            public Task Running = Task.CompletedTask;
            public bool Active;
            public bool OverflowLogged;
        }
    }
}
