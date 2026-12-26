using HSMServer.Core.Model;
using HSMServer.Middleware;
using System;
using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace HSMServer.SensorApi.Sessions
{
    // What the registry tells about one open session. A snapshot: the values do not change
    // after it is taken.
    public sealed record CollectorSessionInfo(
        Guid Id,
        Guid ProductId,
        string ProductName,
        Guid KeyId,
        string KeyName,
        string ClientName,
        string CollectorKind,
        string CollectorVersion,
        string AgentVersion,
        string RemoteIP,
        DateTime ConnectedAtUtc,
        DateTime LastFrameAtUtc);


    // How a session ended, for the line that reports it. `Abnormal` sessions are logged as a
    // warning: anything but an orderly close by either side or a close for shutdown.
    internal sealed record SessionEnd(string Text, bool Abnormal);


    internal enum SessionFrameKind
    {
        Text,
        Binary,
        Close,
        TooBig,
    }


    // One inbound message. Dispose returns the buffer it may have rented to where it came from.
    internal readonly struct SessionFrame(SessionFrameKind kind, byte[] buffer, int length, byte[] rented, IFrameMemory memory = null) : IDisposable
    {
        public SessionFrameKind Kind { get; } = kind;

        public int Length { get; } = length;

        public ReadOnlyMemory<byte> Payload => buffer.AsMemory(0, Length);


        public void Dispose()
        {
            if (rented is not null)
                (memory ?? SharedPoolFrameMemory.Instance).Return(rented);
        }
    }


    // What a WebSocket of a collector is: its ordinary session, or one of the two connections paired
    // with it (#1845 tables, #1884 files).
    internal enum SessionKind : byte
    {
        Session,
        Table,
        File,
    }


    // One collector's WebSocket and who is on the other end of it. The receive side belongs
    // to the handler loop alone; sends may come from any thread (acks from the loop, a
    // close at shutdown, pushes later) and are serialized here.
    internal sealed class CollectorSession : IDisposable
    {
        // Most frames are small. A larger one borrows from the pool for as long as it is
        // being handled, so an idle session holds only this.
        private const int IdleBufferBytes = 4 * 1024;

        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

        private readonly SemaphoreSlim _sendLock = new(1, 1);

        // Cancelled when the server ends the session (a close it starts, an abort): what the loop
        // waits for besides the socket (the table frame budget) stops waiting then.
        private readonly CancellationTokenSource _ending = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly byte[] _receiveBuffer = new byte[IdleBufferBytes];
        private readonly WebSocket _socket;

        private volatile PublicApiRequestInfo _caller;
        private string _callerProductName;
        private string _callerKeyName;

        private long _lastFrameTicks;
        private volatile string _endReason;

        // For the close line. The first cause noted wins: what follows it (the handshake it
        // starts, the exception the loop then sees) is its consequence, not another cause.
        private SessionEnd _end;
        private readonly long _openedTimestamp = Stopwatch.GetTimestamp();
        private long _lastReceivedTimestamp;
        private long _framesIn;
        private long _bytesIn;
        private long _framesOut;
        private long _bytesOut;
        private long _valuesAccepted;
        private long _requestsRefused;

        // A table connection's blocks (#1845), for its close line.
        private long _blocksStored;
        private long _blocksDuplicate;
        private long _blocksAllRefused;
        private long _blocksInvalid;
        private long _blockFaults;
        private long _tablesRefused;

        // A file connection's pieces and uploads (#1884), for its close line.
        private long _piecesStored;
        private long _pieceBytesStored;
        private long _piecesRepeated;
        private long _piecesRefused;
        private long _uploadsBegun;
        private long _uploadsStored;
        private long _uploadsDiscarded;

        // Guards the three fields below: which of the two, the handler loop or a close
        // asked for from outside, gets to the socket first.
        private readonly object _gate = new();
        private bool _handling;
        private bool _closing;
        private (WebSocketCloseStatus Status, string Reason)? _closeRequest;


        public Guid Id { get; } = Guid.NewGuid();

        // The first eight hex digits of the id: what the log lines of one session share.
        public string ShortId => Id.ToString("N")[..8];

        public Guid KeyId { get; }

        public string RemoteIP { get; }

        public string ClientName { get; }

        public string CollectorKind { get; }

        public string CollectorVersion { get; }

        public string AgentVersion { get; }

        // The X-Agent-Platform the agent stated on the upgrade (#2040, part W2): picks the host log
        // configuration its directive names. Null when it stated none (linux).
        public string AgentPlatform { get; }

        public DateTime ConnectedAtUtc { get; }

        // A table connection (#1845) carries blocks only, a file connection (#1884) the pieces of large
        // files; each belongs to the ordinary session `PairedSessionId` of the same collector.
        public SessionKind Kind { get; }

        public bool IsTable => Kind == SessionKind.Table;

        public bool IsFile => Kind == SessionKind.File;

        public bool IsPaired => Kind != SessionKind.Session;

        // Completed when the connection's handler is done with it, its cleanup included: a file
        // connection that replaces another waits for this before its hello (#1884).
        public Task Ended => _ended.Task;

        // The uploads of a file connection; null for the other kinds.
        internal Files.FileConnection Files { get; set; }

        public Guid PairedSessionId { get; }

        public CancellationToken Ending => _ending.Token;

        // The producer id of the last block of a table connection, for the check that two live
        // connections do not share one (the registry keeps one entry per connection).
        internal (Guid Product, Guid Producer)? LastProducer { get; set; }

        // Who the session acts for, as last resolved from the cache. Replaced by the
        // handler loop when the key or the product changed; read by the registry.
        public PublicApiRequestInfo Caller => _caller;

        // Why the session ended, when the server ended it without a close handshake.
        public string EndReason => _endReason;

        // Who ended the session and how; null while nothing was noted.
        public SessionEnd End => Volatile.Read(ref _end);

        public TimeSpan Lifetime => Stopwatch.GetElapsedTime(_openedTimestamp);

        // Since the last complete frame from the collector (or since the upgrade, before one).
        public TimeSpan SinceLastFrame
        {
            get
            {
                var last = Interlocked.Read(ref _lastReceivedTimestamp);

                return Stopwatch.GetElapsedTime(last == 0 ? _openedTimestamp : last);
            }
        }

        public long FramesIn => Interlocked.Read(ref _framesIn);

        public long BytesIn => Interlocked.Read(ref _bytesIn);

        public long FramesOut => Interlocked.Read(ref _framesOut);

        public long BytesOut => Interlocked.Read(ref _bytesOut);

        public long ValuesAccepted => Interlocked.Read(ref _valuesAccepted);

        public long RequestsRefused => Interlocked.Read(ref _requestsRefused);

        public long BlocksStored => Interlocked.Read(ref _blocksStored);

        public long BlocksDuplicate => Interlocked.Read(ref _blocksDuplicate);

        public long BlocksAllRefused => Interlocked.Read(ref _blocksAllRefused);

        public long BlocksInvalid => Interlocked.Read(ref _blocksInvalid);

        public long BlockFaults => Interlocked.Read(ref _blockFaults);

        public long TablesRefused => Interlocked.Read(ref _tablesRefused);

        public long PiecesStored => Interlocked.Read(ref _piecesStored);

        public long PieceBytesStored => Interlocked.Read(ref _pieceBytesStored);

        public long PiecesRepeated => Interlocked.Read(ref _piecesRepeated);

        public long PiecesRefused => Interlocked.Read(ref _piecesRefused);

        public long UploadsBegun => Interlocked.Read(ref _uploadsBegun);

        public long UploadsStored => Interlocked.Read(ref _uploadsStored);

        public long UploadsDiscarded => Interlocked.Read(ref _uploadsDiscarded);

        // Short ids: what the log lines of the connection and of its session share.
        public string PairedShortId => PairedSessionId.ToString("N")[..8];


        public CollectorSession(WebSocket socket, PublicApiRequestInfo caller, string collectorKind, string collectorVersion, string agentVersion, DateTime utcNow,
            Guid? pairedSessionId = null, SessionKind kind = SessionKind.Session, string agentPlatform = null)
        {
            _socket = socket;
            Kind = pairedSessionId is null ? SessionKind.Session : kind == SessionKind.Session ? SessionKind.Table : kind;
            PairedSessionId = pairedSessionId ?? Guid.Empty;

            SetCaller(caller);
            KeyId = caller.Key.Id;
            RemoteIP = caller.RemoteIP;
            ClientName = caller.CollectorName;
            CollectorKind = collectorKind;
            CollectorVersion = collectorVersion;
            AgentVersion = agentVersion;
            AgentPlatform = agentPlatform;
            ConnectedAtUtc = utcNow;

            _lastFrameTicks = utcNow.Ticks;
        }


        public void SetCaller(PublicApiRequestInfo caller)
        {
            _callerProductName = caller.Product.DisplayName;
            _callerKeyName = caller.Key.DisplayName;
            _caller = caller;
        }

        // The caller holds the product and key objects and a telemetry path built from
        // their names. It is stale when the cache hands out other objects, or when one of
        // the names was changed in place.
        public bool IsCallerCurrent(AccessKeyModel key, ProductModel product)
        {
            var caller = _caller;

            return ReferenceEquals(caller.Key, key) && ReferenceEquals(caller.Product, product) &&
                   _callerProductName == product.DisplayName && _callerKeyName == key.DisplayName;
        }

        public void Touch(DateTime utcNow) => Volatile.Write(ref _lastFrameTicks, utcNow.Ticks);

        public void CountValuesAccepted(int count) => Interlocked.Add(ref _valuesAccepted, Math.Max(count, 0));

        public void CountRequestRefused() => Interlocked.Increment(ref _requestsRefused);

        public void CountBlockStored(int tablesRefused)
        {
            Interlocked.Increment(ref _blocksStored);
            Interlocked.Add(ref _tablesRefused, tablesRefused);
        }

        public void CountBlockDuplicate() => Interlocked.Increment(ref _blocksDuplicate);

        public void CountBlockAllRefused(int tablesRefused)
        {
            Interlocked.Increment(ref _blocksAllRefused);
            Interlocked.Add(ref _tablesRefused, tablesRefused);
        }

        public void CountBlockInvalid() => Interlocked.Increment(ref _blocksInvalid);

        public void CountBlockFault() => Interlocked.Increment(ref _blockFaults);

        public void CountPieceStored(long bytes)
        {
            Interlocked.Increment(ref _piecesStored);
            Interlocked.Add(ref _pieceBytesStored, bytes);
        }

        public void CountPieceRepeated() => Interlocked.Increment(ref _piecesRepeated);

        public void CountPieceRefused() => Interlocked.Increment(ref _piecesRefused);

        public void CountUploadBegun() => Interlocked.Increment(ref _uploadsBegun);

        public void CountUploadStored() => Interlocked.Increment(ref _uploadsStored);

        public void CountUploadDiscarded() => Interlocked.Increment(ref _uploadsDiscarded);

        // The handler is done with the connection.
        public void MarkEnded() => _ended.TrySetResult();

        public void NoteEnd(string text, bool abnormal)
        {
            while (true)
            {
                var noted = Volatile.Read(ref _end);

                // The first cause stands. The one exception: a close that was announced as
                // orderly and then did not complete (the handshake failed or timed out and the
                // connection was cut) is not an orderly close, and the line must say so.
                if (noted is not null && (noted.Abnormal || !abnormal))
                    return;

                var end = noted is null ? new SessionEnd(text, abnormal) : new SessionEnd($"{noted.Text}, and then {text}", Abnormal: true);

                if (Interlocked.CompareExchange(ref _end, end, noted) == noted)
                    return;
            }
        }

        // The collector's close frame arrived: its code and reason are on the socket now.
        public void NoteCollectorClose()
        {
            var status = _socket.CloseStatus;
            var code = status is null ? "no status code" : ((int)status.Value).ToString(System.Globalization.CultureInfo.InvariantCulture);

            NoteEnd($"the collector closed it with {code}{DescribeReason(_socket.CloseStatusDescription)}", abnormal: !IsOrderly(status));
        }

        // A close of either side with these codes is a planned one: a stop, a restart.
        // 1005 is what a close frame without a status code reads as.
        public static bool IsOrderly(WebSocketCloseStatus? status) =>
            status is WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable or WebSocketCloseStatus.Empty;

        // ", reason "..."" or ", no reason", for a close reason that came from either side.
        // RFC 6455 allows 123 bytes of reason; it is bounded here all the same.
        public static string DescribeReason(string reason) =>
            string.IsNullOrEmpty(reason) ? ", no reason" : $", reason \"{Printable(reason, 123)}\"";

        // Text a client supplied (a header, a close reason), made safe for one log line:
        // control characters and line breaks become '?', and it is cut to `limit` characters,
        // so a client can neither forge log lines nor flood one.
        public static string Printable(string text, int limit = 100)
        {
            if (text is null)
                return null;

            var cut = text.Length > limit;
            var length = cut ? limit : text.Length;

            // Not half of a surrogate pair at the cut.
            if (cut && length > 0 && char.IsHighSurrogate(text[length - 1]))
                length--;

            var printable = string.Create(length, text, static (span, source) =>
            {
                for (var i = 0; i < span.Length; i++)
                {
                    var c = source[i];

                    // U+2028 / U+2029 are not control characters, but they break a line.
                    span[i] = char.IsControl(c) || c == '\u2028' || c == '\u2029' ? '?' : c;
                }
            });

            return cut ? printable + "..." : printable;
        }

        public CollectorSessionInfo ToInfo()
        {
            var caller = Caller;

            return new CollectorSessionInfo(Id, caller.Product.Id, caller.Product.DisplayName, KeyId, caller.Key.DisplayName, ClientName,
                CollectorKind, CollectorVersion, AgentVersion, RemoteIP, ConnectedAtUtc, new DateTime(Volatile.Read(ref _lastFrameTicks), DateTimeKind.Utc));
        }


        // The handler loop is about to act on a frame. False when a close asked for from
        // outside is already on its way: the frame must then be left alone, neither stored
        // nor answered, so the collector sends it again elsewhere and nothing is doubled.
        public bool TryBeginFrame()
        {
            lock (_gate)
            {
                if (_closing)
                    return false;

                _handling = true;
                return true;
            }
        }

        // The frame is done and its answer is out. Returns the close that was asked for
        // meanwhile, for the loop to carry out now.
        public (WebSocketCloseStatus Status, string Reason)? EndFrame()
        {
            lock (_gate)
            {
                _handling = false;

                var request = _closeRequest;
                _closeRequest = null;

                return request;
            }
        }

        // True once the server is ending the session from outside the handler loop (shutdown):
        // its close went out, or waits for the frame in progress. Nothing more is pushed then.
        public bool IsClosing
        {
            get
            {
                lock (_gate)
                    return _closing || _closeRequest is not null;
            }
        }

        // True while a close asked for from outside waits for the frame in progress.
        internal bool HasDeferredClose
        {
            get
            {
                lock (_gate)
                    return _closeRequest is not null;
            }
        }

        // Reads one whole message. Only the handler loop calls it. `progressed` is called
        // after every read from the socket with the number of bytes it brought, so the
        // caller can tell a frame that is still arriving from a collector that went silent.
        //
        // `memory` gives the buffers of a frame that outgrows the session's own (the shared pool when
        // null); it may make the read wait (the table frame budget, #1845).
        public async ValueTask<SessionFrame> ReceiveAsync(int maxFrameBytes, Action<int> progressed, CancellationToken token, IFrameMemory memory = null)
        {
            memory ??= SharedPoolFrameMemory.Instance;

            var buffer = _receiveBuffer;
            byte[] rented = null;
            var total = 0;

            try
            {
                while (true)
                {
                    var result = await _socket.ReceiveAsync(buffer.AsMemory(total), token);

                    progressed?.Invoke(result.Count);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Received(0);
                        Return(memory, ref rented);
                        return new SessionFrame(SessionFrameKind.Close, buffer, 0, null);
                    }

                    total += result.Count;

                    // Checked as the bytes arrive: a frame over the limit is never buffered
                    // beyond one byte past it.
                    if (total > maxFrameBytes)
                    {
                        Received(total);
                        Return(memory, ref rented);
                        return new SessionFrame(SessionFrameKind.TooBig, buffer, 0, null);
                    }

                    if (result.EndOfMessage)
                    {
                        Received(total);

                        var kind = result.MessageType == WebSocketMessageType.Text ? SessionFrameKind.Text : SessionFrameKind.Binary;
                        return new SessionFrame(kind, buffer, total, rented, memory);
                    }

                    if (total == buffer.Length)
                    {
                        // One byte past the limit is enough room to see a frame go over it.
                        var next = await memory.RentAsync((int)Math.Min(buffer.Length * 2L, maxFrameBytes + 1L), token);

                        buffer.AsSpan(0, total).CopyTo(next);
                        Return(memory, ref rented);

                        rented = next;
                        buffer = next;
                    }
                }
            }
            catch
            {
                Return(memory, ref rented);
                throw;
            }
        }

        public async Task SendAsync(ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            await _sendLock.WaitAsync(token);

            try
            {
                await _socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, token);

                Interlocked.Increment(ref _framesOut);
                Interlocked.Add(ref _bytesOut, frame.Length);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        // The whole close handshake, from the handler loop (no receive is pending there):
        // our close frame, then the peer's. Bounded; a peer that does not answer is cut off.
        public async Task CloseAsync(WebSocketCloseStatus status, string reason)
        {
            NoteServerClose(status, reason);

            using var timeout = new CancellationTokenSource(CloseTimeout);

            try
            {
                await _sendLock.WaitAsync(timeout.Token);

                try
                {
                    if (_socket.State == WebSocketState.Open)
                        await _socket.CloseAsync(status, reason, timeout.Token);
                    else if (_socket.State == WebSocketState.CloseReceived)
                        await _socket.CloseOutputAsync(status, reason, timeout.Token);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                _socket.Abort();
            }
        }

        // A close asked for from outside the handler loop (shutdown). While the loop waits
        // in a receive, our half of the close goes out at once and the loop ends when it
        // reads the peer's. While the loop is busy with a frame, the close waits for it: the
        // frame's answer goes out first, so a batch that was stored is also acknowledged.
        public async Task SignalCloseAsync(WebSocketCloseStatus status, string reason, CancellationToken token)
        {
            lock (_gate)
            {
                if (_handling)
                {
                    // The first close asked for stands: the shutdown's 1001 is not overwritten by the 1000 of
                    // the session ending under it.
                    _closeRequest ??= (status, reason);
                    return;
                }

                _closing = true;
            }

            NoteServerClose(status, reason);

            try
            {
                await _sendLock.WaitAsync(token);

                try
                {
                    if (_socket.State == WebSocketState.Open)
                        await _socket.CloseOutputAsync(status, reason, token);
                }
                finally
                {
                    _sendLock.Release();
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                Abort(reason);
            }
        }

        // Ends the session without a handshake; the loop's pending receive fails.
        public void Abort(string reason)
        {
            NoteEnd($"the server cut the connection without a close handshake: {reason}", abnormal: true);

            _endReason ??= reason;
            _socket.Abort();
            SignalEnding();
        }

        public bool IsOpen => _socket.State == WebSocketState.Open;

        public void Dispose()
        {
            _socket.Dispose();
            _sendLock.Dispose();
            _ending.Dispose();
        }


        private void NoteServerClose(WebSocketCloseStatus status, string reason)
        {
            NoteEnd($"the server closed it with {(int)status}{DescribeReason(reason)}", abnormal: !IsOrderly(status));
            SignalEnding();
        }

        private void SignalEnding()
        {
            try
            {
                _ending.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ended and disposed already.
            }
        }

        // One complete frame (or a close, or a frame refused as too big) arrived.
        private void Received(int bytes)
        {
            Interlocked.Increment(ref _framesIn);
            Interlocked.Add(ref _bytesIn, bytes);
            Interlocked.Exchange(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());
        }

        private static void Return(IFrameMemory memory, ref byte[] rented)
        {
            if (rented is not null)
            {
                memory.Return(rented);
                rented = null;
            }
        }
    }
}
