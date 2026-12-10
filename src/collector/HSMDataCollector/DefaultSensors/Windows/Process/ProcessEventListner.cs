using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;

namespace HSMDataCollector.DefaultSensors.Windows.Process
{
    internal sealed class ProcessEventListener : EventListener
    {
        private const string RuntimeSourceName = "System.Runtime";
        private const string CountersEventName = "EventCounters";
        private const string TimeInGcCounterName = "time-in-gc";
        private const string CounterIntervalArgument = "EventCounterIntervalSec";

        // The default BarSensorOptions.BarTickPeriod: the sampling period of the net472
        // performance-counter build of the same sensor.
        internal const double DefaultCounterIntervalSec = 5;
        internal const double MinCounterIntervalSec = 1;

        // Field initializers run before the base constructor, which already calls
        // OnEventSourceCreated for every existing source (System.Runtime included).
        private readonly object _enableLock = new object();
        private readonly List<EventSource> _pendingSources = new List<EventSource>();

        // Zero until the constructor body runs.
        private double _counterIntervalSec;

        public event Action<double> OnTimeInGC;


        internal ProcessEventListener() : this(DefaultCounterIntervalSec) { }

        // The runtime publishes its EventCounters (time-in-gc among them) only to a listener that
        // asks for a publishing interval (#2020): enabled without one, the source stays silent.
        internal ProcessEventListener(double counterIntervalSec)
        {
            EventSource[] pending;

            lock (_enableLock)
            {
                _counterIntervalSec = NormalizeInterval(counterIntervalSec);
                pending = _pendingSources.ToArray();
                _pendingSources.Clear();
            }

            foreach (var source in pending)
                EnableCounters(source);
        }


        internal static double NormalizeInterval(double counterIntervalSec) =>
            double.IsNaN(counterIntervalSec) || counterIntervalSec < MinCounterIntervalSec ? MinCounterIntervalSec : counterIntervalSec;

        protected override void OnEventSourceCreated(EventSource source)
        {
            // Runs while another component's EventSource is being constructed, possibly on a
            // runtime-owned thread — a throw here must not escape (#1102-A2).
            try
            {
                if (!RuntimeSourceName.Equals(source?.Name, StringComparison.Ordinal))
                    return;

                lock (_enableLock)
                {
                    // Called from the base constructor: the interval is not known yet, the
                    // constructor enables the source.
                    if (_counterIntervalSec <= 0)
                    {
                        _pendingSources.Add(source);
                        return;
                    }
                }

                EnableCounters(source);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"{nameof(ProcessEventListener)} failed to enable events for source '{source?.Name}': {ex}");
            }
        }

        private void EnableCounters(EventSource source)
        {
            try
            {
                var arguments = new Dictionary<string, string>
                {
                    [CounterIntervalArgument] = _counterIntervalSec.ToString(CultureInfo.InvariantCulture),
                };

                // Counter payloads are written at LogAlways, which every level admits; Critical
                // keeps the source's other events out of this listener.
                EnableEvents(source, EventLevel.Critical, EventKeywords.All, arguments);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"{nameof(ProcessEventListener)} failed to enable events for source '{source?.Name}': {ex}");
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // EventListener callbacks run on whatever thread writes the event, including
            // runtime-owned threads — nothing may escape (#1102-A2).
            try
            {
                ProcessEventCounters(eventData?.EventName, eventData?.Payload);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"{nameof(ProcessEventListener)} failed to process event '{eventData?.EventName}': {ex}");
            }
        }

        // Callback body extracted from OnEventWritten for direct adversarial testing (#1103):
        // EventName can be null (a known EventSource case), counter payload dictionaries can miss
        // keys or carry unexpected value types.
        internal void ProcessEventCounters(string eventName, IEnumerable<object> payload)
        {
            if (!CountersEventName.Equals(eventName, StringComparison.Ordinal) || payload == null)
                return;

            foreach (var item in payload)
            {
                if (item is IDictionary<string, object> eventPayload)
                {
                    UpdateTimeInGc(eventPayload);
                }
            }
        }


        private void UpdateTimeInGc(IDictionary<string, object> eventPayload)
        {
            if (!eventPayload.TryGetValue("Name", out var name) || !TimeInGcCounterName.Equals(name as string, StringComparison.Ordinal))
                return;

            if (eventPayload.TryGetValue("Mean", out var mean) && mean is double value)
                OnTimeInGC?.Invoke(value);
        }
    }
}
