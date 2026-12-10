using System;
using System.Collections.Generic;
using System.Threading;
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
    ///
    /// An error sent because the collector took values can still be refused: a Stop may end between the check and the
    /// send. The send says so (the queue's refusal), and the error is then kept like one reported while stopped. If a
    /// delivery ran meanwhile (the collector was started again), the store it took is gone, so the error is sent again
    /// instead of kept; that happens only once per full Stop and Start, never in a busy loop.
    /// </remarks>
    internal sealed class PendingCollectorErrors : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Func<bool> _canAcceptData;
        private readonly Func<Func<string, bool>> _sink;
        private readonly int _maxMessages;

        // The kept messages by text, and their order of arrival (the oldest is the first to be dropped).
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new LinkedList<string>();

        private long _droppedMessages;
        private bool _disposed;

        // Incremented by every delivery, under _lock: tells a send refused by a stopped collector whether a delivery
        // took the store since its check.
        private long _deliveries;

        private long _keptReports;
        private long _sentReports;


        /// <param name="canAcceptData">Whether the collector takes sensor values now.</param>
        /// <param name="sink">
        /// The send of the <c>Collector errors</c> sensor, or null while the host has not added it. The send returns
        /// true when the value was refused because the collector or its queue no longer takes values.
        /// </param>
        /// <param name="maxMessages">The most distinct messages kept.</param>
        internal PendingCollectorErrors(Func<bool> canAcceptData, Func<Func<string, bool>> sink, int maxMessages)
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

        /// <summary>For tests: reports kept for a later delivery, and reports sent at once (the two paths).</summary>
        internal long KeptReports => Interlocked.Read(ref _keptReports);

        internal long SentReports => Interlocked.Read(ref _sentReports);

        /// <summary>
        /// For tests: called by <see cref="Report"/> after its check found the collector taking values and before the
        /// send, outside the lock, so a test can end a Stop exactly there.
        /// </summary>
        internal Action BetweenCheckAndSendForTests { get; set; }

        /// <summary>
        /// An error the deduplicator let through, standing for <paramref name="count"/> reports of
        /// <paramref name="message"/>. Sent now when the collector takes values, kept otherwise. Never throws.
        /// </summary>
        internal void Report(string message, int count)
        {
            if (message == null)
                return;

            count = Math.Max(count, 1);

            var text = MessageDeduplicator.BuildMessage(message, count);

            while (true)
            {
                long deliveries;

                lock (_lock)
                {
                    if (_disposed)
                        return;

                    if (!_canAcceptData())
                    {
                        Keep(message, count);
                        Interlocked.Increment(ref _keptReports);
                        return;
                    }

                    deliveries = _deliveries;
                }

                try { BetweenCheckAndSendForTests?.Invoke(); }
                catch (Exception) { }

                // Outside the lock: the send runs sensor code, whose exception handler reaches the host.
                var sink = _sink();

                if (sink == null)
                    return;

                if (!Send(sink, text))
                {
                    Interlocked.Increment(ref _sentReports);
                    return;
                }

                // Refused: a Stop ended after the check above. Kept for the next Running, unless a delivery ran since
                // (the collector runs again): then the send is tried again.
                lock (_lock)
                {
                    if (_disposed)
                        return;

                    if (_deliveries == deliveries)
                    {
                        Keep(message, count);
                        Interlocked.Increment(ref _keptReports);
                        return;
                    }
                }
            }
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
                if (_disposed)
                    return;

                _deliveries++;

                if (_counts.Count == 0 && _droppedMessages == 0)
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

        // True when the collector refused the value because it no longer takes values.
        private static bool Send(Func<string, bool> sink, string message)
        {
            try
            {
                return sink != null && sink(message);
            }
            catch (Exception)
            {
                // The error is in the log already; a failing send must not reach the reporter (rule 6).
                return false;
            }
        }
    }
}
