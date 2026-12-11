using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.DefaultSensors;
using HSMDataCollector.DefaultSensors.Diagnostic;
using HSMDataCollector.Exceptions;
using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMDataCollector.SyncQueue.SpecificQueue;
using HSMDataCollector.Tables;
using HSMDataCollector.Threading;
using HSMDataCollector.Prototypes;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects.SensorValueRequests;


namespace HSMDataCollector.Core
{
    internal sealed class DataProcessor : IDisposable, ITableDiagnostics
    {
        private readonly DataQueueProcessor _dataQueue;
        private readonly PriorityDataQueueProcessor _priorityQueue;
        private readonly FileQueueProcessor _fileQueue;
        private readonly CommandQueueProcessor _commandQueue;
        private readonly LoggerManager _logger;
        private readonly MessageDeduplicator _messageDeduplicator;
        private readonly CollectorLifecycle _lifecycle;
        private readonly object _lifecycleGate;
        private readonly TimeSpan _stopFlushTimeout;

        // 1 while a stop drains a queue whose package diagnostics must not be recorded: during the
        // command flush, which goes first, and from the data/priority drain boundary on (the file
        // flush). Those flushes still produce package diagnostics; they observe this flag and skip
        // <see cref="AddPackageInfo"/>/<see cref="AddPackageSendingInfo"/> so the diagnostics do
        // not enqueue into already-stopped data queues and survive into a later restart as stale
        // collector telemetry. Reset on every <see cref="Start"/>.
        //
        // Policy (issue #1075): suppress queue self-diagnostics after the data-drain boundary.
        // Option A from the issue — simplest lifecycle, no stale carry-over after restart. Other
        // diagnostic sources (sensor errors, overflow) are unaffected because they do not flow
        // through these two entry points.
        private int _diagnosticsSuppressedFlag;

        private DefaultSensorsCollection DefaultSensors => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? (DefaultSensorsCollection)SensorStorage.Windows : (DefaultSensorsCollection)SensorStorage.Unix;

        internal SensorsStorage SensorStorage { get; }

        /// <summary>
        /// The table sensors of the collector (ADR-0021): null until the first table sensor is created, so a collector
        /// without table sensors has none of their machinery. Set by the collector under its lifecycle gate.
        /// </summary>
        internal TablePipeline Tables
        {
            get => Volatile.Read(ref _tables);
            set => Volatile.Write(ref _tables, value);
        }

        private TablePipeline _tables;

        /// <summary>
        /// The large files of the collector (ADR-0022, #1888): null until the first watch or hand-over, so a collector without
        /// large files has no thread and no state of them. Set by the collector under its lifecycle gate.
        /// </summary>
        internal HSMDataCollector.LargeFiles.LargeFileService LargeFiles
        {
            get => Volatile.Read(ref _largeFiles);
            set => Volatile.Write(ref _largeFiles, value);
        }

        private HSMDataCollector.LargeFiles.LargeFileService _largeFiles;

        /// <summary>
        /// Per-collector scheduler used by sensors and the message deduplicator. Owned by the
        /// outer <see cref="DataCollector"/>; disposed there.
        /// </summary>
        internal ICollectorScheduler Scheduler { get; }

        internal bool CanStartNewSensors => _lifecycle.CanStartNewSensors;

        internal bool CanRegisterSensors => _lifecycle.CanRegisterSensors;

        internal bool CanAcceptData => _lifecycle.CanAcceptData;

        /// <summary>
        /// The collector-wide lifecycle lock (DataCollector._opLock), shared so that sensor
        /// registration (SensorsStorage.Register) is serialized with Start/Stop/Dispose transitions.
        ///
        /// LOCK ORDER INVARIANT: this gate is the OUTER lock. Any code path that needs both this gate
        /// and <see cref="CollectorLifecycle"/>'s internal lock must take this gate first
        /// (gate → CollectorLifecycle._lock). All current callers — DataCollector.Start/Stop/Dispose
        /// and SensorsStorage.Register — already do. Never acquire this gate while holding the
        /// CollectorLifecycle lock, or from inside a sensor/queue callback.
        /// </summary>
        internal object LifecycleGate => _lifecycleGate;

        private readonly CollectorOptions _options;

        public DataProcessor(CollectorOptions options, CollectorLifecycle lifecycle, object lifecycleGate, ICollectorScheduler scheduler, LoggerManager logger)
        {
            _options = options;
            _logger = logger;
            _lifecycle = lifecycle;
            _lifecycleGate = lifecycleGate ?? throw new ArgumentNullException(nameof(lifecycleGate));
            Scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
            _stopFlushTimeout = TimeSpan.FromTicks(Math.Min(Math.Max(options.RequestTimeout.Ticks, TimeSpan.FromSeconds(1).Ticks),
                                                            TimeSpan.FromSeconds(5).Ticks));

            SensorStorage  = new SensorsStorage(options, this, logger);

            _dataQueue     = new DataQueueProcessor(options, this, logger);
            _priorityQueue = new PriorityDataQueueProcessor(options, this, logger);
            _fileQueue     = new FileQueueProcessor(options, this, logger);
            _commandQueue  = new CommandQueueProcessor(options, this, logger);
            _logFolderReporter = new LogFolderReporter(options.DataSender, logger, () => _commandQueue.QueueCount > 0, AddError);
            // An error reported while the collector takes no values (before Start, between a Stop and the next Start)
            // is kept and put into Collector errors when the collector runs (#1772); the log gets it at once either way.
            _pendingErrors = new PendingCollectorErrors(() => _lifecycle.CanAcceptData, CollectorErrorsSink, options.MaxDeduplicatedMessages);
            _messageDeduplicator = new MessageDeduplicator(scheduler,
                                                           (msg, count) => { _logger.Error(MessageDeduplicator.BuildMessage(msg, count));
                                                                             _pendingErrors.Report(msg, count);
                                                                           }, options.ExceptionDeduplicatorWindow, options.MaxDeduplicatedMessages);
        }

        private readonly PendingCollectorErrors _pendingErrors;

        // The send of the Collector errors sensor, or null while the host has not added it. It returns true when a
        // stopped collector refused the value.
        private Func<string, bool> CollectorErrorsSink()
        {
            var sensor = DefaultSensors?.CollectorErrors;

            return sensor == null ? null : new Func<string, bool>(sensor.SendCollectorErrorRefusedByStoppedCollector);
        }

        /// <summary>For tests (#1772): the errors kept until the collector runs.</summary>
        internal PendingCollectorErrors PendingErrors => _pendingErrors;

        /// <summary>
        /// Called by the collector right after it has become Running (under its lifecycle gate, once its sensors are
        /// registered): sends to <c>Collector errors</c> the errors reported while it took no values (#1772). Never throws.
        /// </summary>
        internal void OnRunning() => _pendingErrors.Deliver();


        public bool Start()
        {
            Volatile.Write(ref _diagnosticsSuppressedFlag, 0);

            bool dataStarted = false, priorityStarted = false, fileStarted = false, commandStarted = false;

            try
            {
                dataStarted = _dataQueue.Start();
                priorityStarted = dataStarted && _priorityQueue.Start();
                fileStarted = priorityStarted && _fileQueue.Start();
                commandStarted = fileStarted && _commandQueue.Start();
            }
            catch (Exception)
            {
                // A queue that threw while starting: the ones started before it are not left running behind a
                // collector that reports Stopped.
                RollbackStartedQueues(dataStarted, priorityStarted, fileStarted, commandStarted);
                throw;
            }

            if (!commandStarted)
            {
                RollbackStartedQueues(dataStarted, priorityStarted, fileStarted, commandStarted);
                return false;
            }

            _logFolderReporter.Start();

            // Never throws: a table pipeline that cannot start says so through its sensors and reports.
            Tables?.Start();

            // Never throws: uploads of large files may run from now on.
            LargeFiles?.Start();

            return true;
        }

        public async Task InitAsync()
        {
            await SensorStorage.InitAsync().ConfigureAwait(false);

            // Every Start sends the module's log folder again, once its registrations are queued (#2118).
            SendLogFolder();

            await SensorStorage.StartAsync().ConfigureAwait(false);
        }


        // === The module's log folder (#2118 part 4) ===

        private readonly object _logFolderLock = new object();

        // Delivers the report apart from the command queue, so one the server does not take holds nothing else.
        private readonly LogFolderReporter _logFolderReporter;

        internal LogFolderReporter LogFolderReporter => _logFolderReporter;

        // The last folder accepted; null until one is.
        private string _logFolder;

        // The kinds declared with it (#2118 part 5b), copies the collector owns and never changes; null when it declares none.
        private List<LogKindDeclaration> _logKinds;

        /// <summary>
        /// Keeps the module's log folder and the kinds it declares and, while the collector starts or runs, sends them at
        /// once; a stopped collector sends them at its next Start. False, with the reason in the collector's errors, for a
        /// call that is refused: no module, a null or blank folder, a null kind or one whose name or mask is null or blank, kinds
        /// whose enumeration throws, a disposed collector. A refused call keeps the folder and kinds accepted before.
        /// </summary>
        internal bool ReportLogFolder(string folder, IEnumerable<LogKindDeclaration> kinds, string module)
        {
            string refusal = null;
            List<LogKindDeclaration> copies = null;

            if (string.IsNullOrWhiteSpace(module))
                refusal = "the collector has no module (set the module of the collector options)";
            else if (string.IsNullOrWhiteSpace(folder))
                refusal = "the folder is empty";
            else if (kinds != null)
            {
                // The caller's code runs here: what it throws is the reason of a refusal like any other.
                try
                {
                    refusal = CopyLogKinds(kinds, out copies);
                }
                catch (Exception ex)
                {
                    refusal = $"the kinds could not be read ({ex.GetType().Name}: {ex.Message})";
                }
            }

            if (refusal == null && _lifecycle.Status == CollectorStatus.Disposed)
                refusal = "the collector is disposed";

            if (refusal != null)
            {
                AddError($"The log folder was not reported: {refusal}.");
                return false;
            }

            // Under the lock with the hand-over, so two calls reach the reporter in the order they changed the folder.
            lock (_logFolderLock)
            {
                _logFolder = folder;
                _logKinds = copies;

                if (CanStartNewSensors)
                    _logFolderReporter.Send(BuildLogFolderRequest(folder, copies));
            }

            return true;
        }

        // Copies the caller's kinds in their order (null for none), so a later change of the caller's objects changes nothing
        // sent. The reason of a refusal, or null. Only what would make an obviously broken request is refused here; the server
        // checks the rest and refuses a bad kind alone.
        private static string CopyLogKinds(IEnumerable<LogKindDeclaration> kinds, out List<LogKindDeclaration> copies)
        {
            copies = null;
            var list = new List<LogKindDeclaration>();
            var index = 0;

            foreach (var kind in kinds)
            {
                if (kind == null)
                    return $"the declared kind {index} is null";

                if (string.IsNullOrWhiteSpace(kind.Name))
                    return $"the declared kind {index} has no name";

                if (string.IsNullOrWhiteSpace(kind.Mask))
                    return $"the declared kind {index} ({kind.Name}) has no mask";

                list.Add(new LogKindDeclaration
                {
                    Name = kind.Name,
                    Mask = kind.Mask,
                    StartPattern = kind.StartPattern,
                    Vrl = kind.Vrl,
                });

                ++index;
            }

            // Null, never empty: a report that declares no kind leaves the member out of the wire.
            copies = list.Count == 0 ? null : list;
            return null;
        }

        private void SendLogFolder()
        {
            lock (_logFolderLock)
            {
                if (_logFolder != null)
                    _logFolderReporter.Send(BuildLogFolderRequest(_logFolder, _logKinds));
            }
        }

        private LogFolderRequest BuildLogFolderRequest(string folder, List<LogKindDeclaration> kinds)
        {
            var computer = string.IsNullOrEmpty(_options.ComputerName) ? null : _options.ComputerName;

            return new LogFolderRequest
            {
                ComputerName = computer,
                Module = _options.Module,
                Folder = folder,
                // A list of its own per request; the kinds in it are the collector's copies, which nothing changes.
                Kinds = kinds == null ? null : new List<LogKindDeclaration>(kinds),
                Path = DefaultPrototype.BuildPath(computer, _options.Module),
            };
        }

        public Task StopAsync() => StopAsync(ShutdownMode.GracefulStop);

        public async Task StopAsync(ShutdownMode mode)
        {
            // Collect failures across phases so a single phase exception does not leave background queues running.
            // After all phases attempt to stop, rethrow as AggregateException so the caller knows the stop was degraded.
            var failures = new List<Exception>();

            // An upload of a large file is cut, not waited for (ADR-0022): it continues after the next Start. The cut runs
            // beside the value drain and is over (bounded, a few seconds at most) before this stop returns, so the file
            // connection is closed before the session.
            // The drain waits only until the routed values no begin was answered for are back in the file queue (as in the
            // native collector, whose stop gives them back before its drain), not for the close of the file connection; its
            // budget starts after that wait (#2128).
            // They are given back only once the file queue's loop is over (#2013): that loop would take one and send it, and
            // the cancellation of the queue's stop could cut that send after the server had stored it, for the drain to
            // send the value again.
            // A start rollback clears the queues without counting: there the large files' stop starts only after that, so a
            // value it gives back waits in the file queue for the next Start.
            var largeFiles = LargeFiles;
            var flush = mode.FlushAcceptedWork();
            var routedReleased = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileLoopOver = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var largeFilesStop = largeFiles != null && flush
                ? Task.Run(async () =>
                {
                    var stopped = largeFiles.StopUpload();

                    // Awaited, not waited: the queue's stop that ends it needs the thread pool too.
                    await fileLoopOver.Task.ConfigureAwait(false);

                    largeFiles.FinishStop(stopped, () => routedReleased.TrySetResult(true));
                })
                : Task.CompletedTask;

            if (largeFiles == null || !flush)
                routedReleased.TrySetResult(true);

            try
            {
                await TryStopPhase(() => SensorStorage.WaitForDynamicStartTasksAsync(), failures).ConfigureAwait(false);
                await TryStopPhase(() => SensorStorage.StopAsync(), failures).ConfigureAwait(false);

                if (flush)
                {
                    await StopWithFlushAsync(mode, Task.WhenAny(routedReleased.Task, largeFilesStop), fileLoopOver, failures).ConfigureAwait(false);
                }
                else
                {
                    await StopWithoutFlushAsync(mode, failures).ConfigureAwait(false);

                    if (largeFiles != null)
                        largeFilesStop = Task.Run(() => largeFiles.Stop());
                }
            }
            finally
            {
                // Set where the file queue's stop ends; here too, so the large files' stop never waits for a stop that failed.
                fileLoopOver.TrySetResult(true);
            }

            await TryStopPhase(() => largeFilesStop, failures).ConfigureAwait(false);

            ReportUnreportedOverflow();

            if (failures.Count > 0)
                throw new AggregateException("One or more phases of DataProcessor.StopAsync failed; remaining phases completed.", failures);
        }

        private async Task StopWithFlushAsync(ShutdownMode mode, Task routedReleased, TaskCompletionSource<bool> fileLoopOver, List<Exception> failures)
        {
            // Stop all queues so their processing loops exit; items remain in each queue's buffer
            // ready for a bounded flush. Each StopAsync returns whether the loop actually exited
            // within the request timeout — only the queues that exited cleanly are eligible for
            // flush below (an unresponsive sender would otherwise block flush against itself).
            // We pass the original ShutdownMode through so the queue's processing loop catches
            // observe the right PreserveCanceledPackages policy (graceful stop and terminal dispose
            // both re-enqueue the canceled package for the drain below; start-rollback drops it).
            //
            // The four loops are stopped together (#1659 A7): each wait is bounded by the mode's
            // stop timeout, and waiting for them one after another made a sender that ignores
            // cancellation cost four of those in a row.
            var dataStopped = false;
            var priorityStopped = false;
            var fileStopped = false;
            var commandStopped = false;

            var beforeLoopsStop = BeforeQueueLoopsStopForTests;

            if (beforeLoopsStop != null)
                await TryStopPhase(beforeLoopsStop, failures).ConfigureAwait(false);

            await Task.WhenAll(
                TryStopPhase(async () => dataStopped = await _dataQueue.StopAsync(mode).ConfigureAwait(false), failures),
                TryStopPhase(async () => priorityStopped = await _priorityQueue.StopAsync(mode).ConfigureAwait(false), failures),
                TryStopPhase(async () =>
                {
                    try
                    {
                        fileStopped = await _fileQueue.StopAsync(mode).ConfigureAwait(false);
                    }
                    finally
                    {
                        // The loop is over, or did not stop within its bound: the large files' stop may give its values back.
                        fileLoopOver.TrySetResult(true);
                    }
                }, failures),
                TryStopPhase(async () => commandStopped = await _commandQueue.StopAsync(mode).ConfigureAwait(false), failures),
                TryStopPhase(() => _logFolderReporter.StopAsync(mode.StopWaitTimeout(_options.RequestTimeout)), failures)).ConfigureAwait(false);

            // The large files' stop gives the routed values no begin was answered for back to the file queue once the file
            // queue's loop is over (#2013), and once the upload in progress, cut, is over (at most its stop bound, 1 s). The
            // drain's budget starts only after that (#2128), as in the native collector, whose drain window opens after
            // ReleaseRoutedLargeFiles: on a starved machine that wait took seconds, spent a Dispose's whole budget, and the
            // values just given back were discarded unsent. It ran beside the loops' stop above; its failures are collected
            // where StopAsync awaits it.
            await routedReleased.ConfigureAwait(false);

            // One budget for the whole drain (#1659 A7), as in the native collector: a stop must
            // not hold its host's restart for a budget per queue. A queue that finds the budget
            // spent sends nothing and its items are discarded and counted.
            using (var drainBudget = StopDrainBudget(GetFlushTimeout(mode)))
            {
                // The table blocks go on a connection of their own (ADR-0021 point 7): their drain runs beside the
                // value queues' under the same budget, so it does not make the stop longer.
                var budget = drainBudget.Token;
                var tables = Tables;

                // On a thread of its own: packing the last rows must not hold the value queues' drain back (#1846 review, item 4).
                var tablesDrain = tables != null ? Task.Run(() => tables.FlushAsync(budget)) : Task.CompletedTask;

                // Registrations first: the values behind them are of little use to a server that
                // was never told what those sensors are. Their package diagnostics are suppressed
                // like every diagnostic of a non-data flush (#1075, below).
                var suppressedBefore = Interlocked.Exchange(ref _diagnosticsSuppressedFlag, 1);

                // A failed registration send ends the drain of the registrations only: what the
                // command queue still holds is discarded, and the values below are still tried
                // (once, see valuesFailed). That is the native drain: it posts the pending
                // registrations once and drains the values whatever that post returned. Most
                // values of a stop belong to sensors the server has known for long, and the
                // attempt runs inside the same budget, so it cannot make the stop longer.
                //
                // A loop the stop gave up (it did not end within the stop's bound: on a busy host its continuation can
                // wait longer than that for a thread) is drained all the same once it has ended, if that is within the
                // budget (#2131). The native collector joins its worker before its drain, whatever that takes.
                if (!commandStopped)
                    commandStopped = await LoopEndedWithinAsync(_commandQueue.LoopEnded, _commandQueue.QueueName, budget).ConfigureAwait(false);

                if (commandStopped)
                    await FlushAndLogAsync(_commandQueue, drainBudget.Token, failures, drainEnded: false).ConfigureAwait(false);

                // Back to what it was, not to "recorded": a stop that found the boundary already
                // crossed must not reopen it for the flushes below.
                Volatile.Write(ref _diagnosticsSuppressedFlag, suppressedBefore);

                // The first failed value send ends the drain of this stop (#1747), as in the
                // native collector, where priority, data and file values share one queue: the
                // value queues behind the one that failed send nothing, and what they hold is
                // discarded and counted. The rule is the queues', so it holds for any sender.
                var valuesFailed = false;

                if (!priorityStopped)
                    priorityStopped = await LoopEndedWithinAsync(_priorityQueue.LoopEnded, _priorityQueue.QueueName, budget).ConfigureAwait(false);

                if (priorityStopped)
                    valuesFailed = await FlushAndLogAsync(_priorityQueue, drainBudget.Token, failures, valuesFailed).ConfigureAwait(false);

                // Not after a failed value send: the data queue would only be cleared, and waiting for its loop would
                // cost the stop the budget a failed send gives back (#1747).
                if (!dataStopped && !valuesFailed)
                    dataStopped = await LoopEndedWithinAsync(_dataQueue.LoopEnded, _dataQueue.QueueName, budget).ConfigureAwait(false);

                if (dataStopped)
                    valuesFailed = await FlushAndLogAsync(_dataQueue, drainBudget.Token, failures, valuesFailed).ConfigureAwait(false);

                // Self-diagnostics boundary (#1075). After the data/priority queues have drained their
                // accepted user data, any further diagnostic value generated by the file flush would
                // have nowhere safe to land — the data queue is no longer accepting writes, and a
                // later restart would otherwise see stale stop-cycle telemetry as the first emitted values.
                Volatile.Write(ref _diagnosticsSuppressedFlag, 1);

                // The routed values given back are in the file queue (awaited above, before the budget); the close of the
                // file connection is not waited for.
                if (fileStopped)
                    valuesFailed = await FlushAndLogAsync(_fileQueue, drainBudget.Token, failures, valuesFailed).ConfigureAwait(false);

                // Last, so a report takes no budget from a registration or a value; not to a server that has just failed one.
                if (!valuesFailed)
                    await TryStopPhase(() => _logFolderReporter.FlushAsync(budget), failures).ConfigureAwait(false);

                await TryStopPhase(() => tablesDrain, failures).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// For tests (#2013): awaited by a stop with a drain right before the loops of the value queues are stopped, so a
        /// test can hold the stop at the moment those loops still run.
        /// </summary>
        internal Func<Task> BeforeQueueLoopsStopForTests { get; set; }

        /// <summary>
        /// The budget of the stop drain (#2128): given the budget of this stop, returns the source whose cancellation
        /// ends the drain of every queue. A source that cancels itself after that budget; tests replace it to decide
        /// themselves when the budget is spent (never, or before the drain begins), where the clock of a starved machine
        /// would decide otherwise.
        /// </summary>
        internal Func<TimeSpan, CancellationTokenSource> StopDrainBudget { get; set; } = budget => new CancellationTokenSource(budget);

        /// <summary>For tests (#2128): the bound a stop waits for each queue's loop (<c>QueueProcessorBase.LoopStopWait</c>).</summary>
        internal Func<TimeSpan, TimeSpan> QueueLoopStopWait
        {
            set
            {
                _dataQueue.LoopStopWait = value;
                _priorityQueue.LoopStopWait = value;
                _fileQueue.LoopStopWait = value;
                _commandQueue.LoopStopWait = value;
            }
        }

        private async Task StopWithoutFlushAsync(ShutdownMode mode, List<Exception> failures)
        {
            // Start-rollback only: the StopAsync dispatch above routes both GracefulStop and
            // TerminalDispose to StopWithFlushAsync (because mode.FlushAcceptedWork() is true for
            // both), and the only mode for which it returns false is StartRollback. We keep the
            // `mode` parameter to plumb the right ShutdownMode.ClearOnStop semantics into each
            // queue's StopAsync — that's what discards leftovers without a flush phase.
            Volatile.Write(ref _diagnosticsSuppressedFlag, 1);

            var stopTasks = new[]
            {
                TryStopPhase(() => _dataQueue.StopAsync(mode).AsTask(), failures),
                TryStopPhase(() => _priorityQueue.StopAsync(mode).AsTask(), failures),
                TryStopPhase(() => _fileQueue.StopAsync(mode).AsTask(), failures),
                TryStopPhase(() => _commandQueue.StopAsync(mode).AsTask(), failures),
                TryStopPhase(() => _logFolderReporter.StopAsync(mode.StopWaitTimeout(_options.RequestTimeout)), failures),
                TryStopPhase(() => Tables != null ? Tables.StopWithoutFlushAsync() : Task.CompletedTask, failures),
            };
            await Task.WhenAll(stopTasks).ConfigureAwait(false);
        }

        // Drains one queue and discards, counted, what the drain left in it. With drainEnded the
        // queue sends nothing and is only cleared and counted. Returns true when the drain is
        // over for the queues that follow: it was already, or a send of this queue failed.
        private async Task<bool> FlushAndLogAsync(IQueueProcessor queue, CancellationToken drainBudget, List<Exception> failures, bool drainEnded)
        {
            await TryStopPhase(async () =>
            {
                // The items of a send the drain gave up are in no queue for the clear to find;
                // they are lost all the same and are counted with the discarded ones (#1748).
                var abandoned = 0;

                if (!drainEnded)
                {
                    var result = await queue.FlushAsync(drainBudget).ConfigureAwait(false);

                    drainEnded = result.SendFailed;
                    abandoned = result.Abandoned;
                }

                LogDiscardedItems(queue.ClearQueue() + abandoned, queue.QueueName);
            }, failures).ConfigureAwait(false);

            return drainEnded;
        }

        // Whether the loop of a queue the stop gave up has ended within the drain's budget (#2131). The file queue is not
        // waited for: the large files' stop gave its routed values back when the stop gave its loop up (#2013), and a
        // loop still running may take one of them.
        // A spent budget keeps the queue out of the drain even when the loop has ended by now: the drain would send none of
        // it and only clear it, where a queue left out keeps its items for the next Start.
        private async Task<bool> LoopEndedWithinAsync(Task loopEnded, string queueName, CancellationToken budget)
        {
            if (budget.IsCancellationRequested)
                return false;

            if (!loopEnded.IsCompleted)
            {
                var spent = Task.Delay(Timeout.Infinite, budget);

                if (await Task.WhenAny(loopEnded, spent).ConfigureAwait(false) != loopEnded)
                    return false;
            }

            _logger.Info($"{queueName} queue processor stopped after the stop had given it up; its queue is drained within the stop budget.");
            return true;
        }

        private TimeSpan GetFlushTimeout(ShutdownMode mode) =>
            mode == ShutdownMode.TerminalDispose ? mode.StopWaitTimeout(_stopFlushTimeout) : _stopFlushTimeout;

        private async Task TryStopPhase(Func<Task> phase, List<Exception> failures)
        {
            try
            {
                await phase().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error($"DataProcessor stop phase failed: {ex}");
                lock (failures)
                    failures.Add(ex);
            }
        }

        public void Dispose()
        {
            LargeFiles?.Dispose();

            // What is still in the file queue is lost with it: a value given back to it by a stop that had no drain (a
            // Dispose after a failed Start) or by the large files' Dispose. Said and counted once.
            var lost = 0;

            try { lost = _fileQueue?.ClearQueue() ?? 0; }
            catch (Exception) { }

            if (lost > 0)
            {
                _logger.Error($"{lost} file value(s) were dropped: the collector was disposed before they were sent.");
                EmitOverflowDrops(_fileQueue.QueueName, lost);
            }

            // What the other queues still hold was left by a stop that gave their loop up and did not see it end within its
            // budget, or by a collector that was never started: lost with them, said with its count (#2131).
            LogLeftAtDispose(_commandQueue);
            LogLeftAtDispose(_priorityQueue);
            LogLeftAtDispose(_dataQueue);

            Tables?.Dispose();
            _messageDeduplicator?.Dispose();
            _pendingErrors?.Dispose();
            SensorStorage?.Dispose();
            _dataQueue?.Dispose();
            _priorityQueue?.Dispose();
            _fileQueue?.Dispose();
            _commandQueue?.Dispose();
        }

        private void LogLeftAtDispose(IQueueProcessor queue)
        {
            if (queue == null)
                return;

            var left = 0;

            try { left = queue.ClearQueue(); }
            catch (Exception) { }

            LogDiscardedItems(left, queue.QueueName);
        }

        public void AddData(ISensor sender, SensorValueBase data)
        {
            HandleEnqueueResult(sender, EnqueueGated(_dataQueue, data), _dataQueue.QueueName);
        }

        public void AddData(ISensor sender, IEnumerable<SensorValueBase> items)
        {
            HandleEnqueueResult(sender, EnqueueGated(_dataQueue, items), _dataQueue.QueueName);
        }

        /// <summary>
        /// A value of a sensor into the data or the priority queue, with the outcome: what <see cref="AddData(ISensor, SensorValueBase)"/>
        /// and <see cref="AddPriorityData(ISensor, SensorValueBase)"/> do, for a caller that must know a refusal (#1772).
        /// </summary>
        internal EnqueueResult AddValue(ISensor sender, SensorValueBase data, bool priority)
        {
            EnqueueResult result;
            string queueName;

            if (priority)
            {
                result = EnqueueGated(_priorityQueue, data);
                queueName = _priorityQueue.QueueName;
            }
            else
            {
                result = EnqueueGated(_dataQueue, data);
                queueName = _dataQueue.QueueName;
            }

            HandleEnqueueResult(sender, result, queueName);
            return result;
        }

        public void AddPriorityData(ISensor sender, SensorValueBase data)
        {
            HandleEnqueueResult(sender, EnqueueGated(_priorityQueue, data), _priorityQueue.QueueName);
        }

        public void AddPriorityData(ISensor sender, IEnumerable<SensorValueBase> items)
        {
            HandleEnqueueResult(sender, EnqueueGated(_priorityQueue, items), _priorityQueue.QueueName);
        }

        public void AddCommand(ISensor sender, CommandRequestBase command)
        {
            HandleEnqueueResult(sender, EnqueueGated(_commandQueue, command), _commandQueue.QueueName);
        }

        public void AddCommand(ISensor sender, IEnumerable<CommandRequestBase> commands)
        {
            HandleEnqueueResult(sender, EnqueueGated(_commandQueue, commands), _commandQueue.QueueName);
        }

        public void AddFile(ISensor sender, FileSensorValue file)
        {
            HandleEnqueueResult(sender, EnqueueGated(_fileQueue, file), _fileQueue.QueueName);
        }

        /// <summary>
        /// A file value the large file uploader gave back (#1888: the file connection turned out to be missing on this
        /// session, its registration failed, or a stop came before its upload began): it goes the way of any file value again.
        /// Taken whatever the collector's state, as in the native collector, so the stop drain sends what a stop gave back.
        /// One the queue cannot take is dropped and counted under the file queue (the queue reports an overflow itself).
        /// </summary>
        internal void RequeueFile(FileSensorValue file)
        {
            var result = _fileQueue.EnqueueGivenBack(file);

            if (!result.IsAccepted)
                EmitOverflowDrops(_fileQueue.QueueName, 1 + result.DroppedCount);
        }

        /// <summary>A file value sent on the file connection that was not stored: counted where a dropped file value is.</summary>
        internal void ReportDroppedFileValues(int count) => EmitOverflowDrops(_fileQueue.QueueName, count);

        /// <summary>
        /// True when this collector sends over a transport another collector owns (it was
        /// created second from the same options). That transport reports its state to its
        /// owner, and says nothing at all while its owner is stopped or was never started, so
        /// here a package that waits for the transport is the queue's to report.
        /// </summary>
        internal bool TransportReportsElsewhere { get; set; }

        // Wraps each queue's typed Enqueue with the collector-wide lifecycle gate. When the
        // collector is not in an accepting state we surface RejectedCollectorNotAcceptingData
        // so the caller can distinguish a lifecycle reject from a queue-stopped reject — the
        // public AddXxx surface stays void, but internal tests/diagnostics now see the right
        // status instead of an opaque early return.
        private EnqueueResult EnqueueGated<TItem>(QueueProcessorBase<TItem> queue, TItem item)
        {
            if (!_lifecycle.CanAcceptData)
                return EnqueueResult.RejectedNotAccepting();

            return queue.Enqueue(item);
        }

        private EnqueueResult EnqueueGated<TItem>(QueueProcessorBase<TItem> queue, IEnumerable<TItem> items)
        {
            if (!_lifecycle.CanAcceptData)
                return EnqueueResult.RejectedNotAccepting();

            return queue.Enqueue(items);
        }

        public void AddException(string sensorPath, Exception ex)
        {
            var msg = $"Sensor: {sensorPath}, {ex}";
            _messageDeduplicator.AddMessage(msg);
        }

        /// <summary>
        /// Deduplicated error logging for the queue processing/flush loops. Retry-forever on a
        /// failure that repeats (e.g. server returns 4xx for a poison value) would otherwise
        /// produce one log entry per <see cref="CollectorOptions.PackageCollectPeriod"/> cycle;
        /// routing the identical error through <see cref="MessageDeduplicator"/> collapses the
        /// flood to one entry per dedup window while preserving the per-cycle retry behavior
        /// (which the ShutdownMode/PreserveCanceledPackages policy still relies on).
        /// </summary>
        public void AddQueueLoopError(string queueName, Exception ex)
        {
            // A package the sender failed is described by its report alone. Its stack trace
            // says nothing about the cause and differs between the first pass of the loop and
            // the later ones, and its item counts change from cycle to cycle; either in the key
            // made several entries of one failure (#1659 A4). The counts stay at Debug.
            string msg;

            if (ex is PackageSendFailedException failed)
            {
                msg = $"Queue: {queueName}, {failed.Report}";
                _logger.Debug($"Queue: {queueName}, {failed.Message}");
            }
            else
                msg = $"Queue: {queueName}, {ex}";

            _messageDeduplicator.AddMessage(msg);
        }

        /// <summary>
        /// A collector fault that is not tied to one sensor or queue (a failed send, a failed
        /// sample of a built-in source). Deduplicated like every other error: logged and posted
        /// to <c>Collector errors</c> once per window, with the repeat count when the window ends.
        /// </summary>
        public void AddError(string message)
        {
            _messageDeduplicator.AddMessage(message);
        }

        /// <summary>
        /// A package the server refused (4xx) on a queue that does not send a refusal again
        /// (#1659 A2). The items are gone, so this is reported like any other loss: an error in
        /// the log and in the <c>Collector errors</c> sensor, deduplicated so a host that keeps
        /// registering against a rejected key does not flood either (a repeat of the same text
        /// is counted and reported as "N times" when its window ends).
        /// </summary>
        public void ReportRejectedPackage(string queueName, string items, PackageSendingInfo info)
        {
            _messageDeduplicator.AddMessage(BuildRejectionMessage(queueName, items, info));
        }

        internal static string BuildRejectionMessage(string queueName, string items, PackageSendingInfo info) =>
            $"Queue: {queueName}, the server rejected {items} with status {info.StatusCode}; not sent again. {info.Error}";

        /// <summary>
        /// Diagnostic hook for callers that silently dropped a value because it failed validation
        /// (NaN/Infinity, null, status out of range, partial-bar stats outside [min, max], etc.).
        /// Emits at Debug level so producers do not flood the log when a noisy upstream keeps
        /// sending bad values; users who want visibility into dropped values enable Debug on
        /// their <see cref="HSMDataCollector.Logging.ICollectorLogger"/>.
        /// </summary>
        public void LogDroppedValue(string sensorPath, string reason)
        {
            _logger.Debug($"Sensor: {sensorPath}, value rejected: {reason}");
        }

        public void AddPackageInfo(string name, PackageInfo info)
        {
            if (Volatile.Read(ref _diagnosticsSuppressedFlag) == 1)
                return;

            if (info.ValuesCount != 0)
            {
                DefaultSensors.PackageProcessTimeSensor?.AddValue(name, info);
                DefaultSensors.PackageDataCountSensor?.AddValue(name, info);
            }
        }

        public void AddPackageSendingInfo(PackageSendingInfo info)
        {
            if (Volatile.Read(ref _diagnosticsSuppressedFlag) == 1)
                return;

            if (info.ContentSize != default)
                DefaultSensors.PackageSizeSensor?.AddValue(info);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void HandleEnqueueResult(ISensor sender, EnqueueResult result, string queueName)
        {
            // Rejected results are intentionally silent at this layer — CanAcceptData has already
            // gated the typical case, and a late callback that races a queue stop is logged via the
            // overflow sensor only if it actually evicted older items. The sender check breaks the
            // QueueOverflowSensor self-loop (its own AddValue lands in the data queue and could
            // re-trigger overflow reporting).
            if (!(sender is QueueOverflowSensor))
                EmitOverflowDrops(queueName, result.DroppedCount);
        }

        /// <summary>
        /// Issue #1088: surface evictions from the retry path. When a failed-retry item is dropped
        /// because the queue is at <see cref="CollectorOptions.MaxQueueSize"/>, the public
        /// AddXxx → HandleEnqueueResult path does not see it (re-enqueue is internal to the queue
        /// processor). Route it through the same QueueOverflowSensor so a sustained outage shows
        /// the lost-payload count instead of silently discarding old retries.
        ///
        /// Note: NOT gated on <see cref="_diagnosticsSuppressedFlag"/>. The field's own contract
        /// (see comment at declaration) explicitly carves overflow telemetry OUT of suppression —
        /// overflow IS data loss, and silencing it during the stop-flush window is exactly when
        /// the operator most needs the count. QueueOverflowSensor.AddValue is in-memory bar
        /// accumulation (no enqueue-back hazard at this layer), so it is safe past the boundary.
        /// </summary>
        public void ReportRequeueEviction(string queueName, int droppedCount) =>
            EmitOverflowDrops(queueName, droppedCount);

        bool ITableDiagnostics.CanAcceptData => CanAcceptData;

        /// <summary>
        /// Lost table rows go to the <c>Queue overflow</c> sensor under the queue "Table rows" while that sensor takes
        /// values: from its start until it has published its last bar of the run. False otherwise; the table pipeline then
        /// keeps them in its ledger, and its one stop line says them.
        /// </summary>
        bool ITableDiagnostics.TryReportDroppedRows(long rows)
        {
            if (rows <= 0)
                return true;

            var sensor = DefaultSensors?.QueueOverflowSensor;

            return sensor != null && rows <= int.MaxValue && sensor.TryAddValue(TablePipeline.DroppedRowsQueueName, (int)rows);
        }

        /// <summary>
        /// A large file not sent (refused, given up, unreadable) goes to the <c>Queue overflow</c> sensor under the queue
        /// "Large files" while that sensor takes values; it is said through the errors either way.
        /// </summary>
        internal bool TryReportDroppedLargeFiles(long files)
        {
            if (files <= 0)
                return true;

            var sensor = DefaultSensors?.QueueOverflowSensor;

            return sensor != null && files <= int.MaxValue && sensor.TryAddValue(HSMDataCollector.LargeFiles.LargeFileService.DroppedFilesQueueName, (int)files);
        }

        private void EmitOverflowDrops(string queueName, int droppedCount)
        {
            if (droppedCount <= 0)
                return;

            var sensor = DefaultSensors.QueueOverflowSensor;

            // Without the sensor the drops have nowhere to be counted; they are kept for the
            // stop report so the loss is never silent (#1659 A5, rule "no silent data loss").
            if (sensor != null)
                sensor.AddValue(queueName, droppedCount);
            else
                Interlocked.Add(ref _unreportedOverflow, droppedCount);
        }

        // Values evicted from a full queue while no Queue overflow sensor was registered.
        private long _unreportedOverflow;

        /// <summary>
        /// One line per run for the drops no sensor counted, at Error: it is the only report of
        /// that loss. Same wording as the native collector's stop line. Taken with an exchange,
        /// so a later run does not report this run's drops again.
        /// </summary>
        private void ReportUnreportedOverflow()
        {
            var lost = Interlocked.Exchange(ref _unreportedOverflow, 0);

            if (lost > 0)
                _logger.Error($"Collector stop: {lost} value(s) dropped from the full send queue during this run (Queue overflow sensor not registered).");

            // The table rows lost in the run that are in no published bar: one line, the only one about table rows.
            Tables?.ReportStopLine();
        }

        private void LogDiscardedItems(int count, string queueName)
        {
            // Info, not Error: discarding still-buffered values on a graceful shutdown is expected and
            // contracted (a stop must not block on a dead/slow transport) — it is not a fault.
            if (count > 0)
                _logger.Info($"{queueName} queue discarded {count} item(s) during collector shutdown.");
        }

        private void RollbackStartedQueues(bool dataStarted, bool priorityStarted, bool fileStarted, bool commandStarted)
        {
            if (commandStarted)
                _commandQueue.StopAsync(ShutdownMode.StartRollback).ConfigureAwait(false).GetAwaiter().GetResult();

            if (fileStarted)
                _fileQueue.StopAsync(ShutdownMode.StartRollback).ConfigureAwait(false).GetAwaiter().GetResult();

            if (priorityStarted)
                _priorityQueue.StopAsync(ShutdownMode.StartRollback).ConfigureAwait(false).GetAwaiter().GetResult();

            if (dataStarted)
                _dataQueue.StopAsync(ShutdownMode.StartRollback).ConfigureAwait(false).GetAwaiter().GetResult();
        }

    }
}
