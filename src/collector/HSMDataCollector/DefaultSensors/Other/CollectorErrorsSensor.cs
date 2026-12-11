using System;
using HSMDataCollector.Extensions;
using HSMDataCollector.Options;
using HSMSensorDataObjects;
using HSMSensorDataObjects.SensorRequests;

namespace HSMDataCollector.DefaultSensors.Other
{
    internal class CollectorErrorsSensor : SensorBase<string, NoDisplayUnit>
    {
        public CollectorErrorsSensor(InstantSensorOptions options) : base(options) { }


        public void SendCollectorError(string error) => SendValue(error);

        /// <summary>
        /// <see cref="SendCollectorError"/> that returns true when the collector or its queue refused the value because
        /// it no longer takes values (#1772): the error is then kept for the next Start.
        /// </summary>
        internal bool SendCollectorErrorRefusedByStoppedCollector(string error)
        {
            if (error == null)
                return false;

            try
            {
                return SendValueRefusedByStoppedCollector(GetSensorValue(error).Complete(string.Empty, SensorStatus.Ok));
            }
            catch (Exception ex)
            {
                HandleException(ex);
                return false;
            }
        }
    }
}
