using ColPack.Batches;
using HSMCommon.Model;
using HSMDatabase.AccessManager.DatabaseEntities;
using HSMDatabase.AccessManager.DatabaseEntities.SnapshotEntity;
using HSMDatabase.AccessManager.TableBlocks;
using HSMServer.Core.Cache;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Model;
using HSMServer.Core.Model.NodeSettings;
using HSMServer.Core.Model.Policies;
using HSMServer.Core.Model.Requests;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.TreeValuesCacheTests.Fixture;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.TreeStateSnapshot;
using HSMServer.Core.TreeStateSnapshot.States;
using HSMTableBlocks;
using Moq;
using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.TreeValuesCacheTests
{
    /// <summary>
    /// The table sensor kind (ADR-0021, #1844): registration with a schema, what it refuses, and how a tree with a
    /// sensor entity this build cannot build still loads (the rollback rule).
    /// </summary>
    // The fixture database is shared by every test in the class, so each test works under its own node name.
    public class TableSensorTests : MonitoringCoreTestsBase<TableSensorFixture>
    {
        private readonly TableSensorFixture _fixture;

        private static readonly TableSchema Quotes = Schema(("time", TableColumnType.Time), ("bid", TableColumnType.Double), ("ask", TableColumnType.Double));


        public TableSensorTests(TableSensorFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _fixture = fixture;
        }


        [Fact]
        public async Task Registration_CreatesATableSensor_WithItsSchema_AndPersistsIt()
        {
            _valuesCache.TableBlockSequence = () => 4242;
            var path = $"{Unique()}/quotes";

            var result = await RegisterTableAsync(path, Quotes);

            Assert.True(result.IsOk, result.Error);
            var sensor = Assert.IsType<TableSensorModel>(GetSensor(path));
            Assert.Equal(SensorType.Table, sensor.Type);
            Assert.True(sensor.Schema.SameAs(Quotes));
            Assert.Equal(4242, sensor.FirstSequence);
            Assert.Null(sensor.LastValue);
            Assert.False(sensor.HasData);

            var entity = StoredEntity(sensor.Id);
            Assert.Equal((byte)SensorType.Table, entity.Type);
            Assert.Equal(Quotes.Id, entity.Table.SchemaId);
            Assert.Equal(4242, entity.Table.FirstSequence);
            Assert.Equal(["time", "bid", "ask"], entity.Table.Columns.Select(c => c.Name));
            Assert.Equal([(byte)1, (byte)3, (byte)3], entity.Table.Columns.Select(c => c.Type));

            // A restart builds the same sensor from the entity.
            await using var restarted = BuildCacheOverTheSameDatabase();
            Assert.True(restarted.TryGetSensorByPath(_fixture.Product, path, out var reloaded));
            var table = Assert.IsType<TableSensorModel>(reloaded);
            Assert.True(table.Schema.SameAs(Quotes));
            Assert.Equal(4242, table.FirstSequence);
        }

        [Fact]
        public async Task Registration_Again_WithTheSameSchema_IsOk_AndWithAnotherSchema_IsRefused()
        {
            var path = $"{Unique()}/quotes";
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            var sensor = GetSensor(path);

            var again = await RegisterTableAsync(path, Schema(("time", TableColumnType.Time), ("bid", TableColumnType.Double), ("ask", TableColumnType.Double)), "described");
            Assert.True(again.IsOk, again.Error);
            Assert.Equal("described", sensor.Description);

            foreach (var other in new[]
            {
                Schema(("time", TableColumnType.Time), ("bid", TableColumnType.Double)),
                Schema(("time", TableColumnType.Time), ("bid", TableColumnType.Double), ("ask", TableColumnType.Int64)),
                Schema(("time", TableColumnType.Time), ("bid", TableColumnType.Double), ("Ask", TableColumnType.Double)),
            })
            {
                var refused = await RegisterTableAsync(path, other, "changed");

                AssertRefusal(refused);
                Assert.Contains("is registered with the schema (time Time, bid Double, ask Double)", refused.Error);
                Assert.Contains("is refused", refused.Error);
            }

            Assert.Same(sensor, GetSensor(path));
            Assert.True(((TableSensorModel)sensor).Schema.SameAs(Quotes));
            Assert.Equal("described", sensor.Description);
            Assert.Equal(Quotes.Id, StoredEntity(sensor.Id).Table.SchemaId);
        }

        [Fact]
        public async Task Registration_IsRefused_OnAPathOfAnotherKind_WithoutASchema_AndAsAnotherKindOnATablePath()
        {
            var root = Unique();
            var integer = await CreateIntSensorAsync($"{root}/int");

            var onInteger = await RegisterTableAsync($"{root}/int", Quotes);
            AssertRefusal(onInteger);
            Assert.Contains("cannot become a table sensor", onInteger.Error);
            Assert.Same(integer, GetSensor($"{root}/int"));

            var noSchema = await RegisterTableAsync($"{root}/none", null);
            AssertRefusal(noSchema);
            Assert.Contains("needs a schema", noSchema.Error);
            Assert.False(_valuesCache.TryGetSensorByPath(_fixture.Product, $"{root}/none", out _));

            Assert.True((await RegisterTableAsync($"{root}/table", Quotes)).IsOk);
            var asDouble = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/table")
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Double,
                TypeIsExplicit = true,
            });
            AssertRefusal(asDouble);
            Assert.Contains("is a table sensor", asDouble.Error);
            Assert.IsType<TableSensorModel>(GetSensor($"{root}/table"));
        }

        [Fact]
        public async Task A_value_addressed_to_a_table_sensor_is_rejected()
        {
            var path = $"{Unique()}/quotes";
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            var sensor = GetSensor(path);

            foreach (var type in new[] { SensorType.Integer, SensorType.Double, SensorType.String })
            {
                var value = SensorValuesFactory.BuildSensorValue(type, path, DateTime.UtcNow);

                // Refused to its sender as well (#1991): a table sensor has no values.
                var result = await _valuesCache.AddSensorValueAsync(_fixture.Key, _fixture.Product, value);
                Assert.Equal($"sensor \"{path}\" is Table, a value of type {type} is refused", result.Error);
            }

            Assert.Same(sensor, GetSensor(path));
            Assert.Null(sensor.LastValue);
            Assert.False(sensor.HasData);
            Assert.Equal(0, await CountHistoryRowsAsync(sensor.Id));
            Assert.False(sensor.TryAddValue(new IntegerValue { Value = 1, Time = DateTime.UtcNow }));
            Assert.Throws<NotSupportedException>(() => sensor.GetEmptyValue());

            var edit = await _valuesCache.UpdateSensorValueAsync(new UpdateSensorValueRequestModel(sensor.Id, path)
            {
                Id = sensor.Id,
                Comment = "edited",
                Value = "1",
                Initiator = InitiatorInfo.System,
            });
            AssertRefusal(edit);
            Assert.Contains("table sensor", edit.Error);
            Assert.Null(sensor.LastValue);
        }

        [Fact]
        public async Task A_table_sensor_takes_no_alerts_no_ttl_and_no_aggregation()
        {
            var root = Unique();
            var integer = await CreateIntSensorAsync($"{root}/int");

            // The node gets a TTL policy: a sensor created under it inherits it, a table sensor does not.
            var nodeTtl = await _valuesCache.UpdateProductAsync(new ProductUpdate
            {
                Id = integer.Parent.Id,
                TTLPolicies = [TtlUpdate(TimeSpan.FromMinutes(30))],
                Initiator = InitiatorInfo.System,
            }, default);
            Assert.True(nodeTtl.IsOk, nodeTtl.Error);

            Assert.True((await RegisterTableAsync($"{root}/table", Quotes)).IsOk);
            var table = GetSensor($"{root}/table");
            var sibling = await CreateIntSensorAsync($"{root}/int2");

            Assert.NotEmpty(sibling.Policies.TTLPolicies);
            Assert.Empty(table.Policies.TTLPolicies);
            Assert.Empty(table.Policies);
            Assert.False(table.CheckTimeout());

            foreach (var update in new[]
            {
                new SensorUpdate { Id = table.Id, TTLPolicies = [TtlUpdate(TimeSpan.FromMinutes(5))], Initiator = InitiatorInfo.System },
                new SensorUpdate { Id = table.Id, Policies = [DataPolicy()], Initiator = InitiatorInfo.System },
                new SensorUpdate { Id = table.Id, AggregateValues = true, Initiator = InitiatorInfo.System },
            })
            {
                var result = await _valuesCache.UpdateSensorAsync(update);

                AssertRefusal(result);
                Assert.Contains("is a table sensor", result.Error);
            }

            Assert.Empty(table.Policies.TTLPolicies);
            Assert.Empty(table.Policies);
            Assert.False(table.AggregateValues);

            // A description is fine.
            Assert.True((await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = table.Id, Description = "ticks" })).IsOk);
            Assert.Equal("ticks", table.Description);
        }

        [Fact]
        public async Task A_table_sensor_refuses_Grafana_and_still_takes_switching_it_off()
        {
            // #2156: Grafana reads values, which a table sensor does not have. An update or a registration that
            // switches Grafana on is refused; switching it off (a sensor that has it from before) is fine.
            var root = Unique();
            Assert.True((await RegisterTableAsync($"{root}/table", Quotes)).IsOk);
            var table = GetSensor($"{root}/table");

            var enable = await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = table.Id, Integration = Integration.Grafana, Initiator = InitiatorInfo.System });

            AssertRefusal(enable);
            Assert.Contains("is a table sensor", enable.Error);
            Assert.Equal(Integration.None, table.Integration);

            var disable = await _valuesCache.UpdateSensorAsync(new SensorUpdate { Id = table.Id, Integration = Integration.None, Initiator = InitiatorInfo.System });
            Assert.True(disable.IsOk, disable.Error);

            var registration = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/grafana")
            {
                Update = new SensorUpdate { Id = Guid.Empty, Integration = Integration.Grafana },
                Type = SensorType.Table,
                TypeIsExplicit = true,
                Schema = Quotes,
            });

            AssertRefusal(registration);
            Assert.Contains("is a table sensor", registration.Error);
            Assert.False(_valuesCache.TryGetSensorByPath(_fixture.Product, $"{root}/grafana", out _));
        }

        [Fact]
        public async Task No_alert_template_matches_a_table_sensor()
        {
            var path = $"{Unique()}/quotes";
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            var sensor = GetSensor(path);

            foreach (var type in new[] { AlertTemplateModel.AnyType, (byte)SensorType.Table })
            {
                var template = new AlertTemplateModel
                {
                    Name = $"Table template {Guid.NewGuid():N}",
                    FolderId = _fixture.Folder,
                    SensorType = type,
                    Paths = [$"{TableSensorFixture.ProductName}/**"],
                };
                Assert.True(template.TryApplyPathTemplates(out var errors), errors);

                Assert.False(template.IsMatch(sensor));
            }
        }

        [Fact]
        public async Task A_table_sensor_never_moves()
        {
            var root = Unique();
            Assert.True((await RegisterTableAsync($"{root}/quotes", Quotes)).IsOk);
            var table = GetSensor($"{root}/quotes");
            var integer = await CreateIntSensorAsync($"{root}/int");

            // A move, a rename, and a move onto a free path in another node.
            foreach (var destination in new[] { $"{root}/renamed", $"{root}/other/quotes", $"{Unique()}/quotes" })
            {
                var moved = await _valuesCache.MoveSensorAsync(table.Id, _fixture.Product, destination);
                Assert.Equal(SensorMoveOutcome.NotSupported, moved.Outcome);
                Assert.Contains($"{root}/quotes", moved.Error);
                Assert.Contains("table sensor", moved.Error);

                var preview = _valuesCache.PreviewMove(table.Id, _fixture.Product, destination);
                Assert.Equal(SensorMoveOutcome.NotSupported, preview.Outcome);
            }

            // A merge in either direction.
            Assert.True((await RegisterTableAsync($"{root}/quotes2", Quotes)).IsOk);
            Assert.Equal(SensorMoveOutcome.NotSupported,
                (await _valuesCache.MoveSensorAsync(table.Id, _fixture.Product, $"{root}/quotes2", SensorMoveConflict.Merge)).Outcome);
            var onto = await _valuesCache.MoveSensorAsync(integer.Id, _fixture.Product, $"{root}/quotes", SensorMoveConflict.Merge);
            Assert.Equal(SensorMoveOutcome.Conflict, onto.Outcome);
            Assert.Contains("Table", onto.Error);

            // A collector that lists the table's path as a previous path of a new one.
            var previous = await _valuesCache.ApplyPreviousPathsAsync(_fixture.Key, _fixture.Product, $"{root}/quotes3", [$"{root}/quotes"], SensorType.Table, InitiatorInfo.System);
            Assert.True(previous.IsOk);

            Assert.Same(table, GetSensor($"{root}/quotes"));
            Assert.Equal($"{root}/quotes", table.Path);
            Assert.Empty(table.Aliases);
            Assert.Same(integer, GetSensor($"{root}/int"));
            Assert.False(_valuesCache.TryGetSensorByPath(_fixture.Product, $"{root}/renamed", out _));
        }

        [Fact]
        public async Task A_node_above_a_table_sensor_is_not_renamed()
        {
            var root = Unique();
            Assert.True((await RegisterTableAsync($"{root}/inner/quotes", Quotes)).IsOk);
            var table = GetSensor($"{root}/inner/quotes");
            var inner = table.Parent;
            var outer = inner.Parent;

            foreach (var node in new[] { inner, outer })
            {
                var result = await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = node.Id, Name = "renamed" }, default);

                // No node below a root is renamed (#1881), so the node above a table sensor is refused by
                // that rule, which names the node, not the table sensor.
                AssertRefusal(result);
                Assert.Contains(node.FullPath, result.Error);
                Assert.Contains("only a root product can be renamed", result.Error);
            }

            Assert.Equal("inner", inner.DisplayName);
            Assert.Equal($"{root}/inner/quotes", table.Path);
        }

        [Fact]
        public async Task History_clear_and_retention_skip_a_table_sensor()
        {
            var root = Unique();
            Assert.True((await RegisterTableAsync($"{root}/quotes", Quotes)).IsOk);
            var table = GetSensor($"{root}/quotes");
            var integer = await CreateIntSensorAsync($"{root}/int");

            var direct = await _valuesCache.ClearSensorHistoryAsync(new ClearHistoryRequest(table.Id));
            AssertRefusal(direct);
            Assert.Contains("not supported", direct.Error);

            // A node clear clears the other sensors and leaves the table sensor alone.
            await _valuesCache.ClearNodeHistoryAsync(new ClearHistoryRequest(table.Parent.Id));
            Assert.Equal(0, await CountHistoryRowsAsync(integer.Id));

            await _valuesCache.CheckSensorsHistoryAsync();
            Assert.Same(table, GetSensor($"{root}/quotes"));
        }

        [Fact]
        public async Task A_table_sensor_is_never_self_destroyed()
        {
            var path = $"{Unique()}/quotes";
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            var table = GetSensor(path);

            var result = await _valuesCache.UpdateSensorAsync(new SensorUpdate
            {
                Id = table.Id,
                SelfDestroy = new TimeIntervalModel(1),
            });
            Assert.True(result.IsOk, result.Error);

            Assert.True(table.SelfDestroyIsActive);
            Assert.False(table.ShouldDestroy());
        }

        [Fact]
        public async Task A_table_registration_that_carries_alerts_or_aggregation_is_refused_before_anything_is_created()
        {
            var root = Unique();

            foreach (var (name, update) in new[]
            {
                ("ttl", new SensorUpdate { Id = Guid.Empty, TTLPolicies = [TtlUpdate(TimeSpan.FromMinutes(5))] }),
                ("alert", new SensorUpdate { Id = Guid.Empty, Policies = [DataPolicy()] }),
                ("aggregate", new SensorUpdate { Id = Guid.Empty, AggregateValues = true }),
            })
            {
                var result = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/{name}")
                {
                    Update = update,
                    Type = SensorType.Table,
                    TypeIsExplicit = true,
                    Schema = Quotes,
                });

                AssertRefusal(result);
                Assert.Contains("is a table sensor", result.Error);
                Assert.False(_valuesCache.TryGetSensorByPath(_fixture.Product, $"{root}/{name}", out _), $"{name}: a sensor was created");
            }

            // The same for a registration without a type on an existing table sensor.
            Assert.True((await RegisterTableAsync($"{root}/table", Quotes)).IsOk);
            var untyped = await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/table")
            {
                Update = new SensorUpdate { Id = Guid.Empty, Policies = [DataPolicy()] },
                Type = SensorType.Boolean,
                TypeIsExplicit = false,
            });
            AssertRefusal(untyped);
            Assert.Empty(GetSensor($"{root}/table").Policies);
        }

        [Fact]
        public async Task A_store_fault_during_a_table_registration_is_still_a_fault()
        {
            // The other side of the refusals (#1756): a write the store failed on can pass on a repeat,
            // so it stays a fault, which the transports answer 500 and the collector sends again.
            var path = $"{Unique()}/quotes";
            var failing = new FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false)
            {
                ShouldFailSensorAdd = e => e.Type == (byte)SensorType.Table,
            };
            await using var cache = BuildCacheOverTheSameDatabase(failing);

            var result = await cache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, path)
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Table,
                TypeIsExplicit = true,
                Schema = Quotes,
            });

            Assert.False(result.IsOk);
            Assert.True(result.IsFault, result.Error);
            Assert.False(cache.TryGetSensorByPath(_fixture.Product, path, out _));
        }

        // #2009: a refusal is a mistake of the sender, which the sender is answered with. The server's log says it
        // once per product and path at Warn and then on every 1000th, never at Error: an Error per attempt put a
        // script or a client that repeats the call into the error log with no limit.
        [Fact]
        public async Task A_refused_registration_is_warned_of_once_per_path_and_then_every_thousandth_never_at_Error()
        {
            var path = $"{Unique()}/quotes";
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            var other = Schema(("time", TableColumnType.Time), ("ask", TableColumnType.Double));

            using var warns = new WarnCapture(path);
            using var errors = new WarnCapture(path, LogLevel.Error);

            for (var i = 0; i < 1000; i++)
                AssertRefusal(await RegisterTableAsync(path, other));

            Assert.Empty(errors.Lines);
            Assert.Equal(2, warns.Lines.Count);
            Assert.Contains("is refused", warns.Lines[0]);
            Assert.Contains($"product '{TableSensorFixture.ProductName}'", warns.Lines[0]);
            Assert.Contains("(total 1)", warns.Lines[0]);
            Assert.Contains("(total 1000)", warns.Lines[1]);
        }

        // The counter is per (product, path) (#2009): a path is relative to its product, so the same wrong
        // path in two products is two first occurrences, two Warn lines, each naming its product.
        [Fact]
        public async Task The_same_path_in_two_products_is_counted_and_warned_of_per_product()
        {
            var path = $"{Unique()}/quotes";
            var other = Schema(("time", TableColumnType.Time), ("ask", TableColumnType.Double));
            var second = await _valuesCache.AddProductAsync($"Second{Unique()}", Guid.Empty);

            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);
            Assert.True((await RegisterTableAsync(_valuesCache, second.Id, path, Quotes)).IsOk);

            using var warns = new WarnCapture(path);

            AssertRefusal(await RegisterTableAsync(path, other));
            AssertRefusal(await RegisterTableAsync(_valuesCache, second.Id, path, other));

            Assert.Equal(2, warns.Lines.Count);
            Assert.Contains($"product '{TableSensorFixture.ProductName}'", warns.Lines[0]);
            Assert.Contains($"product '{second.DisplayName}'", warns.Lines[1]);
        }

        // A registration that goes through spends its pair's refusal counter (#2009): fixed and then broken
        // again, the path is a first occurrence once more, not a silent total that waits for the next 1000th.
        [Fact]
        public async Task A_registration_that_succeeds_spends_its_paths_refusal_counter()
        {
            var path = $"{Unique()}/quotes";
            var other = Schema(("time", TableColumnType.Time), ("ask", TableColumnType.Double));

            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);

            using var warns = new WarnCapture(path);

            AssertRefusal(await RegisterTableAsync(path, other));
            Assert.Contains("(total 1)", Assert.Single(warns.Lines));

            // Fixed: the registered schema again is a successful registration.
            Assert.True((await RegisterTableAsync(path, Quotes)).IsOk);

            // Broken again: a first occurrence once more, not a silent total 2.
            AssertRefusal(await RegisterTableAsync(path, other));
            Assert.Equal(2, warns.Lines.Count);
            Assert.All(warns.Lines, line => Assert.Contains("(total 1)", line));
        }

        [Fact]
        public async Task Every_kind_of_refused_registration_is_a_Warn_and_a_failed_one_stays_an_Error()
        {
            var root = Unique();
            await CreateIntSensorAsync($"{root}/int");
            Assert.True((await RegisterTableAsync($"{root}/table", Quotes)).IsOk);
            Assert.True((await RegisterTableAsync($"{root}/anotherTable", Quotes)).IsOk);

            // The failed registration lives under a root of its own: its Error line names its path, and the
            // counts here stay about the refused paths of this root alone.
            var failedRoot = Unique();

            using var warns = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{root}/")), LogLevel.Warn);
            using var refusedAtError = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{root}/")), LogLevel.Error);
            using var failedAtError = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{failedRoot}/")), LogLevel.Error);

            // Five refusals, one of each kind, under five paths: each is one Warn.
            AssertRefusal(await RegisterTableAsync($"{root}/table", Schema(("time", TableColumnType.Time), ("ask", TableColumnType.Double))));
            AssertRefusal(await RegisterTableAsync($"{root}/none", null));
            AssertRefusal(await RegisterTableAsync($"{root}/int", Quotes));
            AssertRefusal(await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/anotherTable")
            {
                Update = new SensorUpdate { Id = Guid.Empty },
                Type = SensorType.Double,
                TypeIsExplicit = true,
            }));
            AssertRefusal(await _valuesCache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{root}/withAlert")
            {
                Update = new SensorUpdate { Id = Guid.Empty, Policies = [DataPolicy()] },
                Type = SensorType.Table,
                TypeIsExplicit = true,
                Schema = Quotes,
            }));

            // A registration that failed in the store is the other side (#1756): still an Error, and one that
            // names the sensor it failed on — a block store that cannot open fails a table registration
            // before anything is created.
            await using (var cache = BuildCacheOverTheSameDatabase())
            {
                cache.OpenTableBlockStore = () => throw new TableBlockStoreException("the block store cannot be opened (test)");

                var fault = await cache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(_fixture.Product, $"{failedRoot}/quotes")
                {
                    Update = new SensorUpdate { Id = Guid.Empty },
                    Type = SensorType.Table,
                    TypeIsExplicit = true,
                    Schema = Quotes,
                });

                Assert.True(fault.IsFault, fault.Error);
            }

            Assert.True(warns.Lines.Count == 5, string.Join("\n", warns.Lines));
            Assert.Empty(refusedAtError.Lines);
            Assert.Contains($"Table sensor '{failedRoot}/quotes' was not created", Assert.Single(failedAtError.Lines));
        }

        // The counters are bounded (#2009), but never by forgetting a pair that keeps coming back: past the
        // cap no new (product, path) pair is counted — its refusals join one shared counter, rate-limited the
        // same way, every line carrying the refusal that reached it — and a counted pair keeps its own
        // counter, so a crowd of rotating distinct paths cannot turn every refusal into a first occurrence
        // again. A cache of its own, so that the pair counts and the shared counter start at zero whatever
        // the rest of the class refused.
        [Fact]
        public async Task Refused_registration_counters_are_bounded_without_forgetting_the_paths_that_return()
        {
            var root = Unique();
            await using var cache = BuildCacheOverTheSameDatabase();

            using var warns = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{root}/p")), LogLevel.Warn);
            using var overflow = new WarnCapture((Func<string, bool>)(line => line.Contains("counted together")), LogLevel.Warn);
            using var errors = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{root}/p")), LogLevel.Error);

            await FillTheRefusedRegistrationCapAsync(cache, root, warns, overflow);

            // A thousand more distinct pairs: none is counted and no per-path line is written; the shared
            // counter says so on its first occurrence and on its thousandth, as a counted pair would.
            for (var i = 0; i < 1000; i++)
                AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/x{i}", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations, warns.Lines.Count);
            Assert.Equal(2, overflow.Lines.Count);
            Assert.Contains("(total 1)", overflow.Lines[0]);
            Assert.Contains("(total 1000)", overflow.Lines[1]);

            // The shared line is a useful sample, not a generic sentence: each names the pair that reached
            // it, its refusal, and its product, so an operator still sees what is being refused past the cap.
            Assert.Contains($"Table sensor '{root}/x0'", overflow.Lines[0]);
            Assert.Contains($"product '{TableSensorFixture.ProductName}'", overflow.Lines[0]);
            Assert.Contains($"Table sensor '{root}/x999'", overflow.Lines[1]);

            // The steady state this bound is for: a pair that returns is no first occurrence again — the
            // first path of the cap is a silent total 2, and a pair from past the cap a silent shared 1001.
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/p0", null));
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/x0", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations, warns.Lines.Count);
            Assert.Equal(2, overflow.Lines.Count);

            Assert.Empty(errors.Lines);
        }

        // A pair's slot is held while its path keeps being refused and freed RefusedRegistrationExpiry after the last
        // one (#2009 round 2): the cap measures CURRENT offenders, so a burst of unique wrong paths, or the pairs of a
        // product since removed, does not fill it for the rest of the process's life. A pair that returns after the
        // window is a first occurrence again; one that recurs within it keeps its total. The window is passed by
        // backdating the stamps, not by waiting it out.
        [Fact]
        public async Task An_expired_refused_pair_frees_its_slot_and_is_a_first_occurrence_again()
        {
            var root = Unique();
            await using var cache = BuildCacheOverTheSameDatabase();

            using var warns = new WarnCapture((Func<string, bool>)(line => line.Contains($"'{root}/")), LogLevel.Warn);
            using var overflow = new WarnCapture((Func<string, bool>)(line => line.Contains("counted together")), LogLevel.Warn);

            await FillTheRefusedRegistrationCapAsync(cache, root, warns, overflow);

            // The window passes: every counted pair is now older than the expiry.
            cache.BackdateRefusedRegistrations((long)TimeSpan.FromHours(25).TotalMilliseconds);

            // A pair that returns after the window is a first occurrence again, not a silent total 2: its
            // expired entry is reset where it stands, before any sweep has run.
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/p0", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations + 1, warns.Lines.Count);
            Assert.Contains($"Table sensor '{root}/p0'", warns.Lines[TreeValuesCache.MaxRefusedRegistrations]);
            Assert.Contains("(total 1)", warns.Lines[TreeValuesCache.MaxRefusedRegistrations]);

            // A fresh pair is counted and warned of as well, not sent to the shared counter: the expired
            // pairs have freed their slots.
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/fresh", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations + 2, warns.Lines.Count);
            Assert.Contains($"Table sensor '{root}/fresh'", warns.Lines[TreeValuesCache.MaxRefusedRegistrations + 1]);

            // Within the window the totals hold: both pairs are silent 2s, and nothing overflows.
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/p0", null));
            AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/fresh", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations + 2, warns.Lines.Count);
            Assert.Empty(overflow.Lines);
        }

        [Fact]
        public async Task A_sensor_entity_this_build_cannot_build_is_skipped_and_left_as_stored()
        {
            // What an older server does with a table sensor's entity (type 11 and the Table field it does not know):
            // its factory throws for the unknown type, the tree load catches that per sensor and goes on, and nothing
            // writes the entity back. This build knows 11, so the same path is driven with a type it does not know
            // (12), and with type 11 whose schema does not hold.
            var root = Unique();
            var integer = await CreateIntSensorAsync($"{root}/int");
            var parent = integer.Parent.Id.ToString();

            var unknown = Entity(parent, "future", type: 12, Quotes, firstSequence: 7);
            var badSchema = Entity(parent, "badschema", type: (byte)SensorType.Table, Quotes, firstSequence: 7) with
            {
                Table = TableSensorModel.ToEntity(Quotes, 7) with { SchemaId = Quotes.Id ^ 1 },
            };
            var noSchema = Entity(parent, "noschema", type: (byte)SensorType.Table, null, firstSequence: 0);

            foreach (var entity in new[] { unknown, badSchema, noSchema })
                _databaseCoreManager.DatabaseCore.AddSensor(entity);

            var before = new[] { unknown, badSchema, noSchema }.Select(e => Json(StoredEntity(Guid.Parse(e.Id)))).ToList();

            await using var restarted = BuildCacheOverTheSameDatabase();

            Assert.True(restarted.TryGetSensorByPath(_fixture.Product, $"{root}/int", out var loaded));
            Assert.Equal(integer.Id, loaded.Id);

            foreach (var entity in new[] { unknown, badSchema, noSchema })
                Assert.Null(restarted.GetSensor(Guid.Parse(entity.Id)));

            // Read before the restarted cache is disposed: its disposal closes the shared database.
            var after = new[] { unknown, badSchema, noSchema }.Select(e => Json(StoredEntity(Guid.Parse(e.Id)))).ToList();
            Assert.Equal(before, after);
            Assert.Contains("\"Table\":{", before[0]);
        }

        [Fact]
        public void An_entity_with_a_member_this_build_does_not_know_still_deserializes()
        {
            // The other half of the rollback: an older server reads a newer entity with the default System.Text.Json
            // options of EnvironmentDatabaseWorker, which skip members they do not know (here a future one).
            var json = Json(Entity(Guid.NewGuid().ToString(), "x", (byte)SensorType.Table, Quotes, 3))
                .Replace("\"Table\":{", "\"FutureMember\":{\"A\":1},\"Table\":{");

            var entity = JsonSerializer.Deserialize<SensorEntity>(json);

            Assert.Equal((byte)SensorType.Table, entity.Type);
            Assert.Equal(Quotes.Id, entity.Table.SchemaId);
        }


        // A refusal: an error that a repeat cannot cure, so never a fault (a fault is answered 500 and the
        // collector sends it again on every cycle).
        private static void AssertRefusal(HSMCommon.TaskResult.TaskResult result)
        {
            Assert.False(result.IsOk);
            Assert.False(result.IsFault, $"a refusal reported as a fault: {result.Error}");
            Assert.False(string.IsNullOrEmpty(result.Error));
        }

        // The shared start of the two bounded-counter tests: the cap in distinct refused pairs, each
        // counted and warned of once, nothing overflowing yet.
        private async Task FillTheRefusedRegistrationCapAsync(TreeValuesCache cache, string root, WarnCapture warns, WarnCapture overflow)
        {
            for (var i = 0; i < TreeValuesCache.MaxRefusedRegistrations; i++)
                AssertRefusal(await RegisterTableAsync(cache, _fixture.Product, $"{root}/p{i}", null));

            Assert.Equal(TreeValuesCache.MaxRefusedRegistrations, warns.Lines.Count);
            Assert.Empty(overflow.Lines);
        }

        private static TableSchema Schema(params (string Name, TableColumnType Type)[] columns) =>
            new(columns.Select(c => new TableSchemaColumn(c.Name, c.Type)));

        private static string Unique() => $"t{Guid.NewGuid():N}"[..12];

        private static string Json(SensorEntity entity) => JsonSerializer.Serialize(entity);

        private static SensorEntity Entity(string parentId, string name, byte type, TableSchema schema, long firstSequence) => new()
        {
            Id = Guid.NewGuid().ToString(),
            ProductId = parentId,
            DisplayName = name,
            Type = type,
            CreationDate = DateTime.UtcNow.Ticks,
            Table = schema is null ? null : TableSensorModel.ToEntity(schema, firstSequence),
        };

        private Task<HSMCommon.TaskResult.TaskResult> RegisterTableAsync(string path, TableSchema schema, string description = null) =>
            RegisterTableAsync(_valuesCache, _fixture.Product, path, schema, description);

        private Task<HSMCommon.TaskResult.TaskResult> RegisterTableAsync(TreeValuesCache cache, Guid productId, string path, TableSchema schema, string description = null) =>
            cache.AddOrUpdateSensorAsync(new SensorAddOrUpdateRequest(productId, path)
            {
                Update = new SensorUpdate { Id = Guid.Empty, Description = description },
                Type = SensorType.Table,
                TypeIsExplicit = true,
                Schema = schema,
            });

        private BaseSensorModel GetSensor(string path)
        {
            Assert.True(_valuesCache.TryGetSensorByPath(_fixture.Product, path, out var sensor), $"no sensor at {path}");
            return sensor;
        }

        private SensorEntity StoredEntity(Guid id) =>
            _databaseCoreManager.DatabaseCore.GetAllSensors().Single(e => e.Id == id.ToString());

        private async Task<BaseSensorModel> CreateIntSensorAsync(string path)
        {
            var value = SensorValuesFactory.BuildSensorValue(SensorType.Integer, path, DateTime.UtcNow);
            var result = await _valuesCache.AddSensorValueAsync(_fixture.Key, _fixture.Product, value);
            Assert.True(result.IsOk, result.Error);

            return GetSensor(path);
        }

        private async Task<int> CountHistoryRowsAsync(Guid sensorId)
        {
            var count = 0;

            await foreach (var _ in _databaseCoreManager.DatabaseCore.GetSensorValues(sensorId, DateTime.MinValue, DateTime.MaxValue))
                count++;

            return count;
        }

        private static PolicyUpdate TtlUpdate(TimeSpan interval) => new()
        {
            TTL = interval.Ticks,
            Initiator = InitiatorInfo.System,
            Destination = new PolicyDestinationUpdate(),
            Conditions = [],
        };

        private static PolicyUpdate DataPolicy() => new()
        {
            Id = Guid.NewGuid(),
            Template = "table",
            Destination = new PolicyDestinationUpdate(),
            Conditions =
            [
                new PolicyConditionUpdate(PolicyOperation.GreaterThan, PolicyProperty.Value, new TargetValue(TargetType.Const, "10")),
            ],
            Initiator = InitiatorInfo.System,
        };

        private TreeValuesCache BuildCacheOverTheSameDatabase(HSMServer.Core.DataLayer.IDatabaseCore database = null)
        {
            var snapshot = new Mock<ITreeStateSnapshot>();
            snapshot.Setup(a => a.Keys).Returns(new StateCollection<LastKeyState, LastKeyStateEntity>());

            database ??= _databaseCoreManager.DatabaseCore;

            return new TreeValuesCache(database, snapshot.Object, _journalService, _alertScheduleProvider,
                new HSMServer.Core.ChangeSets.ChangeSetJournal(database));
        }
    }
}
