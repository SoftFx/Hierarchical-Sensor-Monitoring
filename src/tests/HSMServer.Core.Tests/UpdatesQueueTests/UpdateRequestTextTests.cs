using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.SensorsUpdatesQueue;
using Xunit;

namespace HSMServer.Core.Tests.UpdatesQueueTests
{
    // The queue writes the text of a slow request to the server log. An access key's id is the credential
    // itself, so no request may carry it in its text.
    public class UpdateRequestTextTests
    {
        private static readonly Type[] _withAKey = typeof(IUpdateRequest).Assembly.GetTypes().Where(t => !t.IsAbstract &&
            typeof(IUpdateRequest).IsAssignableFrom(t) && t.GetProperty("Key")?.PropertyType == typeof(Guid)).ToArray();

        public static TheoryData<Type> RequestsWithAKey() => new(_withAKey);

        [Fact]
        public void TheRequestsOfASensorApiCall_AreAmongThem()
        {
            Assert.Contains(typeof(AddSensorValuesRequest), _withAKey);
            Assert.Contains(typeof(AddSensorValueRequest), _withAKey);
        }

        [Theory]
        [MemberData(nameof(RequestsWithAKey))]
        public void TheText_HasNoAccessKey(Type type)
        {
            var key = Guid.NewGuid();
            var request = RuntimeHelpers.GetUninitializedObject(type);

            type.GetProperty("Key").SetValue(request, key);

            Assert.DoesNotContain(key.ToString(), request.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TheText_SaysWhichProductAndHowMany()
        {
            var product = Guid.NewGuid();

            Assert.Equal($"ProductId = {product}, Count = 0", new AddSensorValuesRequest(Guid.NewGuid(), product, new List<SensorValueBase>()).ToString());
            Assert.Equal($"ProductId = {product}, Path = a/b", new AddSensorValueRequest(Guid.NewGuid(), product, "a/b", null).ToString());
        }
    }
}
