using HSMDataCollector.Logging;
using HSMDataCollector.SyncQueue.Data;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace HSMDataCollector.Core
{
    /// <summary>
    /// Sends the module's log folder report (#2118) apart from the command queue, so a report the server does not take
    /// never waits ahead of a registration or a value: each attempt is a request of its own on a task of its own.
    /// <para>
    /// One report waits at most, the latest. A 4xx is final. After no answer or any 5xx it is sent again in
    /// <see cref="FirstRetryDelay"/>, then twice as long after each failure, up to <see cref="MaxRetryDelay"/>, for as long
    /// as the collector runs: a server that restarts still gets it, and one that answers 500 for good (HSMServer before
    /// 3.43.0, which does not know the command) is asked ever more rarely. Each status is said once per report. Nothing runs
    /// in a collector that reports no folder. The native collector has the same rule and numbers.
    /// </para>
    /// </summary>
    internal sealed class LogFolderReporter
    {
        internal static readonly TimeSpan DefaultFirstRetryDelay = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan DefaultMaxRetryDelay = TimeSpan.FromMinutes(30);

        // How long an attempt lets the registrations that wait in the command queue go first.
        private static readonly TimeSpan RegistrationsWait = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RegistrationsPoll = TimeSpan.FromMilliseconds(50);

        private const string DrainEnded = "The time of the stop ended first.";

        private readonly IDataSender _sender;
        private readonly ICollectorLogger _logger;
        private readonly Func<bool> _registrationsWaiting;
        private readonly Action<string> _reportError;

        private readonly object _lock = new object();

        // The statuses already said for the pending report; 0 for no answer.
        private readonly HashSet<int> _said = new HashSet<int>();

        // The report that waits to be delivered, or null; _version changes with every new one.
        private LogFolderRequest _pending;
        private int _version;

        // The attempts made to deliver the pending report, one in flight included; not one the stop cut before anything of
        // it was given to the connection.
        private int _attempts;

        // The current run, between Start and Stop. A loop of an earlier run changes nothing.
        private CancellationTokenSource _run;
        private Task _loop = Task.CompletedTask;
        private bool _looping;

        // Completed when a new report replaces the pending one: it does not wait out the delay of the old one.
        private TaskCompletionSource<bool> _replaced;


        internal LogFolderReporter(IDataSender sender, ICollectorLogger logger, Func<bool> registrationsWaiting, Action<string> reportError)
        {
            _sender = sender;
            _logger = logger;
            _registrationsWaiting = registrationsWaiting;
            _reportError = reportError;
        }


        /// <summary>The pause after the first failed attempt; tests replace it.</summary>
        internal TimeSpan FirstRetryDelay { get; set; } = DefaultFirstRetryDelay;

        /// <summary>The longest pause between two attempts; tests replace it.</summary>
        internal TimeSpan MaxRetryDelay { get; set; } = DefaultMaxRetryDelay;

        /// <summary>For tests: no attempt is made while the collector runs, so the stop drain makes the first one.</summary>
        internal bool HoldAttemptsForTests { get; set; }

        /// <summary>The pause after <paramref name="failures"/> failed attempts (1 for the first).</summary>
        internal static TimeSpan DelayAfter(int failures, TimeSpan first, TimeSpan max)
        {
            var delay = first;

            for (var i = 1; i < failures && delay < max; i++)
                delay = TimeSpan.FromTicks(delay.Ticks * 2);

            return delay < max ? delay : max;
        }


        internal void Start()
        {
            lock (_lock)
            {
                _run = new CancellationTokenSource();
                _pending = null; // the Start sends the folder that is kept again (DataProcessor.InitAsync)
                _looping = false;
                _loop = Task.CompletedTask; // a loop of an earlier run that outlived its stop is not this run's
            }
        }

        /// <summary>Takes the report as the one to deliver, in place of one that still waits, and sends it at once.</summary>
        internal void Send(LogFolderRequest request)
        {
            lock (_lock)
            {
                if (_run == null)
                    return;

                _pending = request;
                _version++;
                _attempts = 0;
                _said.Clear();
                _replaced?.TrySetResult(true);

                if (_looping)
                    return;

                var run = _run;

                _looping = true;
                _loop = Task.Run(() => RunAsync(run));
            }
        }

        /// <summary>
        /// Ends the retries of this run: a wait is over at once, a request in flight is cancelled and waited for at most
        /// <paramref name="timeout"/> (a sender may ignore cancellation).
        /// </summary>
        internal async Task StopAsync(TimeSpan timeout)
        {
            CancellationTokenSource run;
            Task loop;

            lock (_lock)
            {
                run = _run;
                loop = _loop;
                _run = null;
            }

            if (run == null)
                return;

            run.Cancel();

            // The loop uses the token until it ends (it makes linked sources from it), and it may outlive the wait below. An
            // earlier loop of this run that is still saying its last answer uses it no more.
            _ = loop.ContinueWith(_ => run.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            using (var waited = new CancellationTokenSource())
            {
                await Task.WhenAny(loop, Task.Delay(timeout, waited.Token)).ConfigureAwait(false);
                waited.Cancel();
            }
        }

        /// <summary>
        /// The report's part of the stop drain, after the registrations and the values: one attempt for a report that has
        /// had none yet, within the drain's budget. An attempt the stop cut before anything of it was given to the connection
        /// is none. A report that waits for a retry, or whose request may have left when the stop cut it, is left to the next
        /// Start: it does not go twice in one stop, and a server that never answers it does not make the stop longer. One the
        /// server does not take here waits for the next Start too, and the error says so.
        /// </summary>
        internal async Task FlushAsync(CancellationToken budget)
        {
            LogFolderRequest request;

            lock (_lock)
            {
                request = _attempts == 0 ? _pending : null;
                _pending = null;
            }

            if (request == null || budget.IsCancellationRequested)
                return;

            var attempt = SendOnceAsync(request, budget);
            PackageSendingInfo info;

            // A sender that ignores the cancellation does not hold the stop; SendOnceAsync never throws.
            if (await Task.WhenAny(attempt, Task.Delay(Timeout.Infinite, budget)).ConfigureAwait(false) != attempt)
                info = _sender is ICollectorTransport ? PackageSendingInfo.NotSent(DrainEnded) : new PackageSendingInfo(0, null, DrainEnded);
            else if (await attempt.ConfigureAwait(false) is PackageSendingInfo answer)
                info = answer;
            else
                return;

            SayPathRefusal(request, info);

            if (info.Error != null)
                Say(request, info, inStopDrain: true);
        }


        private async Task RunAsync(CancellationTokenSource run)
        {
            var token = run.Token;

            try
            {
                while (true)
                {
                    await WaitForTurnAsync(token).ConfigureAwait(false);

                    LogFolderRequest request;
                    int version;

                    lock (_lock)
                    {
                        if (!ReferenceEquals(_run, run))
                            return;

                        request = _pending;
                        version = _version;
                        _attempts++;
                    }

                    if (!(await SendOnceAsync(request, token).ConfigureAwait(false) is PackageSendingInfo info))
                    {
                        // Only a stop cancels the token: the report is as it was before this attempt, for the drain.
                        lock (_lock)
                        {
                            if (version == _version)
                                _attempts--;
                        }

                        return;
                    }

                    SayPathRefusal(request, info);

                    var taken = info.Error == null;
                    var say = false;
                    TimeSpan pause;
                    Task replaced;

                    lock (_lock)
                    {
                        // Cut by the stop: said by nobody, and the drain does not make it again.
                        if (!ReferenceEquals(_run, run))
                            return;

                        // A newer report came meanwhile: the answer is not about it, and it goes now.
                        if (version != _version)
                            continue;

                        say = !taken && _said.Add(info.StatusCode ?? 0);

                        if (taken || info.IsRejected)
                        {
                            _pending = null;
                            _looping = false;
                        }

                        pause = DelayAfter(_attempts, FirstRetryDelay, MaxRetryDelay);
                        _replaced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        replaced = _replaced.Task;
                    }

                    if (say)
                        Say(request, info);

                    if (taken || info.IsRejected)
                        return;

                    using (var waited = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        await Task.WhenAny(Task.Delay(pause, waited.Token), replaced).ConfigureAwait(false);
                        waited.Cancel();
                    }

                    token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // Nothing above is expected to throw; the report is then left to the next report or Start.
                lock (_lock)
                {
                    if (ReferenceEquals(_run, run))
                        _looping = false;
                }

                _reportError($"The log folder report stopped: {ex}");
            }
        }

        // An attempt needs a connection where the transport keeps one (the session reports its own state), and lets the
        // registrations that wait go first, for a bounded time: one the server keeps refusing does not hold the report.
        private async Task WaitForTurnAsync(CancellationToken token)
        {
            if (HoldAttemptsForTests)
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);

            if (_sender is ICollectorTransport transport)
                await transport.WaitForConnectionAsync(token).ConfigureAwait(false);

            var waited = Stopwatch.StartNew();

            while (_registrationsWaiting() && waited.Elapsed < RegistrationsWait)
                await Task.Delay(RegistrationsPoll, token).ConfigureAwait(false);
        }

        // A request of its own: a server that does not know the command refuses everything in the request with it.
        // Null when the token cut it before anything of it was given to the connection.
        private async Task<PackageSendingInfo?> SendOnceAsync(LogFolderRequest request, CancellationToken token)
        {
            if (token.IsCancellationRequested)
                return null;

            try
            {
                return await _sender.SendCommandAsync(new CommandRequestBase[] { request }, token).ConfigureAwait(false);
            }
            catch (SendNotStartedException)
            {
                return null;
            }
            catch (Exception ex)
            {
                return new PackageSendingInfo(0, null, PackageSendingInfo.DescribeException(ex));
            }
        }

        // A server that takes the command refuses the report, or a kind of it, in the per-path errors of a 200, which is
        // final like any answer but a 5xx. Nothing else says it: the sender leaves this one to the reporter.
        private void SayPathRefusal(LogFolderRequest request, PackageSendingInfo info)
        {
            if (info.PathErrors != null && info.PathErrors.TryGetValue(request.Path, out var refusal))
                _reportError($"The server refused the log folder report of {request.Path}: {refusal}");
        }

        // The same words as the native collector's. After the stop drain nothing sends the report again but the next Start.
        private void Say(LogFolderRequest request, PackageSendingInfo info, bool inStopDrain = false)
        {
            if (info.IsRejected)
            {
                _reportError($"The server refused the log folder report of {request.Path}: HTTP {info.StatusCode}. A server that predates log folder reports does not take them; it is not sent again until the next Start or report. {info.Error}");
                return;
            }

            var again = inStopDrain
                ? "It is sent again at the next Start; HSMServer before 3.43.0 never takes it."
                : $"It is sent again, ever more rarely (up to every {MaxRetryDelay.TotalMinutes:0} min), until the server takes it; HSMServer before 3.43.0 never does.";
            var message = $"The server did not take the log folder report of {request.Path}: {(info.StatusCode is int status ? $"HTTP {status}" : "no answer")}. {again} {info.Error}";

            // No session, or no ack on one: the session reports that itself.
            if (info.IsTransportDown)
                _logger?.Debug(message);
            else
                _reportError(message);
        }
    }
}
