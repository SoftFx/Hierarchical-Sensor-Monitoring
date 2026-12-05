using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Managers;
using HSMServer.Core.Model;
using HSMServer.Core.Model.Policies;
using HSMServer.Core.Model.NodeSettings;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using Moq;
using Xunit;
using ApiValues = HSMSensorDataObjects.SensorValueRequests;

namespace HSMServer.Core.Tests.LogSensors
{
    public sealed class ServerSensorDefaultsFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(ServerSensorDefaultsTests);
    }


    /// <summary>
    /// What a sensor the server posts itself is created with (#2041, <see cref="ServerSensorDefaults"/>): the default alert
    /// "status changed to Error" with the server's template (once, at creation, journaled, the user's to change or remove
    /// for good), the inherited TTL switched off, and a baseline value before the first one so that a first value in Error
    /// is a change. A sensor that exists is never touched; the folder's alert templates still apply.
    /// </summary>
    public sealed class ServerSensorDefaultsTests : MonitoringCoreTestsBase<ServerSensorDefaultsFixture>
    {
        private const string Template = "[$product]$path: $value lines look like credentials. $comment";
        private const string Initiator = "Sensors from logs";

        private static readonly DateTime T0 = new(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);

        private readonly IServerSensorValues _values;


        public ServerSensorDefaultsTests(ServerSensorDefaultsFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _values = new ServerSensorValues(_valuesCache);
        }


        [Fact]
        public async Task ASensorCreatedWithADefaultAlert_GetsItOnce_StoredAndOwnedByTheServer()
        {
            var product = await ProductAsync();

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 3, T0)]));
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 0, T0.AddMinutes(15))]));

            var sensor = Sensor(product, ".logs/app/main/Credentials in logs");
            var policy = Assert.Single(sensor.Policies);
            var condition = Assert.Single(policy.Conditions);

            Assert.Equal(Template, policy.Template);
            Assert.Equal((PolicyOperation.IsChangedToError, PolicyProperty.Status), (condition.Operation, condition.Property));
            Assert.True(policy.Destination.IsFromParentChats);
            Assert.Contains(_databaseCoreManager.DatabaseCore.GetAllPolicies(), entity => new Guid(entity.Id) == policy.Id);
            Assert.Contains(policy.Id.ToString(), sensor.ToEntity().Policies);
            Assert.Equal("Integer counter", sensor.Description);
        }

        [Fact]
        public async Task TheDefaultAlert_IsJournaledWithTheSensor_UnderTheServersName()
        {
            var records = new ConcurrentQueue<JournalRecordModel>();
            var journal = new Mock<HSMServer.Core.Journal.IJournalService>();
            journal.Setup(j => j.AddRecord(It.IsAny<JournalRecordModel>())).Callback<JournalRecordModel>(records.Enqueue);

            var snapshot = new Mock<HSMServer.Core.TreeStateSnapshot.ITreeStateSnapshot>();
            snapshot.Setup(a => a.Keys).Returns(new HSMServer.Core.TreeStateSnapshot.StateCollection<HSMServer.Core.TreeStateSnapshot.States.LastKeyState,
                HSMDatabase.AccessManager.DatabaseEntities.SnapshotEntity.LastKeyStateEntity>());

            await using var cache = new TreeValuesCache(_databaseCoreManager.DatabaseCore, snapshot.Object, journal.Object, _alertScheduleProvider,
                new HSMServer.Core.ChangeSets.ChangeSetJournal(_databaseCoreManager.DatabaseCore));
            var product = await cache.AddProductAsync($"defaults_{Guid.NewGuid():N}", Guid.Empty);

            Assert.Empty(await new ServerSensorValues(cache).AddServerValuesAsync(product.Id, [Value(".logs/a/b/Credentials in logs", 1, T0)]));

            Assert.Contains(records, r => r.PropertyName == "sensor" && r.Initiator == HSMServer.Core.TableOfChanges.InitiatorInfo.AsSystemInfo(Initiator).ToString());
            Assert.Contains(records, r => r.PropertyName?.StartsWith("Alert", StringComparison.Ordinal) == true && r.NewValue?.Contains("credentials") == true);
        }

        [Fact]
        public async Task AFirstValueInError_IsAChangeToError_AndSendsTheAlert()
        {
            var product = await ProductAsync(inFolder: true);
            var alerts = new ConcurrentQueue<AlertMessage>();
            void Record(AlertMessage message) => alerts.Enqueue(message);

            _valuesCache.NewAlertMessageEvent += Record;

            try
            {
                Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 3, T0, error: true, baseline: T0.AddMinutes(-60))]));

                var sensor = Sensor(product, ".logs/app/main/Credentials in logs");
                Assert.Equal(HSMCommon.Model.SensorStatus.Error, sensor.Status?.Status);
                Assert.Equal(3, ((HSMCommon.Model.IntegerValue)sensor.LastValue).Value);

                var message = Assert.Single(alerts, m => m.SensorId == sensor.Id);
                Assert.Contains(message, a => a.LastComment?.Contains("3 lines look like credentials") == true);

                // The same Error again is no change: nothing more is sent.
                Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 4, T0.AddMinutes(15), error: true)]));
                Assert.Single(alerts, m => m.SensorId == sensor.Id);
            }
            finally
            {
                _valuesCache.NewAlertMessageEvent -= Record;
            }
        }

        [Fact]
        public async Task TheBaseline_ComesBeforeTheFirstValue_AndOnlyAtCreation()
        {
            var product = await ProductAsync();
            const string path = ".logs/app/main/Errors";

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(path, 2, T0.AddMinutes(5), baseline: T0)]));
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(path, 5, T0.AddMinutes(10), baseline: T0.AddMinutes(5))]));

            var history = await _valuesCache.GetSensorValuesPage(Sensor(product, path).Id, T0.AddDays(-1), T0.AddDays(1), 10).Flatten();

            Assert.Equal([(T0, 0), (T0.AddMinutes(5), 2), (T0.AddMinutes(10), 5)],
                history.Cast<HSMCommon.Model.IntegerValue>().Select(v => (v.Time, v.Value)).OrderBy(v => v.Time));
        }

        [Fact]
        public async Task AnAlertTheUserRemoved_IsNotAddedAgain_AndASensorThatExists_IsNotTouched()
        {
            var product = await ProductAsync();
            const string path = ".logs/app/main/Credentials in logs";

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(path, 1, T0)]));
            var sensor = Sensor(product, path);
            var update = new SensorUpdate { Id = sensor.Id, Policies = [], Initiator = HSMServer.Core.TableOfChanges.InitiatorInfo.AsUser("admin") };
            Assert.True((await _valuesCache.UpdateSensorAsync(update)).IsOk);
            Assert.Empty(sensor.Policies);

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(path, 1, T0.AddMinutes(15))]));
            Assert.Empty(sensor.Policies);

            // A sensor the user made on the path before the server posted to it keeps what it has.
            await _valuesCache.AddOrUpdateSensorAsync(new HSMServer.Core.Model.Requests.SensorAddOrUpdateRequest(product.Id, ".logs/app/main/Lines")
            {
                Update = new SensorUpdate { Id = Guid.Empty, Description = "mine" },
                Type = HSMCommon.Model.SensorType.Integer,
                TypeIsExplicit = true,
            });
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Lines", 1, T0)]));
            Assert.Equal("mine", Sensor(product, ".logs/app/main/Lines").Description);
            Assert.Empty(Sensor(product, ".logs/app/main/Lines").Policies);
        }

        [Fact]
        public async Task TheInheritedTtl_IsCreatedSwitchedOff()
        {
            var product = await ProductAsync();
            var ttl = await _valuesCache.UpdateProductAsync(new ProductUpdate
            {
                Id = product.Id,
                Initiator = HSMServer.Core.TableOfChanges.InitiatorInfo.AsUser("admin"),
                TTLPolicies =
                [
                    new PolicyUpdate
                    {
                        TTL = TimeSpan.FromMinutes(10).Ticks,
                        Destination = new PolicyDestinationUpdate(),
                        Initiator = HSMServer.Core.TableOfChanges.InitiatorInfo.AsUser("admin"),
                        ConfirmationPeriod = 0,
                        Conditions = [],
                    },
                ],
            }, default);
            Assert.True(ttl.IsOk, ttl.Error);

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Last line", 1, T0, disableTtl: true)]));
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".tables/Rows", 1, T0, disableTtl: false, template: null)]));

            Assert.NotEmpty(Sensor(product, ".logs/app/main/Last line").Policies.TTLPolicies);
            Assert.All(Sensor(product, ".logs/app/main/Last line").Policies.TTLPolicies, p => Assert.True(p.IsDisabled));
            Assert.Contains(Sensor(product, ".tables/Rows").Policies.TTLPolicies, p => !p.IsDisabled);
        }


        [Fact]
        public async Task TheFoldersAlertTemplates_StillApply_SoTheirTtlWatchesTheStream()
        {
            var folderId = Guid.NewGuid();
            var product = await _valuesCache.AddProductAsync($"defaults_{Guid.NewGuid():N}", Guid.Empty);
            Assert.True((await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, FolderId = folderId }, default)).IsOk);

            var ttl = new TimeIntervalSettingProperty();
            ttl.TrySetValue(new TimeIntervalModel(TimeSpan.FromMinutes(30).Ticks));

            var template = new AlertTemplateModel
            {
                Name = $"silent streams {Guid.NewGuid():N}",
                FolderId = folderId,
                SensorType = (byte)HSMCommon.Model.SensorType.TimeSpan,
                Paths = ["*/.logs/*/*/Last line"],
                TtlEntries = [new TtlEntry(new TTLPolicy(ttl, null), ttl.Value ?? TimeIntervalModel.None)],
            };
            template.TryApplyPathTemplates(out _);
            var (added, error, _) = await _valuesCache.AddAlertTemplateAsync(template);
            Assert.True(added, error);

            var value = new ServerSensorValue(new ApiValues.TimeSpanSensorValue { Path = ".logs/app/main/Last line", Value = TimeSpan.FromSeconds(5), Time = T0 },
                "Age of the last line", Unit.Seconds, Initiator) { Defaults = new ServerSensorDefaults { DisableTtl = true } };

            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [value]));

            var policy = Assert.Single(Sensor(product, ".logs/app/main/Last line").Policies.TTLPolicies, p => p.TemplateId == template.Id);
            Assert.False(policy.IsDisabled);
        }


        private ServerSensorValue Value(string path, int value, DateTime time, bool error = false, DateTime? baseline = null, bool disableTtl = true,
            string template = Template) =>
            new(new ApiValues.IntSensorValue { Path = path, Value = value, Time = time, Status = error ? HSMSensorDataObjects.SensorStatus.Error : HSMSensorDataObjects.SensorStatus.Ok },
                "Integer counter", Unit.Count, Initiator)
            {
                Defaults = new ServerSensorDefaults
                {
                    DisableTtl = disableTtl,
                    AlertTemplate = template,
                    Baseline = baseline is { } at ? new ApiValues.IntSensorValue { Path = path, Value = 0, Time = at } : null,
                },
            };

        [Fact]
        public async Task ABlockedSensor_AndAPathOfAnotherType_AreAnsweredSoTheCallerCanTellThemApart()
        {
            var product = await ProductAsync();
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Errors", 1, T0)]));

            // A decimal at the path of an integer sensor (a definition switched from count to avg).
            var mismatch = await _values.AddServerValuesAsync(product.Id,
                [new ServerSensorValue(new ApiValues.DoubleSensorValue { Path = ".logs/app/main/Errors", Value = 1.5, Time = T0.AddMinutes(5) }, "avg", null, Initiator)]);
            Assert.True(ServerValueAnswers.IsPathConflict(mismatch[".logs/app/main/Errors"]), mismatch[".logs/app/main/Errors"]);
            Assert.False(ServerValueAnswers.IsBlocked(mismatch[".logs/app/main/Errors"]));

            var sensor = Sensor(product, ".logs/app/main/Errors");
            Assert.True((await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = sensor.Id, State = SensorState.Blocked, Initiator = HSMServer.Core.TableOfChanges.InitiatorInfo.System })).IsOk);

            var blocked = await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Errors", 2, T0.AddMinutes(10))]);
            Assert.True(ServerValueAnswers.IsBlocked(blocked[".logs/app/main/Errors"]), blocked[".logs/app/main/Errors"]);
            Assert.False(ServerValueAnswers.IsPathConflict(blocked[".logs/app/main/Errors"]));
        }

        [Fact]
        public async Task AValueForAProductDeletedMeanwhile_IsRefused_AndRecreatesNothing()
        {
            var product = await ProductAsync();
            Assert.Empty(await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 1, T0)]));

            // A tick's values queued before the delete reach the product's queue after it.
            await _valuesCache.RemoveProductAsync(product.Id);
            var answer = await _values.AddServerValuesAsync(product.Id, [Value(".logs/app/main/Credentials in logs", 2, T0.AddMinutes(15))]);

            Assert.Contains(product.Id.ToString(), answer.Keys);
            Assert.False(_valuesCache.TryGetProduct(product.Id, out _));
            Assert.DoesNotContain(_valuesCache.GetProducts(), p => p.Id == product.Id);
        }

        private async Task<ProductModel> ProductAsync(bool inFolder = false)
        {
            var product = await _valuesCache.AddProductAsync($"defaults_{Guid.NewGuid():N}", Guid.Empty);

            if (inFolder)
            {
                var folder = await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, FolderId = Guid.NewGuid() }, default);
                Assert.True(folder.IsOk, folder.Error);
            }

            return product;
        }

        private BaseSensorModel Sensor(ProductModel product, string path)
        {
            Assert.True(_valuesCache.TryGetSensorByPath(product.Id, path, out var sensor), path);
            return sensor;
        }
    }
}
