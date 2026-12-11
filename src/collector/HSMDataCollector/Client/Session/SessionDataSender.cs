using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client.HttpsClient;
using HSMDataCollector.Core;
using HSMDataCollector.Extensions;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;

namespace HSMDataCollector.Client.Session
{
    /// <summary>
    /// The collector session as the transport of the managed collector (epic #1660 step 3,
    /// ADR-0017): value batches and registrations travel as frames on one WebSocket and are
    /// confirmed by acks. Chosen by <see cref="CollectorOptions.Transport"/>.
    ///
    /// A collector on a session sends nothing over the HTTP routes, and there is no fallback
    /// to them: while no session is up a send fails, and the queue keeps the package, as it
    /// does when the server is unreachable.
    ///
    /// The body of a frame is the JSON the HTTP route of the same name takes, byte for byte:
    /// every element is written by the serializer of the HTTP client.
    /// </summary>
    internal sealed partial class SessionDataSender : IDataSender, ICancelableDataSender, IErrorReportingSender, ICollectorTransport
    {
        // What the close handshake of a graceful stop may take, so that the server sees a
        // normal closure. A terminal stop does not wait.
        private static readonly TimeSpan CloseLinger = TimeSpan.FromSeconds(1);

        private readonly SessionConnection _connection;
        private readonly ICollectorLogger _logger;
        private readonly TimeSpan _requestTimeout;
        private readonly string _unavailable;

        private Action<string> _errorSink;
        private int _disposed;

        internal SessionDataSender(CollectorOptions options, ICollectorLogger logger)
        {
            _logger = logger;
            _requestTimeout = options.RequestTimeout;

            Directives = new ServerDirectives(logger);
            Url = BuildUrl(options);

            var headers = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Key", options.AccessKey),
                new KeyValuePair<string, string>(SessionProtocol.CollectorKindHeader, SessionProtocol.CollectorKind),
                new KeyValuePair<string, string>(SessionProtocol.CollectorVersionHeader, DataCollectorExtensions.Version.ToString(3)),
            };

            // As over HTTP, where a null client name sends no header value.
            if (!string.IsNullOrEmpty(options.ClientName))
                headers.Add(new KeyValuePair<string, string>("ClientName", options.ClientName));

            headers.AddRange(options.ExtraRequestHeaders);

            _unavailable = FindWhySessionCannotExist(options, Url);
            _connection = new SessionConnection(Url, headers, options.AllowUntrustedServerCertificate, logger, ReportError, Directives, options.SessionTimings);
            _sessionTimings = options.SessionTimings;
        }

        /// <summary>The session endpoint: ws:// or wss://host[:port]/api/sensors/session.</summary>
        internal Uri Url { get; }

        internal SessionConnection Connection => _connection;

        /// <summary>The directives the server pushes on the session (#1660 step 5) arrive here.</summary>
        internal ServerDirectives Directives { get; }


        // The HTTP client's address rule (https unless plaintext is allowed and asked for),
        // with the WebSocket scheme of the same security.
        private static Uri BuildUrl(CollectorOptions options)
        {
            var address = new Endpoints(options).ConnectionAddress.TrimEnd('/') + SessionProtocol.EndpointSuffix;
            var builder = new UriBuilder(address);

            builder.Scheme = string.Equals(builder.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ? "ws" : "wss";

            return builder.Uri;
        }

        /// <summary>
        /// Why a session cannot exist for these options on this host, or null when it can. The
        /// default transport (ADR-0019) is HTTP where this is not null.
        /// </summary>
        internal static string FindWhySessionCannotExist(CollectorOptions options) => FindWhySessionCannotExist(options, BuildUrl(options));

        // A setting the session cannot honour, or a host it cannot exist on. Null when it can.
        private static string FindWhySessionCannotExist(CollectorOptions options, Uri url)
        {
#if !NET6_0_OR_GREATER
            // ClientWebSocket has no per-connection certificate callback on .NET Framework, and
            // the process-wide one is not the collector's to change. A plaintext session has no
            // certificate to check, so the setting does not stand in its way.
            if (options.AllowUntrustedServerCertificate && string.Equals(url.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
                return "AllowUntrustedServerCertificate cannot be honoured for a collector session on .NET Framework";
#endif
            try
            {
                using (new ClientWebSocket()) { }
            }
            catch (PlatformNotSupportedException ex)
            {
                return $"this operating system has no WebSocket client ({ex.Message})";
            }

            return null;
        }


        /// <summary>
        /// Starts connecting in the background; never waits for the session and never throws.
        /// When a session cannot exist on this host, every Start says why and nothing is
        /// started: the collector does not switch to HTTP by itself.
        /// </summary>
        public void Start()
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                // Only the collector that created this sender starts it, and a collector that
                // was disposed is never started again, so the one way here is a host that
                // disposed the sender itself (it is public as CollectorOptions.DataSender) and
                // then started its collector. A collector built from the same options after
                // the owner was disposed does not come here: it never starts a sender it does
                // not own, and its queues report the missing session (TransportReportsElsewhere).
                // Said out loud: a disposed HTTP client fails every send, this would send nothing.
                _logger?.Error("The collector session transport was disposed and cannot be started again: nothing is delivered. Create the collector from new CollectorOptions.");
                return;
            }

            if (_unavailable != null)
            {
                // On every Start, not once per sender: a host that stops and starts its
                // collector again must be told again why nothing is delivered. The channel is
                // the collector's deduplicated one: a repeat inside its window is counted and
                // written when the window ends, so restarts in a loop do not flood the log.
                ReportError($"The collector session transport is unavailable: {_unavailable}. Nothing is delivered until the transport setting or that setting is changed.");

                return;
            }

            _connection.Start();

            // The table connection, when a table sensor has made one; one made later starts on its own (Tables).
            lock (_tablesGate)
            {
                _started = true;
                _tables?.Start();
            }
        }

        public async Task StopAsync(bool terminal)
        {
            // The file connection is closed by the large file uploader's stop, before this; one still open is dropped.
            Volatile.Read(ref _files)?.Abort("the collector stopped");

            // The table connection closes before the session: the server closes it with its session anyway, and a block
            // it is storing is answered first.
            try
            {
                TableConnection tables;

                lock (_tablesGate)
                {
                    _started = false;
                    tables = _tables;
                }

                if (tables != null)
                    await tables.StopAsync(terminal ? TimeSpan.Zero : CloseLinger).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Error($"Closing the table connection failed: {ex.Message}");
            }

            try
            {
                await _connection.StopAsync(terminal ? TimeSpan.Zero : CloseLinger).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.Error($"Closing the collector session failed: {ex.Message}");
            }
        }

        public Task WaitForConnectionAsync(CancellationToken token) => _connection.WaitUntilUpAsync(token);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            TableConnection tables;

            lock (_tablesGate)
            {
                _started = false;
                tables = _tables;
            }

            tables?.Dispose();
            Volatile.Read(ref _files)?.Dispose();
            _connection.Dispose();
        }

        public void CancelPendingRequests() => _connection.CancelPendingRequests();

        public void RouteErrorsTo(Action<string> sink) => Volatile.Write(ref _errorSink, sink);

        private void ReportError(string message)
        {
            var sink = Volatile.Read(ref _errorSink);

            if (sink != null)
                sink(message);
            else
                _logger?.Error(message);
        }


        public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
            SendAsync(SessionProtocol.OpList, items, isRegistration: false, token);

        public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
            SendAsync(SessionProtocol.OpList, items, isRegistration: false, token);

        public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) =>
            SendAsync(SessionProtocol.OpCommands, commands, isRegistration: true, token);

        /// <summary>
        /// A file value is one element of a <c>list</c> frame (#1660 step 2b): the <c>/list</c> batch
        /// takes a file value as it takes any other, and that is how the native collector sends its
        /// file values. A file whose element does not fit a frame is dropped, reported and counted,
        /// like any value larger than a frame.
        /// </summary>
        public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token)
        {
            // Larger than a quarter of the session frame (what fits a frame whatever the bytes are): on the file connection,
            // as a large file value that is not secure, when this session has one (ADR-0022 point 21). Otherwise as today.
            var router = Volatile.Read(ref _fileRouter);
            var frame = _connection.MaxFrameBytes;

            if (router != null && frame > 0 && file?.Value != null && file.Value.Count > frame / 4 && TryRoute(router, file))
                return new ValueTask<PackageSendingInfo>(PackageSendingInfo.Answered(0, 200, null, 0));

            return SendAsync<SensorValueBase>(SessionProtocol.OpList, new SensorValueBase[] { file }, isRegistration: false, token);
        }

        private Func<FileSensorValue, bool> _fileRouter;

        // The route never throws into the file queue: a fault sends the value the ordinary way, said once.
        private bool TryRoute(Func<FileSensorValue, bool> router, FileSensorValue file)
        {
            try
            {
                return router(file);
            }
            catch (Exception ex)
            {
                ReportError($"A file value of {file.Path} could not be handed to the file connection ({ex.Message}); it is sent the ordinary way.");
                return false;
            }
        }

        /// <summary>Takes a file value above the threshold for the file connection; false sends it the ordinary way.</summary>
        internal Func<FileSensorValue, bool> FileRouter
        {
            set => Volatile.Write(ref _fileRouter, value);
        }

        /// <summary>
        /// Whether a session can be opened. With one up the answer is yes; otherwise a session is
        /// opened and closed just for the question. It does not go to the HTTP test route.
        /// </summary>
        public async ValueTask<ConnectionResult> TestConnectionAsync()
        {
            if (_unavailable != null)
                return new ConnectionResult(null, _unavailable);

            if (_connection.IsUp)
                return ConnectionResult.Ok;

            return await _connection.ProbeAsync().ConfigureAwait(false);
        }


        // One package as frames. A package that does not fit one frame is split, and every frame
        // is acknowledged on its own. The rule for the result is the HTTP rule: 2xx is delivered;
        // a registration answered 4xx is final; anything else, or no ack, sends what is not yet
        // settled back to the queue.
        private async ValueTask<PackageSendingInfo> SendAsync<T>(string op, IEnumerable<T> items, bool isRegistration, CancellationToken token)
        {
            var room = _connection.MaxBodyBytes;

            if (room == 0)
                return PackageSendingInfo.NotSent(_connection.DownReason);

            var elements = new List<string>();
            var paths = new List<string>();
            string logFolderPath = null;
            Dictionary<string, string> pathErrors = null;

            foreach (var item in items)
            {
                elements.Add(HttpRequest<T>.SerializeElement(item));
                paths.Add(PathOf(item));

                if (item is LogFolderRequest report)
                    logFolderPath = report.Path;
            }

            // What is done with, by position in the package: acknowledged, refused for good, or
            // dropped and counted. On a failure the queue takes back only the rest.
            var settled = new bool[elements.Count];
            var unsendable = new bool[elements.Count];
            double contentSize = 0;
            var dropped = 0;
            var unsendableCount = 0;
            var index = 0;

            while (index < elements.Count)
            {
                var frameStart = index;
                var body = new StringBuilder("[");
                var bodyBytes = 2; // the brackets
                var count = 0;

                while (index < elements.Count)
                {
                    var element = elements[index];
                    var bytes = Encoding.UTF8.GetByteCount(element);

                    // An element that cannot fit a frame on its own has no way to the server.
                    // Sent, it would close the session, come back with the package and block
                    // everything behind it, so it leaves here, loudly.
                    if (bytes + 2 > room)
                    {
                        if (isRegistration)
                        {
                            ReportError($"The registration of {paths[index]} was not sent: its {bytes} bytes are larger than a collector session frame ({room} bytes).");
                        }
                        else
                        {
                            ReportError($"Dropped a value of {paths[index]}: its {bytes} bytes are larger than a collector session frame ({room} bytes).");
                            dropped++;
                        }

                        settled[index] = true;
                        unsendable[index] = true;
                        unsendableCount++;
                        index++;
                        continue;
                    }

                    if (bodyBytes + bytes + (count == 0 ? 0 : 1) > room)
                        break;

                    if (count != 0)
                    {
                        body.Append(',');
                        bodyBytes++;
                    }

                    body.Append(element);
                    bodyBytes += bytes;
                    count++;
                    index++;
                }

                if (count == 0)
                    continue;

                body.Append(']');
                contentSize += body.Length;

                SessionAck ack;

                try
                {
                    ack = await _connection.RequestAsync(op, body.ToString(), _requestTimeout, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested && (frameStart > 0 || unsendableCount > 0))
                {
                    // Cancelled part of the way through a package (a stop). The exception would
                    // send the whole package back, and what was delivered before this frame would
                    // go twice; said as a failed send, the queue takes back only the rest.
                    return PackageSendingInfo.NotSent("cancelled", settled, dropped);
                }

                if (ack.IsSuccess)
                {
                    if (isRegistration)
                    {
                        // Of the last frame only: the one who reads them (LogFolderReporter) sends one command, one frame.
                        pathErrors = ReadRegistrationErrors(ack.Body, logFolderPath);
                        NoteRegistrations(paths, unsendable, frameStart, index, pathErrors);
                    }

                    MarkSettled(settled, frameStart, index);
                    continue;
                }

                var error = ack.Acked
                    ? $"Code: {ack.Status}. {ack.Error}".TrimEnd()
                    : ack.Error;

                // A registration answered 4xx is refused for good (#1659 A2).
                if (isRegistration && ack.Acked && ack.Status >= 400 && ack.Status < 500)
                {
                    for (var position = frameStart; position < index; position++)
                        if (!unsendable[position])
                            _registrations[paths[position]] = false;

                    // The whole package was this one frame: its status is the package's, and the
                    // queue reports the refusal and drops the package, as it does over HTTP.
                    if (frameStart == 0 && index >= elements.Count && unsendableCount == 0)
                        return PackageSendingInfo.Answered(contentSize, ack.Status, error, dropped);

                    // One frame of several: said here, because the queue only hears about the
                    // package as a whole, and the frames after this one still go.
                    ReportError($"The server rejected {count} command(s) with status {ack.Status}; not sent again. {ack.Error}".TrimEnd());
                    MarkSettled(settled, frameStart, index);
                    continue;
                }

                // This frame and what follows it go back to the queue; what is settled does not.
                return ack.Acked
                    ? PackageSendingInfo.Failed(contentSize, ack.Status, error, settled, dropped)
                    : PackageSendingInfo.NotSent(error, settled, dropped);
            }

            return PackageSendingInfo.Answered(contentSize, 200, null, dropped).WithPathErrors(pathErrors);
        }

        private static void MarkSettled(bool[] settled, int from, int to)
        {
            for (var position = from; position < to; position++)
                settled[position] = true;
        }

        private static string PathOf<T>(T item)
        {
            switch (item)
            {
                case SensorValueBase value:
                    return value.Path;
                case CommandRequestBase command:
                    return command.Path;
                default:
                    return "?";
            }
        }

        // How the registrations of sensors stand on this session's server, by path: true acknowledged without an error,
        // false refused. A file value sent on the file connection waits for its sensor's (#1888, amendment, decision 7).
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _registrations =
            new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        internal bool? RegistrationOf(string path) => path != null && _registrations.TryGetValue(path, out var accepted) ? accepted : (bool?)null;

        private void NoteRegistrations(List<string> paths, bool[] unsendable, int from, int to, Dictionary<string, string> errors)
        {
            for (var position = from; position < to; position++)
                if (!unsendable[position])
                    _registrations[paths[position]] = errors == null || !errors.ContainsKey(paths[position]);
        }

        // A success ack of a commands frame carries the per-path errors of the route: a
        // registration the server took but could not apply as asked. Each is logged, but for the one of
        // the log folder report at logFolderPath, which LogFolderReporter says (#2118).
        private Dictionary<string, string> ReadRegistrationErrors(string body, string logFolderPath)
        {
            if (string.IsNullOrEmpty(body))
                return null;

            try
            {
                var errors = JsonSerializer.Deserialize<Dictionary<string, string>>(body);

                if (errors == null)
                    return null;

                foreach (var error in errors)
                    if (error.Key != logFolderPath)
                        _logger?.Error($"Command request for {error.Key} has been faulted. {error.Value}.");

                return errors;
            }
            catch (JsonException)
            {
                _logger?.Debug("The body of a commands ack is not a path-to-error dictionary.");
                return null;
            }
        }
    }
}
