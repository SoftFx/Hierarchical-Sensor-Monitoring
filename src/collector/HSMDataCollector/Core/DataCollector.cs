using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.Client;
using HSMDataCollector.Client.Session;
using HSMDataCollector.DefaultSensors;
using HSMDataCollector.Extensions;
using HSMDataCollector.Logging;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMDataCollector.SyncQueue.Data;
using HSMDataCollector.Threading;
using HSMSensorDataObjects;


namespace HSMDataCollector.Core
{
    public enum CollectorStatus : byte
    {
        Starting = 0,
        Running,
        Stopping,
        Stopped,
        Disposed,
    }


    public sealed class DataCollector : IDataCollector, ICollectorRegistrationState, ILifecycleObservableCollector, ITableSensorCollector, ILargeFileCollector, ILogFolderCollector
    {
        private readonly LoggerManager _logger = new LoggerManager();

        private readonly SensorsStorage _sensorsStorage;
        private readonly CollectorOptions _options;
        private readonly IDataSender _dataSender;

        // Transport = Session was set explicitly next to a custom DataSender; said once per Start.
        private readonly bool _transportSettingIgnored;

        // Why the default transport is HTTP on this host instead of a session; said once per Start.
        private readonly string _httpByDefaultReason;

        // The transport this collector created, and so the one it starts and stops. A session
        // sender that came with the options belongs to the collector that created it: stopping
        // it here would end the session under that collector.
        private readonly ICollectorTransport _ownTransport;
        private readonly DataProcessor _dataProcessor;
        private readonly CollectorLifecycle _lifecycle = new CollectorLifecycle();
        private readonly ICollectorScheduler _scheduler;

        // Serializes lifecycle state transitions with their lifecycle event raise so that
        // concurrent Start/Stop/Dispose cannot reorder events (e.g. ToStopping before ToStarting).
        // Always acquired before any _lifecycle method that mutates state.
        private readonly object _opLock = new object();

        // Tracks the in-flight SensorStorage init/start phase so Stop/Dispose do not dispose
        // queues or sensors while Start() is still touching them.
        private Task _currentStartInitTask;

        // Tracks the in-flight processor StopAsync task so that a racing Dispose() can wait for it
        // instead of issuing a duplicate StopAsync (which would no-op against queues already in Stopping
        // and then fire ToStopped while the original Stop is still draining).
        private Task _currentProcessorStopTask;

        // Observer-pattern lifecycle listeners (portable alternative to the C# events). Guarded by
        // its own lock; notified from LogAndRaise alongside the events.
        private readonly object _listenersLock = new object();
        private readonly List<ILifecycleListener> _lifecycleListeners = new List<ILifecycleListener>();

        internal static bool IsWindowsOS { get; } = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        public IWindowsCollection Windows => _sensorsStorage.Windows;

        public IUnixCollection Unix => _sensorsStorage.Unix;


        public CollectorStatus Status => _lifecycle.Status;

        public bool IsAcceptingRegistrations => _lifecycle.CanRegisterSensors;

        public string ComputerName => _options?.ComputerName;

        public string Module => _options?.Module;


        /// <inheritdoc/>
        public bool ReportLogFolder(string folder) => ReportLogFolder(folder, null);

        /// <inheritdoc/>
        public bool ReportLogFolder(string folder, IEnumerable<HSMSensorDataObjects.SensorRequests.LogKindDeclaration> kinds)
        {
            try
            {
                return _dataProcessor.ReportLogFolder(folder, kinds, _options.Module);
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector could not report the log folder: {ex}");
                return false;
            }
        }


        // Raised by LogAndRaise under _opLock, together with the transition, so subscribers see the
        // events in transition order. The handler contract (do not block, do not wait for another
        // lifecycle operation) is documented on IDataCollector.

        /// <inheritdoc/>
        public event Action ToStarting;

        /// <inheritdoc/>
        public event Action ToRunning;

        /// <inheritdoc/>
        public event Action ToStopping;

        /// <inheritdoc/>
        public event Action ToStopped;


        [Obsolete]
        public event EventHandler ValuesQueueOverflow;


        public IEnumerable<ISensor> DefaultSensors => _sensorsStorage.Values;


        /// <summary>
        /// Creates new instance of <see cref="DataCollector"/> class, initializing main parameters
        /// </summary>
        /// <param name="options">Common options for datacollector</param>
        public DataCollector(CollectorOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();

            // A sender this collector creates is its own. One that came with the options may
            // belong to the host or to another collector built from the same options instance.
            IDataSender ownSender = null;

            if (options.DataSender == null)
            {
                var transport = options.Transport;

                // The default is a session (ADR-0019), except on a host where none can exist
                // (.NET Framework with AllowUntrustedServerCertificate, an OS without a WebSocket
                // client): there the default is HTTP. This picks the default once, here; it is not
                // a fallback. A Session the caller set stays a session and says why it cannot run.
                if (!options.TransportWasSet && transport == CollectorTransport.Session)
                {
                    _httpByDefaultReason = SessionDataSender.FindWhySessionCannotExist(options);

                    if (_httpByDefaultReason != null)
                        transport = CollectorTransport.Http;
                }

                // The transport chooses the built-in sender. A collector on a session has no HTTP
                // client at all: there is nothing to fall back to.
                options.DataSender = ownSender = transport == CollectorTransport.Session
                    ? (IDataSender)new SessionDataSender(options, _logger)
                    : new HsmHttpsClient(options, _logger);
            }
            else
            {
                // A custom sender is the transport of the collector that has one.
                // Session is the default: only a caller who asked for it is told it has no effect.
                _transportSettingIgnored = options.TransportWasSet && options.Transport == CollectorTransport.Session
                    && !(options.DataSender is ICollectorTransport);
            }

            _dataSender = options.DataSender;
            _ownTransport = ownSender as ICollectorTransport;

            _scheduler = new CollectorScheduler();

            _dataProcessor = new DataProcessor(options, _lifecycle, _opLock, _scheduler, _logger);

            _dataProcessor.TransportReportsElsewhere = UsesTransportOfAnotherCollector;

            // The table pipeline is made with the first table sensor (CreateTableSensor): a collector without table
            // sensors has none of it. Why this collector cannot send tables is decided now, as it always was.
            _tablesUnavailableReason = FindWhyTablesCannotBeSent();

            // The sender this collector created reports its faults through the collector's
            // deduplicated error channel (#1659 A4). A sender that came with the options keeps
            // whatever it reports to: routing it here would take it away from its owner.
            (ownSender as IErrorReportingSender)?.RouteErrorsTo(_dataProcessor.AddError);

            // A file value above a quarter of the session frame goes on the file connection (ADR-0022 point 21); the large
            // file service is made with the first such value.
            if (ownSender is Client.Session.SessionDataSender session && session.LargeFilesUnavailableReason == null)
                session.FileRouter = file => LargeFileServiceOrNew().Route(file);

            _sensorsStorage = _dataProcessor.SensorStorage;

            AppDomain.CurrentDomain.UnhandledException += UnhandledExceptionHandler;
        }

        /// <summary>
        /// Creates new instance of <see cref="DataCollector"/> class, initializing main parameters
        /// </summary>
        /// <param name="productKey">Key, which identifies the product (logical group) for all sensors that will be created.</param>
        /// <param name="address">HSM server address to send data to (Do not forget https:// if needed)</param>
        /// <param name="port">HSM server port, which defaults to 443. Specify if your HSM server is reachable on a different port.</param>
        public DataCollector(string productKey, string address = CollectorOptions.LocalhostAddress, int port = CollectorOptions.DefaultPort, string clientName = null)
            : this(new CollectorOptions()
            {
                AccessKey = productKey,
                ServerAddress = address,
                Port = port,
                ClientName = clientName
            })
        { }


        // The session of the collector that was created first from the same options. It is that
        // collector's in every respect: this one does not start it, stop it, cancel what waits
        // on it or dispose it, or the owner, still running, would deliver nothing from then on
        // and say nothing about it.
        private bool UsesTransportOfAnotherCollector => _ownTransport == null && _dataSender is ICollectorTransport;

        // The transport in the words of the Start line: a built-in sender is the session or HTTP,
        // whether this collector or another one made it; a sender the host brought is named as what
        // it is, for CollectorOptions.Transport says nothing about where that one sends.
        private string TransportName() => _dataSender is ICollectorTransport ? "the collector session"
                                      : _dataSender is HsmHttpsClient ? "HTTP"
                                      : "the custom DataSender it was given";

        // Why this collector cannot send table sensors, or null when it can (ADR-0021 point 7: tables need the
        // session transport). Read once, at construction: a sensor created on a collector that cannot send tables
        // stays Unavailable for the life of the collector.
        private string FindWhyTablesCannotBeSent()
        {
            if (UsesTransportOfAnotherCollector)
                return "this collector uses the collector session of the collector created first from the same options; create table sensors on that collector";

            if (_dataSender is Tables.ITableBlockChannel channel)
                return channel.TablesUnavailableReason;

            if (_dataSender is HsmHttpsClient)
                return _httpByDefaultReason != null
                    ? $"table sensors need the collector session transport, and this collector sends over HTTP because {_httpByDefaultReason}"
                    : "table sensors need the collector session transport, and this collector sends over HTTP (CollectorOptions.Transport)";

            return "table sensors need the collector session transport, and this collector was given a custom CollectorOptions.DataSender";
        }

        private readonly string _tablesUnavailableReason;

        // True while a run of the table pipeline may start: from the moment a Start has started the processor until a
        // Stop, a Dispose or the rollback of that Start begins to stop it. Read and written under _opLock only, the
        // lock those take to decide who stops the processor. The status alone does not say it: a collector is still
        // Starting while the rollback of a failed start stops its processor, and already Starting while a ToStarting
        // handler runs ahead of the processor start.
        private bool _tableRunMayStart;

        /// <inheritdoc/>
        public ITableSensor CreateTableSensor(string path, TableSensorOptions options)
        {
            Tables.TablePipeline tables;
            ITableSensor sensor;

            // Under the lifecycle gate: the pipeline is made once, and a sensor created while the collector runs starts
            // the pipeline's run, which a concurrent Start, Stop or start rollback must not interleave with.
            lock (_opLock)
            {
                tables = _dataProcessor.Tables;

                if (tables == null)
                    _dataProcessor.Tables = tables = new Tables.TablePipeline(_options, _dataSender as Tables.ITableBlockChannel, _tablesUnavailableReason,
                                                                              _dataProcessor, _scheduler, _logger);

                sensor = tables.Create(path, options, _options.ComputerName, _options.Module, _lifecycle.CanRegisterSensors);

                if (_tableRunMayStart)
                    tables.Start();
            }

            // What the creation has to say, said outside every lock.
            tables.FlushReports();

            return sensor;
        }

        /// <inheritdoc/>
        public ILargeFileWatch WatchLargeFiles(string sensorPath, string folder, string mask, LargeFileOptions options = null) =>
            LargeFileServiceOrNew().Watch(sensorPath, folder, mask, options);

        /// <inheritdoc/>
        public Task<LargeFileResult> SendLargeFileAsync(string sensorPath, string filePath, LargeFileOptions options = null, System.Threading.CancellationToken token = default) =>
            LargeFileServiceOrNew().Send(sensorPath, filePath, options, token);

        // The large files of this collector, made with the first watch or hand-over under the lifecycle gate; started when the
        // collector runs. A disposed collector gets a service that is disposed already: its answers say so.
        private HSMDataCollector.LargeFiles.LargeFileService LargeFileServiceOrNew()
        {
            var files = _dataProcessor.LargeFiles;

            if (files != null)
                return files;

            lock (_opLock)
            {
                files = _dataProcessor.LargeFiles;

                if (files != null)
                    return files;

                var transport = UsesTransportOfAnotherCollector ? null : _dataSender as Client.Session.SessionDataSender;
                var unavailable = FindWhyLargeFilesCannotBeSent(transport);
                string note = null;
                var store = new HSMDataCollector.LargeFiles.LargeFileStateStore(transport == null || unavailable != null ? null : HSMDataCollector.LargeFiles.LargeFileStateStore.ResolveRoot(_options, out note), _dataProcessor.AddError);

                if (note != null)
                    _dataProcessor.AddError(note);

                files = new HSMDataCollector.LargeFiles.LargeFileService(unavailable == null ? transport : null, unavailable, store,
                                                        (path, options) => _sensorsStorage.LargeFileRegistration(path, options),
                                                        _dataProcessor.AddError, _dataProcessor.TryReportDroppedLargeFiles, _logger, _options.LargeFileTimings,
                                                        _dataProcessor.ReportDroppedFileValues, _dataProcessor.RequeueFile);

                if (Status == CollectorStatus.Disposed)
                    files.Dispose();
                else if (_tableRunMayStart)
                    files.Start();

                _dataProcessor.LargeFiles = files;
                return files;
            }
        }

        // Why this collector cannot send large files (ADR-0022 point 6: the session transport only), or null.
        private string FindWhyLargeFilesCannotBeSent(Client.Session.SessionDataSender session)
        {
            if (UsesTransportOfAnotherCollector)
                return "this collector uses the collector session of the collector created first from the same options; send large files through that collector";

            if (session != null)
                return session.LargeFilesUnavailableReason;

            if (_dataSender is HsmHttpsClient)
                return _httpByDefaultReason != null
                    ? $"large files need the collector session transport, and this collector sends over HTTP because {_httpByDefaultReason}"
                    : "large files need the collector session transport, and this collector sends over HTTP (CollectorOptions.Transport)";

            return "large files need the collector session transport, and this collector was given a custom CollectorOptions.DataSender";
        }

        /// <summary>For tests: the large files of this collector, when made.</summary>
        internal HSMDataCollector.LargeFiles.LargeFileService LargeFileService => _dataProcessor.LargeFiles;

        /// <summary>
        /// For tests: one table tick now. With <see cref="CollectorOptions.ManualTableTick"/> it also waits for the
        /// registration and the delivery it starts.
        /// </summary>
        internal Task TickTablesAsync() => _dataProcessor.Tables?.TickAsync() ?? Task.CompletedTask;

        internal Tables.TablePipeline TablePipeline => _dataProcessor.Tables;

        /// <summary>For tests: the delays of the log folder report's retries (#2118).</summary>
        internal LogFolderReporter LogFolderReporter => _dataProcessor.LogFolderReporter;

        /// <summary>For tests (#2013): awaited by a stop with a drain right before the loops of the value queues are stopped.</summary>
        internal Func<Task> BeforeQueueLoopsStopForTests
        {
            set => _dataProcessor.BeforeQueueLoopsStopForTests = value;
        }

        /// <summary>
        /// For tests (#2128): makes the budget of the stop drain from the budget the stop would have, so that a test holds
        /// it (the drain sends all it holds) or spends it before the drain begins.
        /// </summary>
        internal Func<TimeSpan, CancellationTokenSource> StopDrainBudgetForTests
        {
            set => _dataProcessor.StopDrainBudget = value;
        }

        /// <summary>
        /// For tests (#2128): makes the bound a stop waits for each queue's loop from the bound of the stop's mode, so that a
        /// test waits for the loops however long a starved machine takes to end them.
        /// </summary>
        internal Func<TimeSpan, TimeSpan> QueueLoopStopWaitForTests
        {
            set => _dataProcessor.QueueLoopStopWait = value;
        }

        public Task<ConnectionResult> TestConnection() => _dataSender.TestConnectionAsync().AsTask();

        public IDataCollector AddNLog(LoggerOptions options = null)
        {
            _logger.AddLogger(new NLogLogger(options));

            return this;
        }

        public IDataCollector AddCustomLogger(ICollectorLogger logger)
        {
            _logger.AddLogger(logger);

            return this;
        }

        public IDataCollector AddLifecycleListener(ILifecycleListener listener)
        {
            if (listener == null)
                return this;

            lock (_listenersLock)
                _lifecycleListeners.Add(listener);

            return this;
        }

        [Obsolete("Use method AddNLog() to add logging and method Start() after default sensors initialization")]
        public void Initialize(bool useLogging = true, string folderPath = null, string fileNameFormat = null)
        {
            if (useLogging)
                AddNLog();

            InitializeProcessor();
        }

        [Obsolete("Use Initialize(bool, string, string)")]
        public void Initialize()
        {
            InitializeProcessor();
        }


        public Task Start() => Start(Task.CompletedTask);

        public async Task Start(Task customStartingTask)
        {
            bool processorStarted;

            // Take _opLock through the physical processor start. Otherwise a concurrent Stop could
            // run StopAsync against queues that have not been started yet, then this method would
            // bring them up afterwards — leaving live background tasks while public Status == Stopped.
            lock (_opLock)
            {
                if (!_lifecycle.TryStart())
                    return;

                LogAndRaise(CollectorStatus.Starting);

                if (!Status.IsStartingOrRunning())
                    return;

                try
                {
                    processorStarted = _dataProcessor.Start();
                }
                catch (Exception ex)
                {
                    _logger.Error($"DataCollector starting error during processor start: {ex}");
                    processorStarted = false;
                }

                if (!processorStarted)
                {
                    if (_lifecycle.AbortStart())
                        LogAndRaise(CollectorStatus.Stopped);
                    return;
                }

                // The processor runs (and with it the run of the table pipeline, if table sensors exist): a table
                // sensor created from now on may start that run.
                _tableRunMayStart = true;

                // The session starts connecting now, in the background; Start never waits for it.
                // Until it is up the queues hold what the sensors produce.
                StartTransport();
            }

            // Queues are now running. Any exit path from here must roll them back if the lifecycle
            // was cancelled by a concurrent Stop/Dispose, or background processors will outlive Status.
            try
            {
                await customStartingTask.ConfigureAwait(false);

                Task initTask;
                lock (_opLock)
                {
                    if (!Status.IsStartingOrRunning())
                        return;

                    initTask = _dataProcessor.InitAsync();
                    _currentStartInitTask = initTask;
                }

                try
                {
                    await initTask.ConfigureAwait(false);
                }
                finally
                {
                    lock (_opLock)
                    {
                        if (ReferenceEquals(_currentStartInitTask, initTask))
                            _currentStartInitTask = null;
                    }
                }

                lock (_opLock)
                {
                    if (_lifecycle.CompleteStart())
                    {
                        // Before the Running handlers, which may stop the collector: the errors reported while it
                        // took no values go to Collector errors now that its sensors are registered (#1772).
                        _dataProcessor.OnRunning();
                        LogAndRaise(CollectorStatus.Running);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector starting error: {ex}");

                var rollback = TryBeginStartRollback();
                if (rollback == null)
                    return;

                await rollback.ConfigureAwait(false);

                EndStartRollback(rollback);
            }
        }

        private async Task WaitForStartInitThenStopProcessor(Task startInitTask, ShutdownMode mode)
        {
            if (startInitTask != null)
            {
                try
                {
                    await startInitTask.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error($"DataCollector waiting for in-flight start initialization failed: {ex}");
                }
            }

            try
            {
                await _dataProcessor.StopAsync(mode).ConfigureAwait(false);
            }
            finally
            {
                // After the drain, which used the session if it was up. A graceful stop gives the
                // close handshake a moment, so the server sees a normal closure.
                await StopTransportAsync(terminal: mode != ShutdownMode.GracefulStop).ConfigureAwait(false);
            }
        }

        private void StartTransport()
        {
            try
            {
                LogSendAddress();

                if (_transportSettingIgnored)
                    _logger.Info("CollectorOptions.Transport = Session has no effect: the collector uses the custom DataSender it was given.");

                if (_httpByDefaultReason != null)
                    _logger.Info($"The collector sends over HTTP: the default transport is a collector session, but {_httpByDefaultReason}. Set CollectorOptions.Transport to choose explicitly.");

                if (_ownTransport == null)
                {
                    if (_dataSender is ICollectorTransport)
                        _logger.Info("This collector uses the collector session of the collector that was created first from the same options: that one opens and closes it.");

                    return;
                }

                // The disconnect alert of a collector is the inactivity alert of its Service alive
                // sensor. Without that sensor nobody is told when the session, the only path, is gone.
                if (!_sensorsStorage.Values.Any(sensor => sensor is DefaultSensors.Other.CollectorAlive))
                    _logger.Info("The collector session is enabled and the Service alive sensor (AddCollectorAlive) is not registered at Start: without it the server has no disconnect alert for this collector.");

                _ownTransport.Start();
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector could not start its transport: {ex}");
            }
        }

        // The server this collector is configured for and the transport it sends over, on every
        // Start and before anything is sent (#2006): the line that connects a collector's log to a
        // server when its values stop arriving. Said apart from the start of the transport: an
        // address that cannot be rendered costs this line and nothing else (the options are not
        // checked against it when the host brings its own DataSender, which may send anywhere).
        private void LogSendAddress()
        {
            try
            {
                _logger.Info($"The collector sends to {Endpoints.ConnectionAddressForLog(_options)} over {TransportName()}.");
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector could not say which server it sends to: {ex}");
            }
        }

        private async Task StopTransportAsync(bool terminal)
        {
            if (_ownTransport == null)
                return;

            try
            {
                await _ownTransport.StopAsync(terminal).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector could not stop its transport: {ex}");
            }
        }

        private async Task SafeStopProcessor()
        {
            try
            {
                // Failed Start: the collector never finished entering the running phase, so the
                // start-rollback mode discards queued items instead of pretending the collector
                // accepted user work.
                await _dataProcessor.StopAsync(ShutdownMode.StartRollback).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector start-rollback stop error: {ex}");
            }

            // A rollback ends with no table run alive, whatever happened above: the run that exists now is closed
            // (the processor's stop closed the one it found; this closes one it did not reach, and does nothing
            // otherwise). None can start behind this point: TryBeginStartRollback barred it under _opLock.
            try
            {
                var tables = _dataProcessor.Tables;

                if (tables != null)
                {
                    await tables.StopWithoutFlushAsync().ConfigureAwait(false);

                    // The stop line of a run closed here; nothing when the processor's stop wrote it already.
                    tables.ReportStopLine();
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector start-rollback could not close the table run: {ex}");
            }

            await StopTransportAsync(terminal: true).ConfigureAwait(false);
        }


        public Task Stop() => Stop(Task.CompletedTask);

        public async Task Stop(Task customStoppingTask)
        {
            Task startInitTask;
            Task processorStopTask = null;
            var failures = new List<Exception>();

            lock (_opLock)
            {
                if (!_lifecycle.TryStop())
                    return;

                // Before the handlers below: a table sensor one of them creates must not start a run this stop
                // would not end.
                _tableRunMayStart = false;

                LogAndRaise(CollectorStatus.Stopping);

                startInitTask = _currentStartInitTask;
                // Note: _currentProcessorStopTask is re-read inside the second lock after the
                // custom stopping task awaits, since Dispose may publish its own task in that
                // window. We intentionally do not cache it here.
            }

            try
            {
                if (customStoppingTask != null)
                    await customStoppingTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }

            bool collectorDisposedDuringCustomTask;
            lock (_opLock)
            {
                collectorDisposedDuringCustomTask = Status == CollectorStatus.Disposed;

                if (!collectorDisposedDuringCustomTask)
                {
                    processorStopTask = _currentProcessorStopTask;
                    if (processorStopTask == null)
                    {
                        processorStopTask = WaitForStartInitThenStopProcessor(startInitTask, ShutdownMode.GracefulStop);
                        _currentProcessorStopTask = processorStopTask;
                    }
                }
            }

            // Dispose() raced us and took ownership of the terminal stop. Surface anything the
            // customStoppingTask hook produced before returning so a failing user hook is not
            // silently swallowed by the dispose path; the terminal stop itself is Dispose's
            // responsibility from here on.
            if (collectorDisposedDuringCustomTask)
            {
                ReportStopFailures(failures);
                return;
            }

            try
            {
                await processorStopTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }

            lock (_opLock)
            {
                // Clear only if still pointing to our task — Dispose may have overwritten with its own.
                if (ReferenceEquals(_currentProcessorStopTask, processorStopTask))
                    _currentProcessorStopTask = null;

                if (_lifecycle.CompleteStop())
                    LogAndRaise(CollectorStatus.Stopped);
            }

            ReportStopFailures(failures);
        }

        private void ReportStopFailures(List<Exception> failures)
        {
            if (failures.Count == 1)
                _logger.Error($"DataCollector Stop error: {failures[0]}");
            else if (failures.Count > 1)
                _logger.Error($"DataCollector Stop error: {new AggregateException(failures)}");
        }

        private void InitializeProcessor()
        {
            bool processorStarted;

            lock (_opLock)
            {
                if (!_lifecycle.TryStart())
                    return;

                LogAndRaise(CollectorStatus.Starting);

                // As in Start: a ToStarting handler may have stopped or disposed the collector.
                // That stop owns the processor; starting queues behind it would leave them running.
                if (!Status.IsStartingOrRunning())
                    return;

                _logger.Info("Initialize timer...");

                try
                {
                    processorStarted = _dataProcessor.Start();
                }
                catch (Exception ex)
                {
                    _logger.Error($"DataCollector initialization error during processor start: {ex}");
                    processorStarted = false;
                }

                if (!processorStarted)
                {
                    if (_lifecycle.AbortStart())
                        LogAndRaise(CollectorStatus.Stopped);
                    return;
                }

                // As in Start: a table sensor created from now on may start the run of the table pipeline.
                _tableRunMayStart = true;

                // As in Start: this obsolete entry point runs a collector too, and one on a
                // session delivers nothing until its transport is started.
                StartTransport();
            }

            // The same init-race protection as Start (#1061): the in-flight sensor initialization
            // is published as _currentStartInitTask under _opLock, so a Stop or Dispose that takes
            // the lock after it waits for the initialization before it stops and disposes the
            // sensors and queues the initialization is still touching.
            try
            {
                Task initTask;
                lock (_opLock)
                {
                    // A Stop or Dispose that ran since the lock above owns the processor stop.
                    if (!Status.IsStartingOrRunning())
                        return;

                    initTask = _dataProcessor.InitAsync();
                    _currentStartInitTask = initTask;
                }

                try
                {
                    initTask.ConfigureAwait(false).GetAwaiter().GetResult();
                }
                finally
                {
                    lock (_opLock)
                    {
                        if (ReferenceEquals(_currentStartInitTask, initTask))
                            _currentStartInitTask = null;
                    }
                }

                lock (_opLock)
                {
                    // CompleteStart fails only when a Stop or Dispose moved the lifecycle out of
                    // Starting; that caller owns the processor stop and has waited for initTask.
                    // A rollback stop here would run a second, start-rollback stop that clears the
                    // queues the owner is draining, so, as in Start, there is nothing left to do.
                    if (_lifecycle.CompleteStart())
                    {
                        // As in Start (#1772).
                        _dataProcessor.OnRunning();
                        LogAndRaise(CollectorStatus.Running);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector initialization error: {ex}");

                var rollback = TryBeginStartRollback();
                if (rollback == null)
                    return;

                rollback.ConfigureAwait(false).GetAwaiter().GetResult();

                EndStartRollback(rollback);
            }
        }

        /// <summary>
        /// Starts the rollback of a start whose sensor initialization failed, or returns null when
        /// the rollback is not this start's to run.
        /// </summary>
        /// <remarks>
        /// Invariant: the processor is stopped by exactly one caller. The decision and the publish
        /// happen under <c>_opLock</c>, the lock every Stop and Dispose takes to decide whether it
        /// owns the processor stop:
        /// <list type="bullet">
        /// <item>a Stop or Dispose that already moved the lifecycle out of Starting owns the stop and
        /// has waited for the failed initialization, so a start-rollback stop beside it would clear
        /// the queues it is draining: return null;</item>
        /// <item>otherwise the rollback is published as <c>_currentProcessorStopTask</c>, so a Stop or
        /// Dispose that comes while it runs joins it instead of starting a second stop.</item>
        /// </list>
        /// </remarks>
        private Task TryBeginStartRollback()
        {
            lock (_opLock)
            {
                if (Status != CollectorStatus.Starting)
                    return null;

                // The collector stays Starting until the rollback has ended (EndStartRollback), and a table sensor
                // created meanwhile would otherwise start a run behind the rollback: a collector that reports
                // Stopped with a tick and a delivery loop alive. Decided here, under the lock CreateTableSensor
                // takes: no run starts once the rollback began.
                _tableRunMayStart = false;

                var rollback = SafeStopProcessor();
                _currentProcessorStopTask = rollback;
                return rollback;
            }
        }

        private void EndStartRollback(Task rollback)
        {
            lock (_opLock)
            {
                if (ReferenceEquals(_currentProcessorStopTask, rollback))
                    _currentProcessorStopTask = null;

                // A Stop that joined the rollback has moved the lifecycle to Stopping and completes
                // the stop itself. A Dispose that joined it ends the start too: whichever of the two
                // takes the lock first raises ToStopped, the other finds the start already ended.
                if (_lifecycle.AbortStart())
                    LogAndRaise(CollectorStatus.Stopped);
            }
        }


        public void Dispose()
        {
            CollectorStatus previousStatus;
            Task inFlightStop;
            Task disposeOwnedStop = null;
            bool ownsStop;

            lock (_opLock)
            {
                previousStatus = _lifecycle.TryDispose();

                if (previousStatus == CollectorStatus.Disposed)
                    return;

                _tableRunMayStart = false;

                // If another thread is already stopping with a registered processor stop task,
                // wait for it. If the collector is Stopping but no processor stop task exists yet
                // (Stop(customTask) is still running its hook), Dispose owns the terminal stop.
                inFlightStop = _currentProcessorStopTask;
                var inFlightStartInit = _currentStartInitTask;
                ownsStop = inFlightStop == null
                    && (previousStatus == CollectorStatus.Stopping ||
                        (previousStatus.IsStartingOrRunning() && _lifecycle.TryStop()));

                if (ownsStop)
                {
                    if (previousStatus.IsStartingOrRunning())
                        LogAndRaise(CollectorStatus.Stopping);

                    // Publish the terminal-dispose stop task INSIDE the lock so a concurrent
                    // Stop(customStoppingTask) — whose await of customStoppingTask is currently
                    // racing this dispose — finds our task on its second lock and joins it,
                    // instead of seeing _currentProcessorStopTask == null and kicking off a
                    // second concurrent _dataProcessor.StopAsync with conflicting ShutdownMode.
                    disposeOwnedStop = WaitForStartInitThenStopProcessor(inFlightStartInit, ShutdownMode.TerminalDispose);
                    _currentProcessorStopTask = disposeOwnedStop;
                }
            }

            try
            {
                // Not on a session this collector shares: the requests that wait there may be
                // the owner's. This collector's own drain is bounded without it.
                if ((inFlightStop != null || ownsStop) && !UsesTransportOfAnotherCollector)
                    (_dataSender as ICancelableDataSender)?.CancelPendingRequests();

                if (inFlightStop != null)
                {
                    // Concurrent Stop() is responsible for firing ToStopped — but its continuation runs on
                    // the threadpool after the inner stop task completes, with no ordering guarantee relative
                    // to GetAwaiter().GetResult() returning here. Without coordination, Stop's continuation
                    // could fire ToStopped after Dispose has already torn down components.
                    try
                    {
                        inFlightStop.ConfigureAwait(false).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"DataCollector waiting for in-flight stop failed: {ex}");
                    }

                    // Race the continuation: whichever path acquires _opLock first calls CompleteStop;
                    // the other finds the transition already done and no-ops. Either way ToStopped fires
                    // exactly once, and always before component disposal below.
                    // The in-flight stop can also be the rollback of a failed start (TryBeginStartRollback):
                    // the lifecycle is then still Starting, and ending the start here when the
                    // rollback's own continuation has not yet done so keeps ToStopped before the
                    // disposal below.
                    lock (_opLock)
                    {
                        if (_lifecycle.CompleteStop() || _lifecycle.AbortStart())
                            LogAndRaise(CollectorStatus.Stopped);
                    }
                }
                else if (ownsStop)
                {
                    DisposeComponent(() => disposeOwnedStop.ConfigureAwait(false).GetAwaiter().GetResult(), nameof(_dataProcessor));

                    lock (_opLock)
                    {
                        // Clear only if still pointing to our task — a racing Stop may have observed
                        // and joined it, in which case its own bookkeeping leaves the field alone.
                        if (ReferenceEquals(_currentProcessorStopTask, disposeOwnedStop))
                            _currentProcessorStopTask = null;

                        if (_lifecycle.CompleteStop())
                            LogAndRaise(CollectorStatus.Stopped);
                    }
                }

                DisposeComponent(_dataProcessor.Dispose, nameof(_dataProcessor));

                if (!UsesTransportOfAnotherCollector)
                    DisposeComponent(_dataSender.Dispose, nameof(_dataSender));

                DisposeComponent(_scheduler.Dispose, nameof(_scheduler));
            }
            finally
            {
                AppDomain.CurrentDomain.UnhandledException -= UnhandledExceptionHandler;
            }
        }


        private void LogAndRaise(CollectorStatus status)
        {
            _logger.Info($"DataCollector (v. {DataCollectorExtensions.Version}) -> {status}");

            switch (status)
            {
                case CollectorStatus.Starting:
                    RaiseLifecycleEvent(ToStarting, nameof(ToStarting));
                    break;
                case CollectorStatus.Running:
                    RaiseLifecycleEvent(ToRunning, nameof(ToRunning));
                    break;
                case CollectorStatus.Stopping:
                    RaiseLifecycleEvent(ToStopping, nameof(ToStopping));
                    break;
                case CollectorStatus.Stopped:
                    RaiseLifecycleEvent(ToStopped, nameof(ToStopped));
                    break;
            }

            NotifyLifecycleListeners(status);
        }

        private void NotifyLifecycleListeners(CollectorStatus status)
        {
            ILifecycleListener[] snapshot;
            lock (_listenersLock)
            {
                if (_lifecycleListeners.Count == 0)
                    return;

                snapshot = _lifecycleListeners.ToArray();
            }

            foreach (var listener in snapshot)
            {
                try
                {
                    switch (status)
                    {
                        case CollectorStatus.Starting:
                            listener.OnStarting();
                            break;
                        case CollectorStatus.Running:
                            listener.OnRunning();
                            break;
                        case CollectorStatus.Stopping:
                            listener.OnStopping();
                            break;
                        case CollectorStatus.Stopped:
                            listener.OnStopped();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error($"DataCollector lifecycle listener error on {status}: {ex}");
                }
            }
        }

        private void RaiseLifecycleEvent(Action lifecycleEvent, string eventName)
        {
            if (lifecycleEvent == null)
                return;

            foreach (Action handler in lifecycleEvent.GetInvocationList())
            {
                try
                {
                    handler();
                }
                catch (Exception ex)
                {
                    _logger.Error($"DataCollector {eventName} event handler error: {ex}");
                }
            }
        }

        private void DisposeComponent(Action dispose, string componentName)
        {
            try
            {
                dispose();
            }
            catch (Exception ex)
            {
                _logger.Error($"DataCollector {componentName} dispose error: {ex}");
            }
        }


        #region Obsolets

        [Obsolete("Use method AddSystemMonitoringSensors(options) in Windows collection")]
        public void InitializeSystemMonitoring(bool isCPU, bool isFreeRam, string specificPath = null)
        {
            if (IsWindowsOS)
            {
                var options = new BarSensorOptions() { Path = specificPath };
                //var options = _sensorsPrototype.SystemMonitoring.GetAndFill(new BarSensorOptions() { NodePath = specificPath });

                if (isCPU)
                    Windows.AddTotalCpu(options);
                if (isFreeRam)
                    Windows.AddFreeRamMemory(options);
            }

            _ = Start();
        }

        [Obsolete("Use method AddProcessSensors(options) in Windows or Unix collections")]
        public void InitializeProcessMonitoring(bool isCPU, bool isMemory, bool isThreads, string specificPath = null)
        {
            var options = new BarSensorOptions() { Path = specificPath };
            //var options = _sensorsPrototype.ProcessMonitoring.GetAndFill(new BarSensorOptions() { NodePath = specificPath });

            if (IsWindowsOS)
            {
                if (isCPU)
                    Windows.AddProcessCpu(options);
                if (isMemory)
                    Windows.AddProcessMemory(options);
                if (isThreads)
                {
                    Windows.AddProcessThreadCount(options);
                    Windows.AddProcessThreadPoolThreadCount(options);
                }
            }
            else
            {
                if (isCPU)
                    Unix.AddProcessCpu(options);
                if (isMemory)
                    Unix.AddProcessMemory(options);
                if (isThreads)
                {
                    Unix.AddProcessThreadCount(options);
                    Unix.AddProcessThreadPoolThreadCount(options);
                }
            }

            _ = Start();
        }

        [Obsolete("Method has no implementation")]
        public void InitializeProcessMonitoring(string processName, bool isCPU, bool isMemory, bool isThreads, string specificPath = null)
        {

        }

        [Obsolete("Use method AddWindowsSensors(options) in Windows collection")]
        public void InitializeOsMonitoring(bool isUpdated, string specificPath = null)
        {
            if (isUpdated)
                InitializeWindowsUpdateMonitoring(TimeSpan.FromHours(12), TimeSpan.FromDays(30), specificPath);
        }

        [Obsolete("Use method AddCollectorAlive(options) in Windows or Unix collections")]
        public void MonitorServiceAlive(string specificPath = null)
        {
            //var options = _sensorsPrototype.CollectorAlive.GetAndFill(new CollectorMonitoringInfoOptions() { NodePath = specificPath });
            var options = new CollectorMonitoringInfoOptions() { Path = specificPath };

            if (IsWindowsOS)
                Windows.AddCollectorAlive(options);
            else
                Unix.AddCollectorAlive(options);

            _ = Start();
        }

        [Obsolete("Use method AddWindowsSensors(options) in Windows collection")]
        public bool InitializeWindowsUpdateMonitoring(TimeSpan sensorInterval, TimeSpan updateInterval, string specificPath = null)
        {
            return true;
        }

        #endregion


        #region Custom instant sensors

        public IInstantValueSensor<Version> CreateVersionSensor(string path, string description = "") =>CreateInstantSensor<Version>(path, description);

        public IInstantValueSensor<TimeSpan> CreateTimeSensor(string path, string description = "") => CreateInstantSensor<TimeSpan>(path, description);

        public IInstantValueSensor<double> CreateDoubleSensor(string path, string description = "") => CreateInstantSensor<double>(path, description);

        public IInstantValueSensor<string> CreateStringSensor(string path, string description = "") => CreateInstantSensor<string>(path, description);

        public IInstantValueSensor<bool> CreateBoolSensor(string path, string description = "") => CreateInstantSensor<bool>(path, description);

        public IInstantValueSensor<int> CreateIntSensor(string path, string description = "") => CreateInstantSensor<int>(path, description);

        public IInstantValueSensor<Version> CreateVersionSensor(string path, InstantSensorOptions options) => CreateInstantSensor<Version>(path, options);

        public IInstantValueSensor<TimeSpan> CreateTimeSensor(string path, InstantSensorOptions options) => CreateInstantSensor<TimeSpan>(path, options);

        public IInstantValueSensor<double> CreateDoubleSensor(string path, InstantSensorOptions options) => CreateInstantSensor<double>(path, options);

        public IInstantValueSensor<string> CreateStringSensor(string path, InstantSensorOptions options) => CreateInstantSensor<string>(path, options);

        public IInstantValueSensor<bool> CreateBoolSensor(string path, InstantSensorOptions options) => CreateInstantSensor<bool>(path, options);

        public IInstantValueSensor<int> CreateIntSensor(string path, InstantSensorOptions options) => CreateInstantSensor<int>(path, options);

        public IInstantValueSensor<int> CreateEnumSensor(string path, string description = "") =>
            CreateEnumSensor(path, new EnumSensorOptions { Description = description });

        public IInstantValueSensor<int> CreateEnumSensor(string path, EnumSensorOptions options) => _sensorsStorage.CreateEnumInstantSensor(path, options);


        private IInstantValueSensor<T> CreateInstantSensor<T>(string path, string description) =>
            CreateInstantSensor<T>(path, new InstantSensorOptions()
            {
                Description = description,
            });

        private IInstantValueSensor<T> CreateInstantSensor<T>(string path, InstantSensorOptions options) => _sensorsStorage.CreateInstantSensor<T>(path, options);


        public IServiceCommandsSensor CreateServiceCommandsSensor() => _sensorsStorage.CreateServiceCommandsSensor();


        public IMonitoringRateSensor CreateM1RateSensor(string path, string desctiption = "") => CreateRateSensor(path, TimeSpan.FromMinutes(1), desctiption);

        public IMonitoringRateSensor CreateM5RateSensor(string path, string description = "") => CreateRateSensor(path, TimeSpan.FromMinutes(5), description);

        public IMonitoringRateSensor CreateRateSensor(string path, RateSensorOptions options) => _sensorsStorage.CreateRateSensor(path, options);

        private IMonitoringRateSensor CreateRateSensor(string path, TimeSpan postPeriod, string description = "") => CreateRateSensor(path, new RateSensorOptions
        {
            PostDataPeriod = postPeriod,
            Description = description,
        });


        #endregion


        #region File sensors

        public IFileSensor CreateFileSensor(string path, string fileName, string extension = "txt", string description = "") =>
            CreateFileSensor(path, new FileSensorOptions()
            {
                DefaultFileName = fileName,
                Description = description,
                Extension = extension,
            });

        public IFileSensor CreateFileSensor(string path, FileSensorOptions options) => _sensorsStorage.CreateFileSensor(path, options);

        public Task<bool> SendFileAsync(string sensorPath, string filePath, SensorStatus status = SensorStatus.Ok, string comment = "")
        {
            var sensor = _sensorsStorage.CreateFileSensor(sensorPath, new FileSensorOptions());

            return sensor.SendFile(filePath, status, comment);
        }

        #endregion


        #region Last value sensors

        public ILastValueSensor<double> CreateLastValueDoubleSensor(string path, double defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<string> CreateLastValueStringSensor(string path, string defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<bool> CreateLastValueBoolSensor(string path, bool defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<int> CreateLastValueIntSensor(string path, int defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<Version> CreateLastValueVersionSensor(string path, Version defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<TimeSpan> CreateLastValueTimeSpanSensor(string path, TimeSpan defaultValue, string description = "") => CreateLastValueSensor(path, defaultValue, description);

        public ILastValueSensor<T> CreateLastValueSensor<T>(string path, InstantSensorOptions options, T defaultValue = default) => _sensorsStorage.CreateLastValueSensor(path, defaultValue, options);

        private ILastValueSensor<T> CreateLastValueSensor<T>(string path, T defaultValue, string description = "") =>
            CreateLastValueSensor(path, new InstantSensorOptions()
            {
                Description = description,
            }, defaultValue);

        #endregion


        #region Generic bar sensors

        public IBarSensor<int> Create1HrIntBarSensor(string path, string description = "") => CreateIntBarSensor(path, TimeSpan.FromHours(1), TimeSpan.FromSeconds(15), description);

        public IBarSensor<int> Create30MinIntBarSensor(string path, string description = "") => CreateIntBarSensor(path, TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15), description);

        public IBarSensor<int> Create10MinIntBarSensor(string path, string description = "") => CreateIntBarSensor(path, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(15), description);

        public IBarSensor<int> Create5MinIntBarSensor(string path, string description = "") => CreateIntBarSensor(path, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15), description);

        public IBarSensor<int> Create1MinIntBarSensor(string path, string description = "") => CreateIntBarSensor(path, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15), description);

        public IBarSensor<int> CreateIntBarSensor(string path, TimeSpan barPeriod, TimeSpan postPeriod, string description = "") =>
            CreateIntBarSensor(path, BuildBarOptions(barPeriod, postPeriod, description));

        public IBarSensor<int> CreateIntBarSensor(string path, int barPeriod = 300000, int postPeriod = 15000, string description = "") =>
             CreateIntBarSensor(path, BuildBarOptions(TimeSpan.FromMilliseconds(barPeriod), TimeSpan.FromMilliseconds(postPeriod), description));

        public IBarSensor<int> CreateIntBarSensor(string path, BarSensorOptions options) => _sensorsStorage.CreateIntBarSensor(path, options);


        public IBarSensor<double> Create1HrDoubleBarSensor(string path, int precision = 2, string description = "") => CreateDoubleBarSensor(path, TimeSpan.FromHours(1), TimeSpan.FromSeconds(15), precision, description);

        public IBarSensor<double> Create30MinDoubleBarSensor(string path, int precision = 2, string description = "") => CreateDoubleBarSensor(path, TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(15), precision, description);

        public IBarSensor<double> Create10MinDoubleBarSensor(string path, int precision = 2, string description = "") => CreateDoubleBarSensor(path, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(15), precision, description);

        public IBarSensor<double> Create5MinDoubleBarSensor(string path, int precision = 2, string description = "") => CreateDoubleBarSensor(path, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15), precision, description);

        public IBarSensor<double> Create1MinDoubleBarSensor(string path, int precision = 2, string description = "") => CreateDoubleBarSensor(path, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(15), precision, description);

        public IBarSensor<double> CreateDoubleBarSensor(string path, TimeSpan barPeriod, TimeSpan postPeriod, int precision = 2, string description = "") =>
            CreateDoubleBarSensor(path, BuildBarOptions(barPeriod, postPeriod, description, precision));

        public IBarSensor<double> CreateDoubleBarSensor(string path, int barPeriod = 300000, int postPeriod = 15000, int precision = 2, string description = "") =>
            CreateDoubleBarSensor(path, BuildBarOptions(TimeSpan.FromMilliseconds(barPeriod), TimeSpan.FromMilliseconds(postPeriod), description, precision));

        public IBarSensor<double> CreateDoubleBarSensor(string path, BarSensorOptions options) => _sensorsStorage.CreateDoubleBarSensor(path, options);


        private static BarSensorOptions BuildBarOptions(TimeSpan barPeriod, TimeSpan postPeriod, string description, int precision = 2) =>
            new BarSensorOptions()
            {
                PostDataPeriod = postPeriod,
                BarPeriod = barPeriod,

                Description = description,
                Precision = precision,
            };

        #endregion

        #region Generic func sensors

        public INoParamsFuncSensor<T> CreateNoParamsFuncSensor<T>(string path, string description, Func<T> function, int millisecondsInterval) =>
            CreateNoParamsFuncSensor(path, description, function, TimeSpan.FromMilliseconds(millisecondsInterval));

        public INoParamsFuncSensor<T> Create1MinNoParamsFuncSensor<T>(string path, string description, Func<T> function) =>
            CreateNoParamsFuncSensor(path, description, function, TimeSpan.FromMinutes(1));

        public INoParamsFuncSensor<T> Create5MinNoParamsFuncSensor<T>(string path, string description, Func<T> function) =>
            CreateNoParamsFuncSensor(path, description, function, TimeSpan.FromMinutes(5));

        public INoParamsFuncSensor<T> CreateFunctionSensor<T>(string path, Func<T> function, FunctionSensorOptions options) =>
            _sensorsStorage.CreateFunctionSensor(path, function, options);

        public INoParamsFuncSensor<T> CreateNoParamsFuncSensor<T>(string path, string description, Func<T> function, TimeSpan interval) =>
            CreateFunctionSensor(path, function, new FunctionSensorOptions()
            {
                PostDataPeriod = interval,
                Description = description,
            });


        public IParamsFuncSensor<T, U> CreateParamsFuncSensor<T, U>(string path, string description, Func<List<U>, T> function, int millisecondsInterval) =>
            CreateParamsFuncSensor(path, description, function, TimeSpan.FromMilliseconds(millisecondsInterval));

        public IParamsFuncSensor<T, U> Create1MinParamsFuncSensor<T, U>(string path, string description, Func<List<U>, T> function) =>
            CreateParamsFuncSensor(path, description, function, TimeSpan.FromMinutes(1));

        public IParamsFuncSensor<T, U> Create5MinParamsFuncSensor<T, U>(string path, string description, Func<List<U>, T> function) =>
            CreateParamsFuncSensor(path, description, function, TimeSpan.FromMinutes(5));

        public IParamsFuncSensor<T, U> CreateValuesFunctionSensor<T, U>(string path, Func<List<U>, T> function, ValuesFunctionSensorOptions options) =>
            _sensorsStorage.CreateValuesFunctionSensor(path, function, options);

        public IParamsFuncSensor<T, U> CreateParamsFuncSensor<T, U>(string path, string description, Func<List<U>, T> function, TimeSpan interval) =>
            CreateValuesFunctionSensor(path, function, new ValuesFunctionSensorOptions()
            {
                PostDataPeriod = interval,
                Description = description,
            });

        #endregion

        private void UnhandledExceptionHandler(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
                _logger.Error($"An unhandled exception occurred [Runtime terminated = {e.IsTerminating}]: {exception}");
        }

    }
}
