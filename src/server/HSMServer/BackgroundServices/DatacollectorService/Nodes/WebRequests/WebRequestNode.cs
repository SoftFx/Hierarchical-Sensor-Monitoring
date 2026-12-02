using System.Collections.Generic;
using System.Linq;
using HSMDataCollector.Core;
using HSMDataCollector.Options;
using HSMDataCollector.PublicInterface;
using HSMSensorDataObjects.SensorRequests;

namespace HSMServer.BackgroundServices;

// The four rate sensors that count one client of the public Sensor API under
// "Clients/<product>/<key>/<collector name>", built by ClientStatisticsSensors.
//
// A sealed class, not a record: it holds sensor instances, and structural
// equality would be meaningless here.
internal sealed class WebRequestNode
{
    private const double KbDivisor = 1 << 10;

    internal const string RequestPerSecondNode = "Clients requests count";
    internal const string RecvSensorsNode = "Sensors updates";
    internal const string SentBytesNode = "Traffic Out";
    internal const string RecvBytesNode = "Traffic In";

    private readonly IInstantValueSensor<double> _receiveSensors;
    private readonly IInstantValueSensor<double> _receiveBytes;
    private readonly IInstantValueSensor<double> _sentBytes;
    private readonly IInstantValueSensor<double> _rps;


    // The node's path under the self-monitoring product: "<product>/<key>/<collector name>"
    // for a client, "_Total" for the aggregate.
    internal string Path { get; }

    // The full paths of the four sensors, relative to the self-monitoring product.
    internal IReadOnlyList<string> SensorPaths { get; }


    internal WebRequestNode(IDataCollector collector, string path)
    {
        Path = path;

        SensorPaths = new[] { RecvSensorsNode, RecvBytesNode, SentBytesNode, RequestPerSecondNode }.Select(BuildSensorPath).ToList();

        _receiveSensors = collector.CreateRateSensor(BuildSensorPath(RecvSensorsNode), new RateSensorOptions
        {
            Alerts = [],
            EnableForGrafana = true,
            Description = "Number of sensors that were updated from client."
        });

        _receiveBytes = collector.CreateRateSensor(BuildSensorPath(RecvBytesNode), new RateSensorOptions
        {
            Alerts = [],
            SensorUnit = Unit.KBytes_sec,
            EnableForGrafana = true,
            Description = "Number of KB that were received from client via server public API."
        });

        _sentBytes = collector.CreateRateSensor(BuildSensorPath(SentBytesNode), new RateSensorOptions
        {
            Alerts = [],
            SensorUnit = Unit.KBytes_sec,
            EnableForGrafana = true,
            Description = "Number of KB that were sent from server to client via server public API."
        });

        _rps = collector.CreateRateSensor(BuildSensorPath(RequestPerSecondNode), new RateSensorOptions
        {
            Alerts = [],
            EnableForGrafana = true,
            Description = "Total number of public API client requests."
        });
    }


    private string BuildSensorPath(string sensorName) => $"{ClientStatisticsSensors.ClientsRoot}/{Path}/{sensorName}";


    // One request with its body size: an HTTP request (Content-Length) or one request
    // frame of a collector session.
    public void AddRequestData(long? bodyBytes)
    {
        _rps.AddValue(1);
        _receiveBytes.AddValue((bodyBytes ?? 0) / KbDivisor);
    }

    // The size of one answer: an HTTP response (Content-Length) or one session frame.
    public void AddResponseResult(long? bodyBytes)
    {
        _sentBytes.AddValue((bodyBytes ?? 0) / KbDivisor);
    }

    public void AddReceiveData(int count)
    {
        if (count != 0)
            _receiveSensors.AddValue(count);
    }
}
