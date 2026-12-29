using HSMSensorDataObjects.HistoryRequests;
using System;


namespace HSMServer.Core.Model.Requests
{
    public record HistoryRequestModel : BaseUpdateRequest
    {
        public DateTime From { get; set; }

        public DateTime? To { get; set; }

        public int? Count { get; set; }

        public RequestOptions Options { get; set; }

        public Guid Key { get; set; }

        public HistoryRequestModel(Guid key, Guid productId,  string path) : base (productId, path)
        {
            Key = key;
        }

        // The key is the caller's credential: it stays out of any text of the request, a derived one included.
        public sealed override string ToString() => $"ProductId = {ProductId}, Path = {Path}";
    }


    public record SensorHistoryRequest()
    {
        public DateTime From { get; init; }

        public DateTime To { get; init; }

        public int Count { get; init; }

        public RequestOptions Options { get; init; }
    }
}