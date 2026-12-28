using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using HSMServer.Core;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Model.TreeViewModel;
using HSMServer.Extensions;
using HSMServer.Middleware;
using HSMCommon.Model;
using NLog;


namespace HSMServer.Controllers.GrafanaDatasources.JsonSource
{
    [ApiController]
    [ApiExplorerSettings(GroupName = "Grafana (JSON)")]
    [Route("grafana/[controller]/[action]")]
    public class JsonDatasourceController : ControllerBase
    {
        private const string KeyRequired = "An access key is required";
        private const string ForeignProduct = "The chosen product is not the product of the key.";
        private const string ForeignSensor = "The chosen sensor is not in the product of the key.";

        private readonly Logger _logger = LogManager.GetCurrentClassLogger();

        private readonly JsonSerializerOptions _options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly ITreeValuesCache _cache;
        private readonly TreeViewModel _tree;


        public JsonDatasourceController(ITreeValuesCache cache, TreeViewModel tree)
        {
            _cache = cache;
            _tree = tree;
        }


        /// <summary>
        /// with 200 status code response. Used for "Test connection" on the datasource config page.
        /// </summary>
        [HttpGet]
        [ActionName("")]
        public ActionResult<bool> TestConnection() => TryGetReader(out _, out var message) ? true : Refuse(message);


        /// <summary>
        /// to return available Products
        /// </summary>
        [HttpPost]
        [ActionName("metrics")]
        public ActionResult<string> GetMetrics(MetricsRequest _)
        {
            if (!TryGetReader(out var reader, out var message))
                return Refuse(message);

            var metrics = new List<Metric>(1) { new(reader.Product.DisplayName, reader.Product.Id) };

            return JsonSerializer.Serialize(metrics, _options);
        }


        /// <summary>
        /// to return a list of metric payload options (Sensors paths and data formats).
        /// </summary>
        [HttpPost]
        [ActionName("metric-payload-options")]
        public ActionResult<string> GetOptions(MetricPayloadOptionsRequest request)
        {
            if (!TryGetReader(out var reader, out var message))
                return Refuse(message);

            List<PayloadOption> options;

            switch (request.Name)
            {
                case Metric.SensorsPayloadName:
                    // The product of the key only: the metric is one of the ids `metrics` named for this key.
                    if (!Guid.TryParse(request.Metric, out var productId) || productId != reader.Product.Id)
                        return Refuse(ForeignProduct);

                    options = GetSensorsOptions(productId);
                    break;

                case Metric.TypePayloadName:
                    // Only the sensor is looked at: the server reads nothing from the metric beside it.
                    if (TryGetSensor(request.Payload.Sensor, out var sensor) && !IsOfKey(sensor, reader))
                        return Refuse(ForeignSensor);

                    options = GetDataTypeOptions(request.Payload.Sensor);
                    break;

                default:
                    throw new Exception($"Usupported option {request.Name}");
            }

            return JsonSerializer.Serialize(options, _options);
        }


        /// <summary>
        /// to return panel data or annotations
        /// </summary>
        [HttpPost]
        [ActionName("query")]
        public async Task<ActionResult<string>> ReadHistory(QueryHistoryRequest request)
        {
            if (!TryGetReader(out var reader, out var message))
                return Refuse(message);

            // Every target is checked before any history is read: a sensor of another product
            // refuses the whole request, as the Sensor API refuses a path outside the product of the key.
            foreach (var target in request.Targets)
                if (target.Payload.IsFull && TryGetSensor(target.Payload.Sensor, out var named) && !IsOfKey(named, reader))
                    return Refuse(ForeignSensor);

            var historyResponse = new List<object>(1 << 2);

            foreach (var target in request.Targets)
            {
                var sensorId = target.Payload.Sensor;

                if (target.Payload.IsFull && TryGetSensor(sensorId, out var sensor) && sensor.Integration.HasGrafana())
                {
                    var sensorData = await GetSensorValues(request, sensor);

                    object sensorHistory = target.Payload.Type switch
                    {
                        PayloadOption.PointsDataTypeLabel => DataToResponse<HistoryDatapointsResponse>(sensorData, sensorId),
                        PayloadOption.TableDataTypeLabel => sensor.Type switch
                        {
                            SensorType.IntegerBar or SensorType.DoubleBar => DataToResponse<BarHistoryTableResponse>(sensorData, sensorId),
                            _ => DataToResponse<SimpleHistoryTableResponse>(sensorData, sensorId),
                        },
                        _ => null,
                    };

                    if (sensorHistory != null)
                        historyResponse.Add(sensorHistory);
                }
            }

            return JsonSerializer.Serialize(historyResponse, _options);
        }


        private static T DataToResponse<T>(List<BaseValue> rawData, string target) where T : BaseHistoryResponse, new()
        {
            var response = new T()
            {
                Target = target,
            };

            return (T)response.FillRows(rawData);
        }

        private List<PayloadOption> GetSensorsOptions(Guid productId)
        {
            var sensors = _tree.GetAllNodeSensors(productId);
            var options = new List<PayloadOption>(sensors.Count);

            foreach (var sensorId in sensors)
                if (_tree.Sensors.TryGetValue(sensorId, out var sensor) && sensor.Integration.HasGrafana())
                    options.Add(new PayloadOption(sensor.Path, sensorId.ToString()));

            return options;
        }

        private List<PayloadOption> GetDataTypeOptions(string sensorRawId)
        {
            var options = new List<PayloadOption>(2);

            if (TryGetSensor(sensorRawId, out var sensor))
            {
                if (sensor.IsDatapointFormatSupported)
                    options.Add(new PayloadOption(PayloadOption.PointsDataTypeLabel));

                if (sensor.IsTableFormatSupported)
                    options.Add(new PayloadOption(PayloadOption.TableDataTypeLabel));
            }

            return options;
        }

        private bool TryGetSensor(string rawId, out SensorNodeViewModel sensor)
        {
            sensor = default;

            return Guid.TryParse(rawId, out var sensorId) && _tree.Sensors.TryGetValue(sensorId, out sensor);
        }

        // Who is asking (#2211): the key of the Key header with its product, resolved by the telemetry
        // middleware, which answers an unknown, blocked, expired or master key with 406 before an action
        // runs. The data source only reads, so the key must be allowed to read sensor data.
        private bool TryGetReader(out PublicApiRequestInfo reader, out string message)
        {
            reader = null;
            message = null;

            if (!HttpContext.TryGetPublicApiInfo(out reader))
            {
                message = KeyRequired;
                return false;
            }

            return reader.Key.IsValid(KeyPermissions.CanReadSensorData, out message);
        }

        // A key is issued for one product: a sensor below another root product is not the key's to see,
        // however its id became known.
        private static bool IsOfKey(SensorNodeViewModel sensor, PublicApiRequestInfo reader) => sensor.RootProduct.Id == reader.Product.Id;

        // The Sensor API's access error (TableReadService.Refuse): 406 with the reason as the body, plain text
        // whatever the client accepts. A refused key is logged like every other refused key (TelemetryCollector,
        // KeyPermissionFilterBase): one WARN with the reason, no stack trace. A request without a key is not
        // logged: nothing is known about its sender, and anything can send it.
        private ActionResult Refuse(string message)
        {
            if (HttpContext.TryGetPublicApiInfo(out _))
                _logger.Warn($"Rejected {Request.Method} {Request.Path} request: {message}");

            return new ContentResult { StatusCode = StatusCodes.Status406NotAcceptable, Content = message, ContentType = "text/plain; charset=utf-8" };
        }

        private async Task<List<BaseValue>> GetSensorValues(QueryHistoryRequest request, SensorNodeViewModel sensor)
        {
            var sensorValues = new List<BaseValue>(request.MaxDataPoints);
            var interval = new TimeSpan(0, 0, 0, 0, request.IntervalMs);

            await foreach (var page in _cache.GetSensorValuesPage(sensor.Id, request.Range.FromUtc, request.Range.ToUtc, TreeValuesCache.MaxHistoryCount))
            {
                foreach (var value in page)
                {
                    if (sensorValues.Count == 0 || (value.ReceivingTime - sensorValues[^1].ReceivingTime) >= interval)
                        sensorValues.Add(value);

                    if (sensorValues.Count == request.MaxDataPoints)
                        return sensorValues;
                }
            }

            return sensorValues;
        }
    }
}
