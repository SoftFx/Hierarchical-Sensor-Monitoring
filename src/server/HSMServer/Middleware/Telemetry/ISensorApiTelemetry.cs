using HSMServer.BackgroundServices;
using HSMServer.Core.Model;

namespace HSMServer.Middleware.Telemetry
{
    // The self-monitoring counters of the public Sensor API ("Clients/..." sensors of the
    // server's own product). An interface so the HTTP pipeline, the ingestion service and
    // the collector session share one way to count, and so tests can run the real
    // pipeline without the server's self-monitoring collector.
    //
    // Every method counts into the "_Total" node and, when `caller` is not null, into the
    // client's own node (product/key/client name). The client is handed over as a whole, not
    // as a path: whether it still has a node depends on its key being in the tree (see
    // ClientStatisticsSensors).
    public interface ISensorApiTelemetry
    {
        // One request arrived: an HTTP request, or one request frame of a session.
        void AddRequest(PublicApiRequestInfo caller, long? bodyBytes);

        // One answer left: an HTTP response, or one frame the server wrote to a session.
        void AddResponse(PublicApiRequestInfo caller, long? bodyBytes);

        // Sensor values accepted for storing.
        void AddReceivedValues(PublicApiRequestInfo caller, int count);
    }


    internal sealed class SensorApiTelemetry(DataCollectorWrapper collector) : ISensorApiTelemetry
    {
        private readonly ClientStatisticsSensors _statistics = collector.WebRequestsSensors;


        public void AddRequest(PublicApiRequestInfo caller, long? bodyBytes)
        {
            _statistics.Total.AddRequestData(bodyBytes);
            _statistics[caller]?.AddRequestData(bodyBytes);
        }

        public void AddResponse(PublicApiRequestInfo caller, long? bodyBytes)
        {
            _statistics.Total.AddResponseResult(bodyBytes);
            _statistics[caller]?.AddResponseResult(bodyBytes);
        }

        public void AddReceivedValues(PublicApiRequestInfo caller, int count)
        {
            _statistics[caller]?.AddReceiveData(count);
            _statistics.Total.AddReceiveData(count);
        }
    }
}
