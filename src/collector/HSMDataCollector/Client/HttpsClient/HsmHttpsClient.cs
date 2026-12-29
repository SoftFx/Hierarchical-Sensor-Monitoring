using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client.HttpsClient;
using HSMDataCollector.Core;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorValueRequests;


namespace HSMDataCollector.Client
{
    internal sealed class HsmHttpsClient : IDataSender, ICancelableDataSender, IErrorReportingSender, IStopDrainSender, IDisposable
    {
        private const string HeaderClientName = "ClientName";
        private const string HeaderAccessKey = "Key";

        private readonly object _tokenSourceLock = new object();
        private CancellationTokenSource _tokenSource = new CancellationTokenSource();

        private readonly CommandHandler _commandsHandler;
        private readonly DataHandlers _dataHandler;
        private readonly DataHandlers _priorityDataHandler;
        private readonly DataHandlers _fileHandler;

        private readonly ICollectorLogger _logger;
        private readonly Endpoints _endpoints;
        private readonly HttpClient _client;
        private int _disposed;

        // Where a failed send is reported. The logger until the collector that owns this client
        // routes it to its deduplicator (RouteErrorsTo); a client used on its own keeps the logger.
        private Action<string> _errorSink;

        // Bounded connection lifetime forces periodic DNS re-resolution (#1102-E4): without it a
        // busy keep-alive connection sticks to a stale IP indefinitely (e.g. after an LB move).
        private static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);

        // The host's headers for value requests (CollectorOptions.ExtraRequestHeaders), copied
        // once: the options object stays the host's to change.
        private readonly KeyValuePair<string, string>[] _extraRequestHeaders;

        /// <summary>The directives the server attached to its answers (#1198, #1659 B1).</summary>
        internal ServerDirectives Directives { get; }

        internal HsmHttpsClient(CollectorOptions options, ICollectorLogger logger)
        {
            _endpoints = new Endpoints(options);
            _logger = logger;
            _extraRequestHeaders = new List<KeyValuePair<string, string>>(options.ExtraRequestHeaders).ToArray();
            Directives = new ServerDirectives(logger);

#if NET6_0_OR_GREATER
            var httpHandler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = ConnectionLifetime,
            };

            if (options.AllowUntrustedServerCertificate)
                httpHandler.SslOptions.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => true;
#else
            var httpHandler = new HttpClientHandler();

            if (options.AllowUntrustedServerCertificate)
                httpHandler.ServerCertificateCustomValidationCallback = (message, certificate2, arg3, arg4) => true;

            try
            {
                // .NET Framework has no PooledConnectionLifetime; the ServicePoint lease is the
                // equivalent knob for the collector endpoint.
                System.Net.ServicePointManager.FindServicePoint(new Uri(_endpoints.ConnectionAddress)).ConnectionLeaseTimeout =
                    (int)ConnectionLifetime.TotalMilliseconds;
            }
            catch (Exception ex)
            {
                _logger?.Error($"Failed to bound the connection lease for '{Endpoints.ConnectionAddressForLog(options)}': {ex}");
            }
#endif

            _client = new HttpClient(httpHandler);
            _client.Timeout = options.RequestTimeout;

            _client.DefaultRequestHeaders.Add(HeaderClientName, options.ClientName);
            _client.DefaultRequestHeaders.Add(HeaderAccessKey, options.AccessKey);

            _commandsHandler = new CommandHandler(this, _endpoints, _logger);
            _dataHandler     = new DataHandlers(this, _endpoints, _logger);
            _priorityDataHandler = new DataHandlers(this, _endpoints, _logger);
            _fileHandler = new DataHandlers(this, _endpoints, _logger);

            StopDrain = new SingleAttemptSender(this);
        }

        /// <summary>
        /// This client for the stop drain (#1747): the value handlers do not repeat a failed
        /// request inside the send. Stateless, so it is safe to use while another collector
        /// that shares this client keeps sending through the client itself.
        /// </summary>
        public IDataSender StopDrain { get; }

        private sealed class SingleAttemptSender : IDataSender
        {
            private readonly HsmHttpsClient _client;

            internal SingleAttemptSender(HsmHttpsClient client) => _client = client;

            public ValueTask<ConnectionResult> TestConnectionAsync() => _client.TestConnectionAsync();

            public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
                _client._dataHandler.SendAsync(items, token, singleAttempt: true);

            public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token) =>
                _client._priorityDataHandler.SendAsync(items, token, singleAttempt: true);

            // A command send is one attempt already (#1659 A3).
            public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token) =>
                _client.SendCommandAsync(commands, token);

            public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token) =>
                _client._fileHandler.SendAsync(file, token, singleAttempt: true);

            // The client is disposed by whoever owns it, never through this view.
            public void Dispose() { }
        }


        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            CancellationTokenSource tokenSourceToDispose;

            lock (_tokenSourceLock)
                tokenSourceToDispose = _tokenSource;

            tokenSourceToDispose.Cancel();

            _commandsHandler.Dispose();
            _dataHandler.Dispose();
            _priorityDataHandler.Dispose();
            _fileHandler.Dispose();

            tokenSourceToDispose.Dispose();
            _client.Dispose();
        }

        /// <summary>
        /// Abort all in-flight HTTP requests by cancelling the shared client-wide token and
        /// installing a fresh source so subsequent <see cref="SendRequestAsync"/> calls (e.g. a
        /// graceful Stop's bounded flush) can still proceed against the same <see cref="HttpClient"/>.
        ///
        /// Note: the previous implementation disposed <see cref="_client"/> here, which converted a
        /// `Dispose()` racing a concurrent graceful `Stop()` into silent data loss — every
        /// remaining send in the flush threw <see cref="ObjectDisposedException"/>, got re-enqueued
        /// then discarded by `ClearQueue`. Client disposal is owned by <see cref="Dispose"/>.
        /// </summary>
        public void CancelPendingRequests()
        {
            CancellationTokenSource tokenSourceToCancel;

            lock (_tokenSourceLock)
            {
                if (Volatile.Read(ref _disposed) == 1)
                    return;

                tokenSourceToCancel = _tokenSource;
                _tokenSource = new CancellationTokenSource();
            }

            // Do NOT dispose tokenSourceToCancel here: in-flight SendRequestAsync calls captured
            // its Token into linked CTSes outside the lock, and disposing the upstream while those
            // linked sources are alive can throw ObjectDisposedException from cancellation
            // callbacks. The CTS is unreferenced after this method returns and the GC will reclaim
            // it once the in-flight requests fall away. Total leak across the collector lifetime
            // is bounded by the number of CancelPendingRequests calls (typically one, at dispose).
            tokenSourceToCancel.Cancel();
        }

        public void RouteErrorsTo(Action<string> sink) => Volatile.Write(ref _errorSink, sink);

        internal void ReportError(string message)
        {
            var sink = Volatile.Read(ref _errorSink);

            if (sink != null)
                sink(message);
            else
                _logger?.Error(message);
        }

        public ValueTask<PackageSendingInfo> SendCommandAsync(IEnumerable<CommandRequestBase> commands, CancellationToken token)
        {
            return _commandsHandler.SendAsync(commands, token);
        }

        public ValueTask<PackageSendingInfo> SendDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
        {
            return _dataHandler.SendAsync(items, token);
        }

        public ValueTask<PackageSendingInfo> SendPriorityDataAsync(IEnumerable<SensorValueBase> items, CancellationToken token)
        {
            return _priorityDataHandler.SendAsync(items, token);
        }

        public ValueTask<PackageSendingInfo> SendFileAsync(FileSensorValue file, CancellationToken token)
        {
            return _fileHandler.SendAsync(file, token);
        }

        /// <summary>
        /// Posts one request. <paramref name="carriesValues"/> marks a request with sensor values:
        /// it carries the host's extra headers, and the directives of its answer are read. A
        /// registration does neither, as in the native collector.
        /// </summary>
        internal async ValueTask<HttpResponseMessage> SendRequestAsync(string uri, HttpContent stringContent, CancellationToken token, bool carriesValues = false)
        {
            // From here on it is the HTTP client's, which does not say whether a cancelled request has left.
            if (token.IsCancellationRequested)
                throw new SendNotStartedException(token);

            CancellationToken pendingRequestsToken;

            lock (_tokenSourceLock)
            {
                // Surface dispose as a clean OperationCanceledException to callers instead of
                // letting them observe a disposed _tokenSource and hit ObjectDisposedException
                // when reading .Token. Dispose is terminal so a send racing it cannot succeed
                // either way, but the cancellation shape is what the BaseHandlers retry pipeline
                // and the queue's OCE branches already understand.
                if (Volatile.Read(ref _disposed) == 1)
                    throw new OperationCanceledException();

                // Capture the CancellationToken (not just the source ref) under the lock so
                // CancelPendingRequests cannot swap _tokenSource out between us reading the
                // reference and us reading .Token. A request that observed the source moments
                // before a Cancel() call still ends up linked to the cancelled token — that is
                // intentional and matches the contract of "cancel all in-flight requests": we
                // cannot promise that a request which started while the cancel was racing us
                // survives the cancel. The narrower capture just keeps the race window to the
                // single field read.
                pendingRequestsToken = _tokenSource.Token;
            }

            using (var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token, pendingRequestsToken))
            {
                if (!carriesValues)
                    return await _client.PostAsync(uri, stringContent, linkedTokenSource.Token).ConfigureAwait(false);

                using (var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = stringContent })
                {
                    foreach (var header in _extraRequestHeaders)
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);

                    var response = await _client.SendAsync(request, linkedTokenSource.Token).ConfigureAwait(false);

                    ReadDirectives(response);

                    return response;
                }
            }
        }

        // Only an accepted request speaks for the server; the answer of a refused one, or of
        // something in front of the server, is not acted on.
        private void ReadDirectives(HttpResponseMessage response)
        {
            if (!response.IsSuccessStatusCode || !response.Headers.TryGetValues(ServerDirectives.HeaderName, out var directives))
                return;

            foreach (var directive in directives)
                Directives.Receive(directive);
        }


        public async ValueTask<ConnectionResult> TestConnectionAsync()
        {
            try
            {
                using (var connect = await _client.GetAsync(_endpoints.TestConnection, _tokenSource.Token).ConfigureAwait(false))
                {

                    if (connect.IsSuccessStatusCode)
                        return ConnectionResult.Ok;

                    var error = await connect.Content.ReadAsStringAsync().ConfigureAwait(false);

                    return new ConnectionResult(connect.StatusCode, $"{connect.ReasonPhrase} ({error})");
                }
            }
            catch (Exception ex)
            {
                return new ConnectionResult(null, ex.Message);
            }
        }

    }
}
