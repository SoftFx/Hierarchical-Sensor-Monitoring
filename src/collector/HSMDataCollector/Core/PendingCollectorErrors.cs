using System;
using System.Collections.Generic;
using HSMDataCollector.Exceptions;


namespace HSMDataCollector.Core
{
    /// <summary>
    /// The second half of the deduplicated error channel: puts an error the deduplicator let through into the
    /// <c>Collector errors</c> sensor (#1772).
    /// </summary>
    /// <remarks>
    /// A sensor value is taken only while the collector accepts data (Starting, Running, Stopping). An error reported
    /// while it does not (before the first Start: a configuration mistake of the host; or between a Stop and the next
    /// Start) is kept here and sent when the collector reaches Running, after its sensors are registered. The kept
    /// errors are coalesced by message: one value per message, with the number of times it was reported in that
    /// time ("message N times", the deduplicator's wording). The store is bounded by the
    /// deduplicator's own bound of distinct messages; when
    /// full, the oldest kept message is dropped and counted, and the count is reported with the kept ones. Every
    /// error is in the log already, at the moment it was reported. (The bound is <c>CollectorOptions.MaxDeduplicatedMessages</c>.)
    ///
    /// The decision "send now or keep" and the take of the kept errors at Running are made under one lock, and the
    /// Running status is set before that take: an error that saw the collector not accepting data is either taken by
    /// that delivery or seen by a later one, never both and never neither.
    /// </remarks>
    internal sealed class PendingCollectorErrors : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Func<bool> _canAcceptData;
        private readonly Func<Action<string>> _sink;
        private readonly int _maxMessages;

        // The kept messages by text, and their order of arrival (the oldest is the first to be dropped).
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new LinkedList<string>();

        private long _droppedMessages;
        private bool _disposed;


        /// <param name="canAcceptData">Whether the collector takes sensor values now.</param>
        /// <param name="sink">The send of the <c>Collector errors</c> sensor, or null while the host has not added it.</param>
        /// <param name="maxMessages">The most distinct messages kept.</param>
        internal PendingCollectorErrors(Func<bool> canAcceptData, Func<Action<string>> sink, int maxMessages)
        {
            _canAcceptData = canAcceptData ?? throw new ArgumentNullException(nameof(canAcceptData));
            _sink = sink ?? throw new ArgumentNullException(nameof(sink));
            _maxMessages = maxMessages > 0 ? maxMessages : 1;
        }


        /// <summary>The number of distinct messages kept for the next Running (for tests).</summary>
        internal int Count
        {
            get
            {
                lock (_lock)
                    return _counts.Count;
            }
        }

        /// <summary>
        /// An error the deduplicator let through, standing for <paramref name="count"/> reports of
        /// <paramref name="message"/>. Sent now when the collector takes values, kept otherwise. Never throws.
        /// </summary>
        internal void Report(string message, int count)
        {
            if (message == null)
                return;

            lock (_lock)
            {
                if (_disposed)
                    return;

                if (!_canAcceptData())
                {
                    Keep(message, Math.Max(count, 1));
                    return;
                }
            }

            // Outside the lock: the send runs sensor code, whose exception handler reaches the host.
            Send(_sink(), MessageDeduplicator.BuildMessage(message, count));
        }

        /// <summary>
        /// Sends the kept errors. Called when the collector has become Running. Without the
        /// <c>Collector errors</c> sensor they are dropped (they are in the log). Never throws.
        /// </summary>
        internal void Deliver()
        {
            List<string> messages;
            long dropped;

            lock (_lock)
            {
                if (_disposed || (_counts.Count == 0 && _droppedMessages == 0))
                    return;

                messages = new List<string>(_order.Count);

                foreach (var message in _order)
                    messages.Add(MessageDeduplicator.BuildMessage(message, _counts[message]));

                dropped = _droppedMessages;

                Clear();
            }

            var sink = _sink();

            if (sink == null)
                return;

            foreach (var message in messages)
                Send(sink, message);

            if (dropped > 0)
                Send(sink, $"{dropped} more collector error(s) reported while the collector was not running were not kept: more than {_maxMessages} different errors waited for the start.");
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _disposed = true;
                Clear();
            }
        }

        // Caller holds _lock.
        private void Keep(string message, int count)
        {
            if (_counts.TryGetValue(message, out var kept))
            {
                _counts[message] = kept > int.MaxValue - count ? int.MaxValue : kept + count;
                return;
            }

            if (_counts.Count >= _maxMessages)
            {
                var oldest = _order.First;

                _order.RemoveFirst();
                _counts.Remove(oldest.Value);
                _droppedMessages++;
            }

            _counts.Add(message, count);
            _order.AddLast(message);
        }

        // Caller holds _lock.
        private void Clear()
        {
            _counts.Clear();
            _order.Clear();
            _droppedMessages = 0;
        }

        private static void Send(Action<string> sink, string message)
        {
            try
            {
                sink?.Invoke(message);
            }
            catch (Exception)
            {
                // The error is in the log already; a failing send must not reach the reporter (rule 6).
            }
        }
    }
}
