using System;
using System.Text.Json.Serialization;
using System.Text.Json;


namespace HSMDataCollector.Converters
{
    public class JsonRequestConverter<T> : JsonConverter<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            throw new NotImplementedException();
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            // A registration without previous paths (#1724) or without table columns (#1845) leaves
            // that member out, so it stays byte-identical to the wire of collectors that predate
            // the member and the server contract tests pinning it. The DTO assembly has no
            // System.Text.Json reference (no [JsonIgnore]), hence the node round trip — registrations
            // are rare (start and re-registration only).
            if (value is HSMSensorDataObjects.SensorRequests.AddOrUpdateSensorRequest registration &&
                (registration.PreviousPaths == null || registration.TableColumns == null))
            {
                var node = JsonSerializer.SerializeToNode(registration, registration.GetType(), options) as System.Text.Json.Nodes.JsonObject;

                if (node != null)
                {
                    if (registration.PreviousPaths == null)
                        node.Remove(nameof(HSMSensorDataObjects.SensorRequests.AddOrUpdateSensorRequest.PreviousPaths));

                    if (registration.TableColumns == null)
                        node.Remove(nameof(HSMSensorDataObjects.SensorRequests.AddOrUpdateSensorRequest.TableColumns));

                    node.WriteTo(writer, options);
                    return;
                }
            }

            // A log folder report without declared kinds (#2118 part 5) leaves the member out in the same way: its bytes
            // stay those of the collectors before it, which the native collector sends too.
            if (value is HSMSensorDataObjects.SensorRequests.LogFolderRequest logFolder && logFolder.Kinds == null)
            {
                var node = JsonSerializer.SerializeToNode(logFolder, logFolder.GetType(), options) as System.Text.Json.Nodes.JsonObject;

                if (node != null)
                {
                    node.Remove(nameof(HSMSensorDataObjects.SensorRequests.LogFolderRequest.Kinds));
                    node.WriteTo(writer, options);
                    return;
                }
            }

            JsonSerializer.Serialize(writer, value, value.GetType(), options);
        }
    }
}
