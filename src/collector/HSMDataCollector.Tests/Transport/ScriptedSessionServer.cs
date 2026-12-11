#if NET5_0_OR_GREATER
#nullable disable
#endif

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HSMDataCollector.Tests.Transport
{
    /// <summary>
    /// The server side of a collector session, scripted by a test: it accepts or refuses the
    /// upgrade, says hello, acknowledges requests with a chosen status or not at all, drops
    /// sessions, and records everything the collector sent, including any plain HTTP request,
    /// which a collector on a session must never make.
    ///
    /// The WebSocket protocol is <see cref="HttpListener"/>'s; this class speaks only the JSON
    /// envelope of the session (aicontext/features/api/wire-contract/feature.md).
    ///
    /// Used by the session tests of both collector test projects and by the managed
    /// conformance driver.
    /// </summary>
    public sealed partial class ScriptedSessionServer : IDisposable
    {
        public const string Subprotocol = "hsm.sensors.v1";

        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly ConcurrentQueue<SessionRequest> _requests = new ConcurrentQueue<SessionRequest>();
        private readonly ConcurrentQueue<string> _httpRequests = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<int> _closes = new ConcurrentQueue<int>();
        private readonly ConcurrentDictionary<int, WebSocket> _open = new ConcurrentDictionary<int, WebSocket>();
        // The HTTP context of each open session: dropping a session also drops its TCP connection through it.
        private readonly ConcurrentDictionary<int, HttpListenerContext> _openContexts = new ConcurrentDictionary<int, HttpListenerContext>();
        // The open sessions that have had their hello: what a push goes to.
        private readonly ConcurrentDictionary<int, WebSocket> _greeted = new ConcurrentDictionary<int, WebSocket>();
        // A WebSocket takes one send at a time; acks come from the session loops, pushes from the test.
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string, int> _ackStatus = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private readonly Task _loop;

        // Guards the counters of the script: they are set by the test and counted down by the
        // sessions, and a check-then-act on two threads would lose one of the two.
        private readonly object _script = new object();

        private Dictionary<string, string> _upgradeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private int _refuseStatus;
        private int _listFramesBeforeFailure = -1;
        private int _listFailStatus;
        private int _silentRequests;
        private string _silentListText;
        private int _silentListFrames;
        private string _holdAckPath;
        private int _acksToHold;
        private int _answerPings = 1;
        private int _sessions;
        private int _refused;
        private int _pings;

        public ScriptedSessionServer()
        {
            // A probed port is free only until the probe stops: two servers starting at once
            // can probe the same port, and the second listen then dies on the prefix conflict.
            // Claim the port by listening on it and take another one when the claim is lost.
            for (var attempt = 0; ; attempt++)
            {
                var listener = new HttpListener();
                var port = GetFreeTcpPort();
                listener.Prefixes.Add($"http://localhost:{port}/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    Port = port;
                    break;
                }
                catch (HttpListenerException) when (attempt < 9)
                {
                    listener.Close();
                }
            }

            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        /// <summary>For <c>CollectorOptions.ServerAddress</c>; plaintext, so the collector needs AllowPlaintextTransport.</summary>
        public string ServerAddress => "http://localhost";

        // --- the script ---

        /// <summary>What the hello of the sessions accepted from now on states.</summary>
        public int MaxFrameBytes { get; set; } = 4 * 1024 * 1024;

        public int HeartbeatSeconds { get; set; } = 30;

        /// <summary>Every upgrade from now on is refused with this HTTP status.</summary>
        public void RefuseUpgrades(int status) => Volatile.Write(ref _refuseStatus, status);

        public void AcceptUpgrades() => Volatile.Write(ref _refuseStatus, 0);

        /// <summary>Requests of <paramref name="op"/> are acknowledged with this status from now on (200 by default).</summary>
        public void AckWith(string op, int status) => _ackStatus[op] = status;

        private readonly ConcurrentDictionary<string, string> _registrationErrors = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// A successful ack of a <c>commands</c> request that carries <paramref name="path"/> names it with
        /// <paramref name="error"/>, as the server names a registration it refuses.
        /// </summary>
        public void RefuseRegistrationOf(string path, string error) => _registrationErrors[path] = error;

        private readonly ConcurrentDictionary<string, int> _faultingPaths = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>A <c>commands</c> request whose body carries <paramref name="path"/> is answered <paramref name="status"/>, every time.</summary>
        public void FaultCommandsCarrying(string path, int status) => _faultingPaths[path] = status;

        /// <summary>
        /// The next <paramref name="requests"/> requests of <paramref name="op"/> whose frame contains <paramref name="text"/>
        /// are answered <paramref name="status"/> (-1: every one, 0: lifts it), whatever the other scripts say (#2118).
        /// With an <paramref name="errorPath"/> a 2xx ack carries <paramref name="error"/> as the per-path error of that path.
        /// </summary>
        public void AckRequestsContaining(string op, string text, int status, int requests, string errorPath = null, string error = null)
        {
            lock (_script)
            {
                _ackTextOp = op;
                _ackText = text;
                _ackTextStatus = status;
                _ackTextRequests = requests;
                _ackTextBody = errorPath == null ? null : JsonSerializer.Serialize(new Dictionary<string, string> { [errorPath] = error });
            }
        }

        private string _ackTextOp;
        private string _ackText;
        private int _ackTextStatus;
        private int _ackTextRequests;
        private string _ackTextBody;

        private int? ScriptedForText(string op, string frame, out string ackBody)
        {
            ackBody = null;

            lock (_script)
            {
                if (_ackTextRequests == 0 || op != _ackTextOp || !frame.Contains(_ackText))
                    return null;

                if (_ackTextRequests > 0)
                    _ackTextRequests--;

                ackBody = _ackTextBody;
                return _ackTextStatus;
            }
        }

        private int? FaultFor(string op, string body)
        {
            if (op != "commands" || _faultingPaths.IsEmpty || string.IsNullOrEmpty(body))
                return null;

            foreach (var fault in _faultingPaths)
                if (body.Contains("\"Path\":\"" + fault.Key + "\""))
                    return fault.Value;

            return null;
        }

        // The per-path errors of a commands ack: the scripted refusals of the paths the request carries.
        private string RegistrationErrorsFor(string op, string body)
        {
            if (op != "commands" || _registrationErrors.IsEmpty || string.IsNullOrEmpty(body))
                return "{}";

            var errors = new Dictionary<string, string>(StringComparer.Ordinal);

            using (var document = JsonDocument.Parse(body))
                foreach (var element in document.RootElement.EnumerateArray())
                    if (element.TryGetProperty("Path", out var path) && _registrationErrors.TryGetValue(path.GetString() ?? string.Empty, out var error))
                        errors[path.GetString()] = error;

            return JsonSerializer.Serialize(errors);
        }

        /// <summary>
        /// Accepts this many more <c>list</c> frames, then answers every later one with
        /// <paramref name="status"/>, or with nothing at all when the status is 0. A negative
        /// number lifts the limit.
        /// </summary>
        public void FailListFramesAfter(int accepted, int status)
        {
            lock (_script)
            {
                _listFailStatus = status;
                _listFramesBeforeFailure = accepted;
            }
        }

        /// <summary>
        /// The next <paramref name="frames"/> <c>list</c> frames that carry a value of <paramref name="path"/> (the
        /// sensor's own path, after the computer and module the collector puts ahead of it) are stored (recorded
        /// as accepted when they arrive) and their acks are held back until <see cref="ReleaseHeldAcks"/>: the moment
        /// between a server storing a frame and the collector reading its ack, kept open for as long as a test needs.
        /// </summary>
        public void HoldAcksOfListFramesCarrying(string path, int frames)
        {
            lock (_script)
            {
                _holdAckPath = path;
                _acksToHold = frames;
            }
        }

        private readonly ConcurrentQueue<KeyValuePair<WebSocket, string>> _heldAcks = new ConcurrentQueue<KeyValuePair<WebSocket, string>>();

        /// <summary>The acks held back by <see cref="HoldAcksOfListFramesCarrying"/> and not yet released.</summary>
        public int HeldAcks => _heldAcks.Count;

        /// <summary>Writes the held acks, in order; an ack whose session has ended is lost, as it would be.</summary>
        public void ReleaseHeldAcks()
        {
            while (_heldAcks.TryDequeue(out var held))
            {
                try { SendAsync(held.Key, held.Value).GetAwaiter().GetResult(); }
                catch (Exception) { }
            }
        }

        /// <summary>The next <paramref name="requests"/> requests are recorded and get no ack.</summary>
        public void StaySilentFor(int requests)
        {
            lock (_script)
                _silentRequests = requests;
        }

        /// <summary>
        /// The next <paramref name="frames"/> <c>list</c> frames that contain <paramref name="text"/> are recorded and get no
        /// ack (#2013); 0 lifts it.
        /// </summary>
        public void StaySilentOnListContaining(string text, int frames)
        {
            lock (_script)
            {
                _silentListText = text;
                _silentListFrames = frames;
            }
        }

        /// <summary>
        /// Closes every open session from the server's side with this close code, as a server
        /// that shuts down does, and leaves the answer to the collector.
        /// </summary>
        public void CloseSessions(int code)
        {
            foreach (var session in _open.ToArray())
            {
                try { session.Value.CloseOutputAsync((WebSocketCloseStatus)code, string.Empty, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// Sends this frame, as it is, to every open session that has had its hello: a push from
        /// the server. Returns how many sessions it went to.
        /// </summary>
        public int Push(string frame)
        {
            var sent = 0;

            foreach (var session in _greeted.ToArray())
            {
                try
                {
                    SendAsync(session.Value, frame).GetAwaiter().GetResult();
                    sent++;
                }
                catch (Exception) { }
            }

            return sent;
        }

        /// <summary>Pushes one server directive (#1660 step 5): <c>{"op":"directive","body":"..."}</c>.</summary>
        public int PushDirective(string directive) => Push($"{{\"op\":\"directive\",\"body\":{JsonSerializer.Serialize(directive)}}}");

        /// <summary>Heartbeats are recorded and not answered: to the collector the server has gone quiet.</summary>
        public void StopAnsweringPings() => Volatile.Write(ref _answerPings, 0);

        public void AnswerPings() => Volatile.Write(ref _answerPings, 1);

        /// <summary>Ends every open session without a close handshake, as a lost connection does.</summary>
        public void DropSessions()
        {
            foreach (var session in _open.ToArray())
            {
                try { session.Value.Abort(); }
                catch (Exception) { }

                // Aborting the WebSocket alone leaves the TCP connection open under the managed HttpListener of
                // .NET on Linux and macOS (http.sys on Windows closes it): the collector would see nothing until its
                // heartbeat gave the session up. Aborting the response closes the connection on every platform.
                if (_openContexts.TryGetValue(session.Key, out var context))
                    DropConnection(context);
            }
        }

        private static void DropConnection(HttpListenerContext context)
        {
            try { context.Response.Abort(); }
            catch (Exception) { }
        }

        // --- what the collector did ---

        /// <summary>Upgrades accepted so far.</summary>
        public int Sessions => Volatile.Read(ref _sessions);

        public int RefusedUpgrades => Volatile.Read(ref _refused);

        public int Pings => Volatile.Read(ref _pings);

        /// <summary>Every request frame received, in order of arrival.</summary>
        public IReadOnlyList<SessionRequest> Requests => _requests.ToArray();

        /// <summary>The requests that were acknowledged with a 2xx status.</summary>
        public IEnumerable<SessionRequest> Accepted => Requests.Where(r => r.AckStatus >= 200 && r.AckStatus < 300);

        /// <summary>Every request that was not a WebSocket upgrade, as "METHOD path".</summary>
        public IReadOnlyList<string> HttpRequests => _httpRequests.ToArray();

        /// <summary>The close codes the collector sent, in order.</summary>
        public IReadOnlyList<int> Closes => _closes.ToArray();

        /// <summary>The request headers of the last upgrade, by case-insensitive name.</summary>
        public Dictionary<string, string> UpgradeHeaders => Volatile.Read(ref _upgradeHeaders);

        /// <summary>The elements of the accepted frames of <paramref name="op"/>, each as the JSON the collector sent.</summary>
        public List<string> AcceptedElements(string op)
        {
            var elements = new List<string>();

            foreach (var request in Accepted.Where(r => r.Op == op))
                using (var document = JsonDocument.Parse(request.Body))
                    elements.AddRange(document.RootElement.EnumerateArray().Select(e => e.GetRawText()));

            return elements;
        }


        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;

                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private async Task HandleAsync(HttpListenerContext context)
        {
            try
            {
                if (!context.Request.IsWebSocketRequest)
                {
                    _httpRequests.Enqueue($"{context.Request.HttpMethod} {context.Request.Url?.AbsolutePath}");
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    return;
                }

                var refuse = Volatile.Read(ref _refuseStatus);

                if (refuse != 0)
                {
                    Interlocked.Increment(ref _refused);
                    context.Response.StatusCode = refuse;
                    context.Response.Close();
                    return;
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var name in context.Request.Headers.AllKeys)
                    headers[name] = context.Request.Headers[name];

                // A file connection (#1884) asks for its own subprotocol.
                if (IsFileUpgrade(context))
                {
                    await HandleFileUpgradeAsync(context, headers).ConfigureAwait(false);
                    return;
                }

                // A table connection (#1845) asks for its own subprotocol.
                if (IsTableUpgrade(context))
                {
                    await HandleTableUpgradeAsync(context, headers).ConfigureAwait(false);
                    return;
                }

                Volatile.Write(ref _upgradeHeaders, headers);

                var upgraded = await context.AcceptWebSocketAsync(Subprotocol).ConfigureAwait(false);

                await ServeAsync(upgraded.WebSocket, context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A session that ends badly is part of what the tests script.
            }
        }

        private async Task ServeAsync(WebSocket socket, HttpListenerContext context)
        {
            var index = Interlocked.Increment(ref _sessions);
            var sessionId = Guid.NewGuid().ToString("N");
            _openContexts[index] = context;
            _open[index] = socket;
            _liveSessions[sessionId] = index;
            _sessionIds.Enqueue(sessionId);

            try
            {
                var idField = SendSessionId ? $",\"sessionId\":\"{sessionId}\"" : string.Empty;

                await SendAsync(socket, $"{{\"op\":\"hello\",\"body\":{{\"maxFrameBytes\":{MaxFrameBytes},\"heartbeatSeconds\":{HeartbeatSeconds}{idField}}}}}").ConfigureAwait(false);

                _greeted[index] = socket;

                var buffer = new ArraySegment<byte>(new byte[64 * 1024]);

                while (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseSent)
                {
                    string text;

                    using (var message = new MemoryStream())
                    {
                        WebSocketReceiveResult result;

                        do
                        {
                            result = await socket.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);

                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                _closes.Enqueue((int)(result.CloseStatus ?? 0));

                                try { SessionCloseReceived?.Invoke(); }
                                catch (Exception) { }

                                // Nothing to answer when the close is itself the answer to
                                // CloseSessions.
                                if (socket.State == WebSocketState.CloseReceived)
                                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).ConfigureAwait(false);

                                return;
                            }

                            message.Write(buffer.Array, 0, result.Count);
                        }
                        while (!result.EndOfMessage);

                        text = Encoding.UTF8.GetString(message.ToArray());
                    }

                    await AnswerAsync(socket, index, text).ConfigureAwait(false);
                }
            }
            finally
            {
                _greeted.TryRemove(index, out _);
                _open.TryRemove(index, out _);
                _openContexts.TryRemove(index, out _);
                _liveSessions.TryRemove(sessionId, out _);
                socket.Dispose();

                // As the server does: a table connection lives as long as its session.
                CloseTableConnectionOf(sessionId);
                CloseFileConnectionOf(sessionId);
            }
        }

        private async Task AnswerAsync(WebSocket socket, int session, string text)
        {
            string op;
            long? id = null;
            string body = null;

            using (var document = JsonDocument.Parse(text))
            {
                var root = document.RootElement;

                op = root.TryGetProperty("op", out var opElement) ? opElement.GetString() : null;

                if (root.TryGetProperty("id", out var idElement) && idElement.TryGetInt64(out var parsed))
                    id = parsed;

                if (root.TryGetProperty("body", out var bodyElement))
                    body = bodyElement.GetRawText();
            }

            if (op == "ping")
            {
                Interlocked.Increment(ref _pings);

                if (Volatile.Read(ref _answerPings) == 1)
                    await SendAsync(socket, "{\"op\":\"pong\"}").ConfigureAwait(false);

                return;
            }

            if (!id.HasValue)
                return;

            var status = ScriptedForText(op, text, out var ackBody) ?? FaultFor(op, body) ?? (_ackStatus.TryGetValue(op ?? string.Empty, out var scripted) ? scripted : 200);
            var hold = false;

            lock (_script)
            {
                if (op == "list" && _acksToHold > 0 && body != null && body.Contains("/" + _holdAckPath + "\""))
                {
                    _acksToHold--;
                    hold = true;
                }
                else if (_silentRequests > 0)
                {
                    _silentRequests--;
                    status = 0;
                }
                else if (op == "list" && _silentListFrames > 0 && text.Contains(_silentListText))
                {
                    _silentListFrames--;
                    status = 0;
                }
                else if (op == "list" && _listFramesBeforeFailure >= 0)
                {
                    if (_listFramesBeforeFailure == 0)
                        status = _listFailStatus;
                    else
                        _listFramesBeforeFailure--;
                }
            }

            if (status == 0)
            {
                _requests.Enqueue(new SessionRequest(session, id.Value, op, body, text, 0));
                return;
            }

            if (hold)
            {
                // Stored now; the ack waits for the test.
                _requests.Enqueue(new SessionRequest(session, id.Value, op, body, text, status));
                _heldAcks.Enqueue(new KeyValuePair<WebSocket, string>(socket, $"{{\"ack\":{id.Value},\"status\":{status},\"body\":{{}}}}"));
                return;
            }

            // Recorded with its status only once the ack is written: a test that sees a request
            // as accepted and then cuts the session must not race the ack it is counting on.
            try
            {
                await SendAsync(socket, status >= 200 && status < 300
                    ? $"{{\"ack\":{id.Value},\"status\":{status},\"body\":{ackBody ?? RegistrationErrorsFor(op, body)}}}"
                    : $"{{\"ack\":{id.Value},\"status\":{status},\"error\":\"scripted refusal\"}}").ConfigureAwait(false);
            }
            catch (Exception)
            {
                _requests.Enqueue(new SessionRequest(session, id.Value, op, body, text, 0));
                throw;
            }

            _requests.Enqueue(new SessionRequest(session, id.Value, op, body, text, status));
        }

        private async Task SendAsync(WebSocket socket, string text)
        {
            await _sendLock.WaitAsync(_stop.Token).ConfigureAwait(false);

            try
            {
                await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private static int GetFreeTcpPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public void Dispose()
        {
            _stop.Cancel();
            DropSessions();

            try { _listener.Stop(); } catch (Exception) { }
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }

            _listener.Close();
            _stop.Dispose();
        }


        public sealed class SessionRequest
        {
            public SessionRequest(int session, long id, string op, string body, string frame, int ackStatus)
            {
                Session = session;
                Id = id;
                Op = op;
                Body = body;
                Frame = frame;
                AckStatus = ackStatus;
            }

            /// <summary>Which session carried it: 1 for the first accepted upgrade.</summary>
            public int Session { get; }

            public long Id { get; }

            public string Op { get; }

            /// <summary>The JSON of <c>body</c>, exactly as the collector wrote it.</summary>
            public string Body { get; }

            /// <summary>The whole frame text.</summary>
            public string Frame { get; }

            /// <summary>The status it was acknowledged with; 0 when it got no ack.</summary>
            public int AckStatus { get; }
        }
    }
}
