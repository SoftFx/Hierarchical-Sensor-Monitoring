using System;
using System.Threading;
using System.Threading.Tasks;
using HSMDataCollector.DefaultSensors.Windows.Process;
using HSMDataCollector.Options;


namespace HSMDataCollector.DefaultSensors.Windows
{
#if !NET6_0_OR_GREATER
    public sealed class WindowsProcessTimeInGC : WindowsTimeInGCBase
    {
        protected override string InstanceName => ProcessInfo.CurrentProcessName;


        internal WindowsProcessTimeInGC(BarSensorOptions options) : base(options) { }
    }
#else
    public sealed class WindowsProcessTimeInGC : DoubleBarPublicSensor
    {
        // time-in-gc is a polling counter: each payload's Mean is the runtime's "% time in GC
        // since the last GC" at the moment of the poll, so asking for it every bar tick gives
        // the bar the same samples the net472 build reads from the performance counter (#2020).
        private readonly double _counterIntervalSec;

        private ProcessEventListener _listener;


        internal WindowsProcessTimeInGC(BarSensorOptions options) : base(options)
        {
            _counterIntervalSec = options.BarTickPeriod.TotalSeconds;
        }


        public override ValueTask<bool> InitAsync()
        {
            try
            {
                DisposeListener();

                _listener = new ProcessEventListener(_counterIntervalSec);
                _listener.OnTimeInGC += OnTimeInGC;
            }
            catch (Exception ex)
            {
                HandleException(new Exception($"Error initializing performance counter: {WindowsTimeInGCBase.Category}/{WindowsTimeInGCBase.Counter} instance {ProcessInfo.CurrentProcessName}: {ex}"));

                return new ValueTask<bool>(false);
            }

            return base.InitAsync();
        }

        public override ValueTask StopAsync()
        {
            DisposeListener();

            return base.StopAsync();
        }

        // A sensor disposed without a collector Stop must release the listener too.
        protected override ValueTask DisposeAsyncCore()
        {
            DisposeListener();

            return base.DisposeAsyncCore();
        }

        private void DisposeListener()
        {
            var listener = Interlocked.Exchange(ref _listener, null);

            if (listener == null)
                return;

            listener.OnTimeInGC -= OnTimeInGC;
            listener.Dispose();
        }

        private void OnTimeInGC(double value) => AddValue(value);

    }
#endif
}
