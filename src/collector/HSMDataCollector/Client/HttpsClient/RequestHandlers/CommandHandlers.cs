using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Polly;
using HSMDataCollector.Logging;
using HSMSensorDataObjects.SensorRequests;
using HSMSensorDataObjects;


namespace HSMDataCollector.Client.HttpsClient
{
    internal sealed class CommandHandler : BaseHandlers<CommandRequestBase>
    {
        // One attempt per send (#1659 A3). This used to be int.MaxValue with a linear pause of up
        // to 2 minutes: a send against an unreachable server never returned, so the command queue
        // could neither take newer registrations into the package nor retry on its own period.
        // A failed send now returns, the queue takes the package back and sends it again after
        // PackageCollectPeriod, as the native collector does.
        protected override int MaxRetryAttempts => 0;

        internal override object ConvertToRequestData(CommandRequestBase value) => value;

        public CommandHandler(HsmHttpsClient client, Endpoints endpoints, ICollectorLogger logger) : base(client, endpoints, logger)
        {
        }


        internal override string GetUri(object rawData)
        {
            switch (rawData)
            {
                case IEnumerable<object> _:
                    return _endpoints.CommandsList;
                case AddOrUpdateSensorRequest _:
                    return _endpoints.AddOrUpdateSensor;
                default:
                    throw new Exception($"Unsupported command type {rawData.GetType().FullName}");
            }
        }

        internal override async ValueTask<IReadOnlyDictionary<string, string>> HandleRequestResultAsync(HttpResponseMessage response, IEnumerable<CommandRequestBase> values, CancellationToken token)
        {
            try
            {
                if (response != null)
                {
                    var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        var errors = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(stream, cancellationToken: token).ConfigureAwait(false);

                        foreach (var val in values)
                        {
                            var path = val.Path;
                            var hasError = errors.TryGetValue(path, out var error);

                            if (!hasError)
                                _logger.Info($"Command request for {path} has been accepted.");
                            else if (!(val is LogFolderRequest)) // LogFolderReporter says that one (#2118)
                                _logger.Error($"Command request for {path} has been faulted. {error}.");
                        }

                        return errors;
                    }
                    else
                    {
                        // Not an error line of its own (#1659 A4): the command queue reports the
                        // refused package once per window, with this status and the server's
                        // message, from the PackageSendingInfo this send returns. A second line
                        // here was one more entry per cycle for the same cause, and it carried
                        // the raw body, which for a 400 is the per-path dictionary.
                        _logger.Debug($"Command request has been refused. Status Code: {(int)response.StatusCode} ({response.StatusCode}).");
                    }
                }
                else
                {
                    foreach (var val in values)
                        _logger.Error($"Command for {val.Path} has been canceled.");
                }
            }
            catch (TaskCanceledException)
            {
            }

            return null;
        }

        internal override async ValueTask HandleRequestResultAsync(HttpResponseMessage response, CommandRequestBase value, CancellationToken token)
        {
            try
            {
                if (response == null)
                    _logger.Error($"Command for {value.Path} has been canceled.");
                else
                {
                    var isSuccess = response.IsSuccessStatusCode;

                    if (!isSuccess)
                    {
                        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        var error = await JsonSerializer.DeserializeAsync<string>(stream, cancellationToken: token).ConfigureAwait(false);

                        _logger.Error($"Command request for {value.Path} has been faulted. Status Code: {response.StatusCode}, Status Text: {error}.");
                    }
                    else
                    {
                        _logger.Info($"Command request for {value.Path} has been accepted.");
                    }
                }
            }
            catch (TaskCanceledException)
            {
            }
        }
    }
}