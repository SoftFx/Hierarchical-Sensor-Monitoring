using System;
using HSMCommon.Model;


namespace HSMServer.Core.Model.Requests
{
    public sealed record AddSensorValueRequest : BaseUpdateRequest
    {
        public BaseValue BaseValue { get; init; }

        public Guid Key { get; init; }

        // Written by the cache when it refused the value for what the value is (#1991): its type is
        // another than the type of the sensor at its path, so the same value is refused again on
        // every repeat. Read by TreeValuesCache.AddSensorValueAsync once the queue has answered,
        // like the Refusal of a registration; the handler of the queue logs the refusal where it
        // is made and writes no Error line of its own. Null when the value was added, and also
        // when it was not added for any other reason.
        public string Refusal { get; internal set; }

        public AddSensorValueRequest(Guid key, Guid productId, string path, BaseValue value) : base (productId, path)
        {
            Key = key;
            BaseValue = value;
        }

        // Written to the server log by the queue: the key is the caller's credential and stays out of it,
        // which the text a record gets from the compiler would not do.
        public override string ToString() => $"ProductId = {ProductId}, Path = {Path}";
    }
}