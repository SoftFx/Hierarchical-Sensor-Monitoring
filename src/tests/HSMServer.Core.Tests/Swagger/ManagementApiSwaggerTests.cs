using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Policies;
using HSMServer.Filters;
using HSMServer.Model.ManagementApi.SensorTree;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Moq;
using Swashbuckle.AspNetCore.SwaggerGen;
using Xunit;

namespace HSMServer.Core.Tests.Swagger
{
    // OpenAPI publication of the management API (#1353, epic #1347): the single
    // swagger doc the server serves also carries the sensor-data API, so the
    // management-specific machinery must be SCOPED — the Key/ClientName headers belong
    // to sensor-data actions only, and the bearer security requirement to management
    // actions only. The conventions test pins that every management action documents
    // the error responses of the uniform contract, so an agent working from the spec
    // alone knows every outcome before calling.
    public class ManagementApiSwaggerTests
    {
        private static readonly MethodInfo SensorDataAction = typeof(SensorsController)
            .GetMethods()
            .Single(m => m.Name == nameof(SensorsController.Post) &&
                         m.GetParameters().Single().ParameterType.Name == "IntSensorValue");

        private static readonly MethodInfo GrafanaAction = typeof(HSMServer.Controllers.GrafanaDatasources.JsonSource.JsonDatasourceController)
            .GetMethod(nameof(HSMServer.Controllers.GrafanaDatasources.JsonSource.JsonDatasourceController.ReadHistory));

        private static readonly MethodInfo ManagementAction =
            typeof(AlertTemplatesApiController).GetMethod(nameof(AlertTemplatesApiController.GetTemplates));


        private static OperationFilterContext Context(MethodInfo action) =>
            new(new Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription
                {
                    ActionDescriptor = new ControllerActionDescriptor { MethodInfo = action },
                },
                null,
                new SchemaRepository(),
                action);


        [Fact]
        public void KeyHeaderFilter_SensorDataActions_KeepTheKeyHeader()
        {
            var operation = new Microsoft.OpenApi.Models.OpenApiOperation();

            new DataRequestHeaderSwaggerFilter().Apply(operation, Context(SensorDataAction));

            Assert.Contains(operation.Parameters, p => p.Name == "Key" && p.In == Microsoft.OpenApi.Models.ParameterLocation.Header);
            Assert.Contains(operation.Parameters, p => p.Name == "ClientName");
        }


        [Fact]
        public void SensorValueUnionFilter_MapsTheValuePropertyToTheTypedUnion()
        {
            // An agent bootstrapping from the OpenAPI document must learn the
            // per-type value shapes from the SCHEMA, not from prose: the filter
            // replaces the free-form `value` with an explicit oneOf (#1387 r4).
            var schema = new Microsoft.OpenApi.Models.OpenApiSchema();
            schema.Properties["value"] = new Microsoft.OpenApi.Models.OpenApiSchema();

            var generated = new HashSet<Type>();
            var generator = new Mock<Swashbuckle.AspNetCore.SwaggerGen.ISchemaGenerator>();
            generator.Setup(g => g.GenerateSchema(It.IsAny<Type>(), It.IsAny<Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository>(), It.IsAny<System.Reflection.MemberInfo>(), It.IsAny<System.Reflection.ParameterInfo>(), It.IsAny<Microsoft.AspNetCore.Mvc.ApiExplorer.ApiParameterRouteInfo>()))
                .Returns((Type type, Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository _, System.Reflection.MemberInfo _, System.Reflection.ParameterInfo _, Microsoft.AspNetCore.Mvc.ApiExplorer.ApiParameterRouteInfo _) =>
                {
                    generated.Add(type);
                    return new Microsoft.OpenApi.Models.OpenApiSchema();
                });

            new HSMServer.Filters.SensorValueUnionSchemaFilter().Apply(schema,
                new Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext(
                    typeof(HSMServer.Model.ManagementApi.SensorTree.SensorValueDto), generator.Object,
                    new Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository()));

            var value = schema.Properties["value"];

            Assert.Null(value.Type);
            Assert.Equal(6, value.OneOf.Count);
            Assert.Equal(
                [typeof(HSMServer.Model.ManagementApi.SensorTree.EnumValueDto),
                 typeof(HSMServer.Model.ManagementApi.SensorTree.BarValueDto),
                 typeof(HSMServer.Model.ManagementApi.SensorTree.FileValueDto)],
                generated);
            Assert.Contains(value.OneOf, s => s.Type == "number" && s.Nullable);
            Assert.Contains(value.OneOf, s => s.Type == "string" && s.Nullable);
            Assert.Contains(value.OneOf, s => s.Type == "boolean" && s.Nullable);
        }


        [Fact]
        public void SensorValueUnionFilter_LeavesOtherSchemasUntouched()
        {
            var schema = new Microsoft.OpenApi.Models.OpenApiSchema();
            schema.Properties["value"] = new Microsoft.OpenApi.Models.OpenApiSchema { Type = "string" };

            var generator = new Mock<Swashbuckle.AspNetCore.SwaggerGen.ISchemaGenerator>();

            new HSMServer.Filters.SensorValueUnionSchemaFilter().Apply(schema,
                new Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext(
                    typeof(string), generator.Object,
                    new Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository()));

            Assert.Equal("string", schema.Properties["value"].Type);
            generator.Verify(g => g.GenerateSchema(It.IsAny<Type>(), It.IsAny<Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository>(), It.IsAny<System.Reflection.MemberInfo>(), It.IsAny<System.Reflection.ParameterInfo>(), It.IsAny<Microsoft.AspNetCore.Mvc.ApiExplorer.ApiParameterRouteInfo>()), Times.Never);
        }

        [Fact]
        public void KeyHeaderFilter_GrafanaActions_KeepTheKeyHeader()
        {
            // The Grafana JSON datasource authenticates EXCLUSIVELY through the Key
            // header (TryGetKey reads Request.Headers["Key"]), and its request types do
            // not derive from BaseRequest — a positive BaseRequest-type match would
            // silently strip its credential from the spec (review finding on #1366).
            var operation = new Microsoft.OpenApi.Models.OpenApiOperation();

            new DataRequestHeaderSwaggerFilter().Apply(operation, Context(GrafanaAction));

            Assert.Contains(operation.Parameters, p => p.Name == "Key" && p.In == Microsoft.OpenApi.Models.ParameterLocation.Header);
        }

        [Fact]
        public void KeyHeaderFilter_ManagementActions_AdvertiseNoKeyHeader()
        {
            // The management API authenticates with the Authorization bearer header;
            // advertising a Key header there would mislead every spec-driven agent.
            var operation = new Microsoft.OpenApi.Models.OpenApiOperation();

            new DataRequestHeaderSwaggerFilter().Apply(operation, Context(ManagementAction));

            Assert.DoesNotContain(operation.Parameters, p => p.Name == "Key");
            Assert.DoesNotContain(operation.Parameters, p => p.Name == "ClientName");
        }

        [Fact]
        public void SecurityFilter_ManagementActions_CarryTheBearerRequirement()
        {
            var operation = new Microsoft.OpenApi.Models.OpenApiOperation();

            new ManagementApiSecuritySwaggerFilter().Apply(operation, Context(ManagementAction));

            var requirement = Assert.Single(operation.Security);
            Assert.Contains(requirement.Keys, scheme =>
                scheme.Reference.Id == ManagementApiSecuritySwaggerFilter.SchemeName &&
                scheme.Reference.Type == Microsoft.OpenApi.Models.ReferenceType.SecurityScheme);
        }

        [Fact]
        public void SecurityFilter_OtherActions_GetNoBearerRequirement()
        {
            var operation = new Microsoft.OpenApi.Models.OpenApiOperation();

            new ManagementApiSecuritySwaggerFilter().Apply(operation, Context(SensorDataAction));

            Assert.Empty(operation.Security);
        }

        [Fact]
        public void ErrorDetailsFilter_PublishesTheTypedUnion()
        {
            // Details is declared Dictionary<string, object> (#1371) — the values
            // serialize by runtime type, which keeps the wire contract unchanged —
            // so the schema must be assembled EXPLICITLY, exactly like the sensor
            // value union: an agent reading only the document learns that 400/422
            // details map fields to message arrays, while 500/409 details map keys
            // to scalar strings (traceId, templateId).
            var schema = new Microsoft.OpenApi.Models.OpenApiSchema();
            schema.Properties["details"] = new Microsoft.OpenApi.Models.OpenApiSchema
            {
                Type = "object",
                AdditionalProperties = new Microsoft.OpenApi.Models.OpenApiSchema(),
            };

            var generator = new Mock<Swashbuckle.AspNetCore.SwaggerGen.ISchemaGenerator>();

            new HSMServer.Filters.ManagementApiErrorDetailsSchemaFilter().Apply(schema,
                new Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext(
                    typeof(HSMServer.Model.ManagementApi.ManagementApiErrorDto), generator.Object,
                    new Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository()));

            var details = schema.Properties["details"];

            Assert.Null(details.Type);
            Assert.True(details.Nullable);
            // anyOf, not oneOf — the arms overlap for null and the empty map;
            // see the payload test below for why exactly-one would regress.
            Assert.Equal(2, details.AnyOf.Count);

            // 400/422 arm: field -> message ARRAY.
            var fieldMessages = details.AnyOf[0];
            Assert.Equal("object", fieldMessages.Type);
            Assert.Equal("array", fieldMessages.AdditionalProperties.Type);
            Assert.Equal("string", fieldMessages.AdditionalProperties.Items.Type);

            // 500/409 arm: pointer key -> scalar STRING.
            var pointers = details.AnyOf[1];
            Assert.Equal("object", pointers.Type);
            Assert.Equal("string", pointers.AdditionalProperties.Type);
        }

        [Fact]
        public void ErrorDetailsFilter_PublishedSchema_AllowsRealPayloads()
        {
            // The in-memory union above must stay VALID once SERIALIZED, for
            // every payload shape the contract actually sends — checked against
            // the SERIALIZED document, not the object model, because that is
            // what a strict validator reads. Historically pinned here:
            // "additionalProperties": false beside the union would forbid every
            // key; oneOf with both arms nullable fails exactly-one on null (the
            // most common error body).
            var schema = new Microsoft.OpenApi.Models.OpenApiSchema();
            schema.Properties["details"] = new Microsoft.OpenApi.Models.OpenApiSchema
            {
                Type = "object",
                AdditionalProperties = new Microsoft.OpenApi.Models.OpenApiSchema(),
            };

            var generator = new Mock<Swashbuckle.AspNetCore.SwaggerGen.ISchemaGenerator>();

            new HSMServer.Filters.ManagementApiErrorDetailsSchemaFilter().Apply(schema,
                new Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext(
                    typeof(HSMServer.Model.ManagementApi.ManagementApiErrorDto), generator.Object,
                    new Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository()));

            var writer = new StringWriter();
            schema.Properties["details"].SerializeAsV3(
                new Microsoft.OpenApi.Writers.OpenApiJsonWriter(writer));

            using var document = System.Text.Json.JsonDocument.Parse(writer.ToString());
            var details = document.RootElement;

            Assert.False(details.TryGetProperty("additionalProperties", out _));

            var arms = details.GetProperty("anyOf");
            Assert.Equal(2, arms.GetArrayLength());
            Assert.Equal("array", arms[0].GetProperty("additionalProperties").GetProperty("type").GetString());
            Assert.Equal("string", arms[1].GetProperty("additionalProperties").GetProperty("type").GetString());

            // OpenAPI 3.0.3 ignores a nullable that sits beside the union with
            // no type — nullability must ride the arms themselves, or the
            // explicit null of 401/403/404/503 is admitted by no arm at all.
            Assert.True(arms[0].GetProperty("nullable").GetBoolean());
            Assert.True(arms[1].GetProperty("nullable").GetBoolean());

            // Every real payload is ADMITTED (>=1 matching arm), and the two
            // real maps stay DISCRIMINABLE (exactly their own arm). null and {}
            // match BOTH arms — legal under anyOf, a violation under oneOf's
            // exactly-one, which is why the union is anyOf.
            Assert.Equal(2, MatchingArms(arms, "null"));
            Assert.Equal(1, MatchingArms(arms, "{\"folderId\":[\"required\"]}"));
            Assert.Equal(1, MatchingArms(arms, "{\"traceId\":\"trace-1\"}"));
            Assert.Equal(2, MatchingArms(arms, "{}"));
        }

        // OpenAPI 3.0.3 validation semantics of exactly the keywords the union
        // emits — type, nullable (beside type), additionalProperties, items —
        // applied to a serialized arm. Deliberately generic over those keywords
        // rather than hard-coding "the arrays arm": what must hold is the
        // keyword logic, not the arm order.
        private static int MatchingArms(System.Text.Json.JsonElement arms, string payloadJson)
        {
            using var payload = System.Text.Json.JsonDocument.Parse(payloadJson);

            return Enumerable.Count(arms.EnumerateArray(), arm => ArmAdmits(arm, payload.RootElement));
        }

        private static bool ArmAdmits(System.Text.Json.JsonElement arm, System.Text.Json.JsonElement payload)
        {
            // 3.0.3: nullable only takes effect beside `type` — null is
            // admitted iff the arm itself is nullable.
            if (payload.ValueKind == System.Text.Json.JsonValueKind.Null)
                return arm.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean();

            if (arm.GetProperty("type").GetString() != "object" ||
                payload.ValueKind != System.Text.Json.JsonValueKind.Object)
                return false;

            if (!arm.TryGetProperty("additionalProperties", out var valueSchema))
                return true;

            foreach (var property in payload.EnumerateObject())
                if (!ValueAdmits(property.Value, valueSchema))
                    return false;

            return true;
        }

        private static bool ValueAdmits(System.Text.Json.JsonElement value, System.Text.Json.JsonElement schema)
        {
            switch (schema.GetProperty("type").GetString())
            {
                case "array":
                    return value.ValueKind == System.Text.Json.JsonValueKind.Array &&
                           schema.TryGetProperty("items", out var items) &&
                           value.EnumerateArray().All(item => ValueAdmits(item, items));
                case "string":
                    return value.ValueKind == System.Text.Json.JsonValueKind.String;
                default:
                    return false;
            }
        }

        [Fact]
        public void ErrorDetailsFilter_AppliesToTheSchemaSwashbuckleGenerates()
        {
            // The hand-made inputs above pin the filter's TRANSFORM; this pins
            // that the transform still lands on the real pipeline's output. The
            // filter matches by the camelCase "details" key of an INLINE property
            // — a naming-policy change or the property turning into a $ref would
            // make TryGetValue miss and the filter silently do nothing while the
            // tests above stay green. Same System.Text.Json camelCase contract
            // the app's resolver uses, same filter registration AddSwaggerGen has.
            var options = new SchemaGeneratorOptions();
            options.SchemaFilters.Add(new HSMServer.Filters.ManagementApiErrorDetailsSchemaFilter());

            var generator = new SchemaGenerator(options,
                new JsonSerializerDataContractResolver(
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

            var repository = new SchemaRepository();
            generator.GenerateSchema(typeof(HSMServer.Model.ManagementApi.ManagementApiErrorDto), repository);

            var details = repository.Schemas["ManagementApiErrorDto"].Properties["details"];

            Assert.Equal(2, details.AnyOf.Count);
        }

        [Fact]
        public void ErrorDetailsFilter_LeavesOtherSchemasUntouched()
        {
            // Scoped to the error DTO's details property alone — nothing else in the
            // document may be reshaped by it.
            var schema = new Microsoft.OpenApi.Models.OpenApiSchema
            {
                Properties = { ["value"] = new Microsoft.OpenApi.Models.OpenApiSchema { Type = "string" } },
            };

            var generator = new Mock<Swashbuckle.AspNetCore.SwaggerGen.ISchemaGenerator>();

            new HSMServer.Filters.ManagementApiErrorDetailsSchemaFilter().Apply(schema,
                new Swashbuckle.AspNetCore.SwaggerGen.SchemaFilterContext(
                    typeof(string), generator.Object,
                    new Swashbuckle.AspNetCore.SwaggerGen.SchemaRepository()));

            Assert.Equal("string", schema.Properties["value"].Type);
            Assert.Empty(schema.Properties["value"].OneOf);
        }


        // The per-action error-response sets of the area, from
        // aicontext/features/server/management-api/feature.md — 500 on every action:
        // the /api exception handler can answer any of them. An action absent from
        // this map fails the conventions test — adding a management endpoint means
        // documenting it here (and in the feature doc) in the same change.
        private static readonly Dictionary<(Type Controller, string Action), int[]> RequiredErrorResponses = new()
        {
            [(typeof(AlertTemplatesApiController), nameof(AlertTemplatesApiController.GetTemplates))] = [400, 401, 500],
            [(typeof(AlertTemplatesApiController), nameof(AlertTemplatesApiController.GetTemplate))] = [401, 403, 404, 500],
            [(typeof(AlertTemplatesApiController), nameof(AlertTemplatesApiController.CreateTemplate))] = [400, 401, 403, 404, 409, 500],
            [(typeof(AlertTemplatesApiController), nameof(AlertTemplatesApiController.UpdateTemplate))] = [400, 401, 403, 404, 409, 500],
            [(typeof(AlertTemplatesApiController), nameof(AlertTemplatesApiController.DeleteTemplate))] = [401, 403, 404, 409, 500],
            [(typeof(JournalApiController), nameof(JournalApiController.ListRecords))] = [401, 500],
            [(typeof(JournalApiController), nameof(JournalApiController.GetRecord))] = [401, 404, 500],
            [(typeof(JournalApiController), nameof(JournalApiController.Rollback))] = [401, 403, 404, 409, 500],
            [(typeof(AlertSchedulesApiController), nameof(AlertSchedulesApiController.GetSchedules))] = [400, 401, 403, 500],
            [(typeof(AlertSchedulesApiController), nameof(AlertSchedulesApiController.GetSchedule))] = [401, 403, 404, 500],

            // The schedule write path: creates/updates carry the field-keyed
            // 422 (name uniqueness, IANA timezone, parser errors), the delete
            // carries the incomplete-detach 409 (the schedule survives for
            // the retry).
            [(typeof(AlertSchedulesApiController), nameof(AlertSchedulesApiController.CreateSchedule))] = [400, 401, 403, 404, 422, 500],
            [(typeof(AlertSchedulesApiController), nameof(AlertSchedulesApiController.UpdateSchedule))] = [400, 401, 403, 404, 422, 500],
            [(typeof(AlertSchedulesApiController), nameof(AlertSchedulesApiController.DeleteSchedule))] = [401, 403, 404, 409, 500],

            // The chat read surface (the destination.chats id source): the
            // list carries the caller-wide gate's 403, the item the usual
            // 404 anti-enumeration split.
            [(typeof(ChatsApiController), nameof(ChatsApiController.GetChats))] = [400, 401, 403, 500],
            [(typeof(ChatsApiController), nameof(ChatsApiController.GetChat))] = [401, 403, 404, 500],

            // The chat setup guide (#1831): a read behind the caller-wide gate — its 403 — that
            // refuses an unknown channel under its field (400).
            [(typeof(ChatsApiController), nameof(ChatsApiController.GetSetupGuide))] = [400, 401, 403, 500],

            // The chat verification surface (#1826): the test message answers
            // its delivery outcome (200 with delivered/error), the invitation
            // the issued value; both carry the detail gate's 403, the 404
            // anti-enumeration split and the field-keyed 422s.
            [(typeof(ChatsApiController), nameof(ChatsApiController.PostTestMessage))] = [400, 401, 403, 404, 422, 500],
            [(typeof(ChatsApiController), nameof(ChatsApiController.PostTelegramInvitation))] = [400, 401, 403, 404, 422, 500],

            // The chat write surface (#1829): the creation is admin-only (403, never a
            // 404 — a creation has no target to enumerate), the update and the delete
            // carry the 404/403 split; every problem of a request answers one 422, and a
            // write that did not land is the fixed-message 409.
            [(typeof(ChatsApiController), nameof(ChatsApiController.CreateChat))] = [400, 401, 403, 409, 422, 500],
            [(typeof(ChatsApiController), nameof(ChatsApiController.UpdateChat))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ChatsApiController), nameof(ChatsApiController.DeleteChat))] = [400, 401, 403, 404, 409, 500],

            // The bot-credential surface (#1830) — the first server-settings surface. The
            // settings are one well-known block, so neither action answers a 404: the status
            // carries the admin gate's 403; the update adds the field-keyed 422s of a refused
            // token or name and the fixed-message 409 of a Telegram that could not be reached.
            [(typeof(TelegramBotApiController), nameof(TelegramBotApiController.GetTelegramBot))] = [401, 403, 500],
            [(typeof(TelegramBotApiController), nameof(TelegramBotApiController.UpdateTelegramBot))] = [400, 401, 403, 409, 422, 500],

            // Product logs (#2037): administrators only on every action, so every action answers
            // the gate's 403. A write can also be a conflict with the state, or a database
            // write that did not land, or a write to a stored row that cannot be read (409); a
            // body the rules refuse is the field-keyed 422. The host rules and a product type
            // are refused (503) while a row they come from cannot be read.
            [(typeof(LogCatalogApiController), nameof(LogCatalogApiController.GetLogCatalog))] = [400, 401, 403, 404, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetProductLogs))] = [401, 403, 404, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetProductLogType))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.AddLogName))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.RemoveLogName))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetProductLogSources))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetProductLogHostRules))] = [401, 403, 404, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetProductLogHosts))] = [401, 403, 404, 500, 503],
            // The module-folder path (#2118).
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetProductLogModules))] = [401, 403, 404, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetProductLogModules))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.RemoveReportedProductLogModule))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogProductTypeModules))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogNames))] = [400, 401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.ReleaseOrphanedLogNames))] = [401, 403, 404, 409, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetStoreLogNames))] = [401, 403, 500],
            // The store as the server is set up for it (#2043).
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogStore))] = [401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogVolumes))] = [400, 401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogHosts))] = [400, 401, 403, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogMaskingRules))] = [401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogMaskingRules))] = [400, 401, 403, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogProductTypes))] = [401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogProductType))] = [401, 403, 404, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.CreateLogProductType))] = [400, 401, 403, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.UpdateLogProductType))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.DeleteLogProductType))] = [401, 403, 404, 409, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogProductTypeSources))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogProductTypeRules))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.PreviewLogProductTypeRules))] = [400, 401, 403, 404, 413, 500, 503],
            // Deletion by filter (#2043, step 8.7).
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.PreviewLogDeletion))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.RunLogDeletion))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogDeletions))] = [401, 403, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.StopLogDeletion))] = [401, 403, 404, 409, 500],
            // The sensors from logs (#2041).
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetProductLogSensors))] = [401, 403, 404, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogProductTypeSensors))] = [401, 403, 404, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogProductTypeSensors))] = [400, 401, 403, 404, 409, 422, 500],
            // The saved queries of a product type (#2043).
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetLogProductTypeQueries))] = [401, 403, 404, 500, 503],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetLogProductTypeQueries))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.GetFolderLogTenant))] = [401, 403, 404, 500],
            [(typeof(ProductLogsApiController), nameof(ProductLogsApiController.SetFolderLogTenant))] = [400, 401, 403, 404, 409, 422, 500],

            // The folder read surface (the folderId source for template
            // writes): the templates read pattern — no caller-wide gate, the
            // list answers an empty page for an unsighted owner (no 403 path
            // on the list), the item carries the defensive 403 arm.
            [(typeof(FoldersApiController), nameof(FoldersApiController.GetFolders))] = [400, 401, 500],
            [(typeof(FoldersApiController), nameof(FoldersApiController.GetFolder))] = [401, 403, 404, 500],

            // The sensor-tree read surface (#1386): item endpoints declare the
            // (read-unreachable) 403 because their evaluator switch carries the
            // Forbidden arm; the search list answers 404 for an unknown/invisible
            // product filter and has no 403 path at all.
            [(typeof(ProductsApiController), nameof(ProductsApiController.GetProducts))] = [400, 401, 500],

            // The product-creation write (#1786): the web-parity name
            // validation (400), the create gate's 403 (defense-in-depth
            // beyond the policy backstop that already rejects read-only
            // tokens on POST), and the core's own add failure (409).
            [(typeof(ProductsApiController), nameof(ProductsApiController.CreateProduct))] = [400, 401, 403, 409, 500],
            [(typeof(NodesApiController), nameof(NodesApiController.GetNode))] = [400, 401, 403, 404, 500],
            [(typeof(SensorsApiController), nameof(SensorsApiController.GetSensors))] = [400, 401, 404, 500, 503],
            [(typeof(SensorsApiController), nameof(SensorsApiController.GetSensor))] = [401, 403, 404, 500],
            [(typeof(SensorsApiController), nameof(SensorsApiController.GetSensorHistory))] = [400, 401, 403, 404, 500],
            [(typeof(LargeFilesApiController), nameof(LargeFilesApiController.GetLargeFile))] = [401, 404, 500],
            [(typeof(LargeFilesApiController), nameof(LargeFilesApiController.DownloadArchive))] = [401, 404, 409, 500, 503],

            // The sensor-deletion write (#1637): the honest-verification 409
            // (a removal that never reached the cache answers Conflict, not a
            // ghost 204 — the cache removal is what the post-write read
            // verifies), otherwise the delete pattern of the policy surface.
            // 400 leads both dry-run writes: the malformed X-HSM-Dry-Run
            // header itself answers 400 validation_failed (#1675).
            [(typeof(SensorsApiController), nameof(SensorsApiController.DeleteSensor))] = [400, 401, 403, 404, 409, 500],
            [(typeof(SensorsApiController), nameof(SensorsApiController.MoveSensors))] = [400, 401, 403, 404, 422, 500],
            [(typeof(SensorsApiController), nameof(SensorsApiController.RemoveSensorAlias))] = [401, 403, 404, 422],

            // The alert-administration surface (#1500). Writes carry the
            // semantic-validation 422 (condition-vs-type, chat availability,
            // schedule references, the TTL interval/inherit switch) and the
            // template-ownership 409; reads carry the same 403/404 split as the
            // sensor-tree item endpoints.
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.GetPolicies))] = [400, 401, 403, 404, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.GetPolicy))] = [401, 403, 404, 500],

            // The access-keys read surface (#1787): the nested pattern of the
            // policy lists — the parent product's 404/403 admission on both
            // arms, and the item's unknown/foreign/master key id is the same
            // plain 404.
            [(typeof(AccessKeysApiController), nameof(AccessKeysApiController.GetProductAccessKeys))] = [400, 401, 403, 404, 500],
            [(typeof(AccessKeysApiController), nameof(AccessKeysApiController.GetProductAccessKey))] = [401, 403, 404, 500],

            // The access-key write surface (#1789): the product's write
            // admission (404/403), the web-parity name/permission
            // validation (400), the core's own add/update/remove failure
            // (409 — the honest-verification pattern; a key vanishing
            // concurrently answers the plain 404).
            [(typeof(AccessKeysApiController), nameof(AccessKeysApiController.CreateAccessKey))] = [400, 401, 403, 404, 409, 500],
            [(typeof(AccessKeysApiController), nameof(AccessKeysApiController.UpdateAccessKey))] = [400, 401, 403, 404, 409, 500],
            [(typeof(AccessKeysApiController), nameof(AccessKeysApiController.DeleteAccessKey))] = [401, 403, 404, 409, 500],

            // The agent-installer surface (#1788): the os/no-key/address
            // validations (400), the PM admission (403) with the area 404,
            // and the not-staged binary (503 — the capacity-abort arm, like
            // the sensor search's evaluation budget).
            [(typeof(AgentInstallerApiController), nameof(AgentInstallerApiController.GetInstaller))] = [400, 401, 403, 404, 500, 503],
            [(typeof(AgentInstallerApiController), nameof(AgentInstallerApiController.IssueInstallerLink))] = [400, 401, 403, 404, 500, 503],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.CreatePolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.UpdatePolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.DeletePolicy))] = [401, 403, 404, 409, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.GetTtlPolicies))] = [400, 401, 403, 404, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.GetTtlPolicy))] = [401, 403, 404, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.CreateTtlPolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.UpdateTtlPolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(SensorPoliciesApiController), nameof(SensorPoliciesApiController.DeleteTtlPolicy))] = [401, 403, 404, 409, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.GetPolicies))] = [400, 401, 403, 404, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.GetPolicy))] = [401, 403, 404, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.CreatePolicy))] = [400, 401, 403, 404, 422, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.UpdatePolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.DeletePolicy))] = [401, 403, 404, 409, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.GetTtlPolicies))] = [400, 401, 403, 404, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.GetTtlPolicy))] = [401, 403, 404, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.CreateTtlPolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.UpdateTtlPolicy))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.DeleteTtlPolicy))] = [401, 403, 404, 409, 500],

            // The sensor-mute surface (#1569): the mute carries the
            // semantic-validation 422 (a past endOfMuting) and the blocked
            // sensor's 409; the unmute carries the 409 only (no body, no
            // bindable parameter — the bodyless-DELETE shape of the area).
            [(typeof(SensorMuteApiController), nameof(SensorMuteApiController.MuteSensor))] = [400, 401, 403, 404, 409, 422, 500],
            [(typeof(SensorMuteApiController), nameof(SensorMuteApiController.UnmuteSensor))] = [401, 403, 404, 409, 500],
        };

        // The ONE action of the area with no success response (#1500):
        // POST /api/v1/products/{id}/policies is the API's honest "not
        // expressible" answer — a product owns no data policies (#1142), so the
        // action always answers 422 pointing at the sensor endpoint. Every other
        // management action documents a 2xx.
        private static readonly HashSet<(Type Controller, string Action)> ActionsWithoutSuccessResponse =
        [
            (typeof(ProductPoliciesApiController), nameof(ProductPoliciesApiController.CreatePolicy)),
        ];


        [Fact]
        public void ManagementActions_DeclareTheDocumentedResponses()
        {
            // inherit: true — the runtime guard admits endpoints by ENDPOINT metadata,
            // which includes attributes inherited from a base controller; the
            // conventions set must not silently diverge from it.
            var controllers = typeof(AlertTemplatesApiController).Assembly.GetTypes()
                .Where(t => t.IsDefined(typeof(ManagementApiAttribute), inherit: true))
                .ToList();

            var documented = new HashSet<string>();

            foreach (var controller in controllers)
                // No DeclaredOnly: HTTP actions inherited from a base management
                // controller must be documented like any other — the same inherit:true
                // view the discovery above and the runtime guard use.
                foreach (var action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                             .Where(IsHttpAction))
                {
                    documented.Add($"{controller.Name}.{action.Name}");

                    var declared = action.GetCustomAttributes<ProducesResponseTypeAttribute>()
                        .Select(a => a.StatusCode)
                        .ToList();

                    Assert.True(RequiredErrorResponses.TryGetValue((controller, action.Name), out var required),
                        $"{controller.Name}.{action.Name} is not in the swagger conventions map — document its responses and add it to RequiredErrorResponses");

                    foreach (var status in required)
                        Assert.Contains(status, declared);

                    // A success (2xx) response is documented for every action —
                    // except the single documented not-expressible action above.
                    if (!ActionsWithoutSuccessResponse.Contains((controller, action.Name)))
                        Assert.Contains(declared, status => status is >= 200 and < 300);
                }

            // No dead entries: everything in the map belongs to a real management action.
            foreach (var (controller, action) in RequiredErrorResponses.Keys)
                Assert.Contains($"{controller.Name}.{action}", documented);
        }

        // Endpoints only: public helpers and property accessors are not swagger
        // operations and must not trip the conventions map.
        private static bool IsHttpAction(MethodInfo method) =>
            method.GetCustomAttributes().OfType<HttpMethodAttribute>().Any();


        // The enum value tables published in the DTO XML remarks are the agent-facing
        // source of truth (the fields stay plain integers — byte range included — so
        // their validation runs AFTER authorization, #1607; see feature.md). This
        // suite parses the remarks out of the source and pins them against the domain
        // enums the controller validates with: a renamed/added/removed member — or a
        // wrong table, like the sensorStatus inversion this test was written after
        // (review round 2 on #1366) — fails here instead of corrupting agent payloads
        // silently.
        [Fact]
        public void DocumentedEnumTables_MatchTheDomainEnums()
        {
            var source = ReadRepoFile("src/server/HSMServer/Model/ManagementApi/AlertTemplates/AlertTemplateDto.cs");

            AssertTable(source, "public int SensorType { get; init; }",
                typeof(HSMCommon.Model.SensorType),
                extras: [(100L, nameof(HSMServer.Core.Model.AlertTemplateModel.AnyType))]);

            AssertTable(source, "public int SensorStatus { get; init; }",
                typeof(HSMCommon.Model.SensorStatus));

            AssertTable(source, "public int Combination { get; init; }", typeof(PolicyCombination));
            AssertTable(source, "public int Operation { get; init; }", typeof(PolicyOperation));
            AssertTable(source, "public int Property { get; init; }", typeof(PolicyProperty));
            AssertTable(source, "public int Type { get; init; }", typeof(TargetType));
            AssertTable(source, "public int RepeateMode { get; init; }",
                typeof(HSMServer.Core.Model.Policies.AlertRepeatMode));

            // The sparse TimeInterval table lives in the RECORD summary (it documents
            // the whole shape: which intervals are ticks-authoritative).
            AssertTable(source, "public sealed record TimeIntervalDto", typeof(HSMServer.Core.Model.TimeInterval));
        }


        // The string-valued fields of the sensor-tree DTOs (#1386) publish their
        // tables as bare NAME lists — the wire value is the enum's name, not its
        // byte — so they pin through the name-list variant of the same check.
        [Fact]
        public void SensorTreeDtos_DocumentedTables_MatchTheDomainEnums()
        {
            var values = ReadRepoFile("src/server/HSMServer/Model/ManagementApi/SensorTree/SensorValueDto.cs");
            AssertNameTable(values, "public string Status { get; init; }", typeof(HSMCommon.Model.SensorStatus));

            var sensor = ReadRepoFile("src/server/HSMServer/Model/ManagementApi/SensorTree/SensorDto.cs");
            AssertNameTable(sensor, "public string Type { get; init; }", typeof(HSMCommon.Model.SensorType));
            AssertNameTable(sensor, "public string State { get; init; }", typeof(HSMServer.Core.Model.SensorState));
            AssertNameTable(sensor, "public string Status { get; init; }", typeof(HSMCommon.Model.SensorStatus));

            var node = ReadRepoFile("src/server/HSMServer/Model/ManagementApi/SensorTree/NodeDto.cs");

            // The node kind list is not a domain enum — pin it against the mapper
            // constants the controller path actually emits. Scope the search to
            // the NodeDto record body: SensorRefDto's Type (with the sensor type
            // list) precedes it in the same file.
            var nodeDtoBody = node[node.IndexOf("public sealed record NodeDto", StringComparison.Ordinal)..];
            var nodeSummary = System.Text.RegularExpressions.Regex.Replace(
                SummaryAbove(nodeDtoBody, "public string Type { get; init; }"), @"(\s|///)+", " ");
            var nodeKinds = System.Text.RegularExpressions.Regex.Match(nodeSummary, @"Node kind table: ([A-Za-z, ]+)")
                .Groups[1].Value.TrimEnd(' ', '.');
            Assert.Equal($"{SensorTreeDtoMapper.NodeTypeProduct}, {SensorTreeDtoMapper.NodeTypeFolder}", nodeKinds);
        }

        private static void AssertTable(string source, string memberDeclaration, Type enumType,
            params (long Value, string Name)[] extras)
        {
            var summary = SummaryAbove(source, memberDeclaration);

            var documented = System.Text.RegularExpressions.Regex.Matches(summary, @"(-?\d+)=([A-Za-z]+)")
                .Select(m => (Value: long.Parse(m.Groups[1].Value), Name: m.Groups[2].Value))
                .ToDictionary(pair => pair.Value, pair => pair.Name);

            var actual = Enum.GetValues(enumType)
                .Cast<object>()
                .Select(value => (Value: Convert.ToInt64(value), Name: value.ToString()))
                .Concat(extras)
                .ToDictionary(pair => pair.Value, pair => pair.Name);

            Assert.Equal(actual, documented);
        }


        // The string-valued fields of the sensor-tree DTOs (#1386) publish bare
        // NAME lists ("Value table: Boolean, Integer, …") — the wire value is the
        // enum's name, not its byte. Pin those lists the same way the numeric
        // tables are pinned, so a renamed/added domain member fails here instead
        // of silently diverging from the spec an agent reads.
        private static void AssertNameTable(string source, string memberDeclaration, Type enumType)
        {
            var summary = SummaryAbove(source, memberDeclaration);

            // Remarks wrap across source lines; strip the /// markers and collapse
            // the whitespace so a wrapped table matches the same way a single-line
            // one does.
            var flattened = System.Text.RegularExpressions.Regex.Replace(summary, @"///", " ");
            flattened = System.Text.RegularExpressions.Regex.Replace(flattened, @"\s+", " ");

            var documented = System.Text.RegularExpressions.Regex.Match(flattened, @"Value table: ([A-Za-z, ]+)")
                .Groups[1].Value.TrimEnd(' ', '.');

            Assert.Equal(string.Join(", ", Enum.GetNames(enumType)), documented);
        }

        private static string SummaryAbove(string source, string memberDeclaration)
        {
            var index = source.IndexOf(memberDeclaration, StringComparison.Ordinal);
            Assert.True(index >= 0, $"{memberDeclaration} not found in the DTO source");

            var before = source[..index];
            var summaryEnd = before.LastIndexOf("</summary>", StringComparison.Ordinal);
            Assert.True(summaryEnd >= 0, $"no <summary> found above {memberDeclaration}");

            var summaryStart = before.LastIndexOf("<summary>", summaryEnd, StringComparison.Ordinal);
            return before[summaryStart..summaryEnd];
        }

        private static string ReadRepoFile(string relativeSource)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);

            while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
                directory = directory.Parent;

            var source = directory is null
                ? null
                : Path.Combine(directory.FullName, relativeSource.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(source is not null && File.Exists(source),
                $"Cannot locate {relativeSource} (resolved: {source ?? "<none>"}, started from {AppContext.BaseDirectory})");

            return File.ReadAllText(source);
        }
    }
}
