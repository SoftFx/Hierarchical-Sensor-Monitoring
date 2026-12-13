using HSMSensorDataObjects.SensorValueRequests;
using HSMServer.Core.Cache.UpdateEntities;
using HSMServer.Core.Journal;
using HSMServer.Core.LogStore;
using HSMServer.Core.Model;
using HSMServer.Core.ProductLogs;
using HSMServer.Core.ProductLogs.Host;
using HSMServer.Core.TableOfChanges;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Core.Tests.MonitoringCoreTests;
using HSMServer.Core.Tests.MonitoringCoreTests.Fixture;
using HSMServer.Core.Tests.SensorApi;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Middleware;
using HSMServer.Model.ManagementApi.ProductLogs;
using HSMServer.Middleware.Telemetry;
using HSMServer.SensorApi;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.ProductLogs
{
    public sealed class HostLogConfigurationFixture : DatabaseFixture
    {
        protected override string DatabaseFolder => nameof(HostLogConfigurationServiceTests);
    }


    /// <summary>
    /// The host configuration of a product's agents as the server keeps and delivers it (#2038), over a real cache and a
    /// real configuration database: recomposed after a rule change and a login rotation, given only to a key with
    /// canSendLogs and only with the logins of the folder's tenant, refused while a row or login cannot be read, named by
    /// the directive the agents get, and the state the agents report.
    /// </summary>
    public sealed partial class HostLogConfigurationServiceTests : MonitoringCoreTestsBase<HostLogConfigurationFixture>, IDisposable
    {
        private const string AgentVersion = "0.13.0";

        private static readonly InitiatorInfo Admin = InitiatorInfo.AsUser("admin");

        private static readonly KeyPermissions LogKey = AccessKeyModel.FullPermissions | KeyPermissions.CanSendLogs;

        private readonly FailingDatabaseCore _database;
        private readonly Mock<IJournalService> _journal = new();
        private readonly ManualTimeProvider _time = new();
        private readonly MemorySecrets _secrets = HostConfigurationComposerTests.Secrets();
        private readonly LogStoreOptions _store = HostConfigurationComposerTests.Store();
        private readonly List<IDisposable> _disposables = [];


        public HostLogConfigurationServiceTests(HostLogConfigurationFixture fixture, DatabaseRegisterFixture registerFixture)
            : base(fixture, registerFixture, addTestProduct: false)
        {
            _database = new FailingDatabaseCore(_databaseCoreManager.DatabaseCore, _ => false);
        }

        public void Dispose()
        {
            foreach (var disposable in Enumerable.Reverse(_disposables))
                disposable.Dispose();
        }


        // === Recomposed after a change ===

        [Fact]
        public async Task ARuleChange_GivesEveryAgentOfTheTypeANewVersion_AndTheOthersKeepTheirs()
        {
            var (logs, hosts) = CreateServices();
            var gateway = CreateType(logs);
            var backend = CreateType(logs);
            var a = await AddProductAsync(logs, gateway);
            var b = await AddProductAsync(logs, gateway);
            var c = await AddProductAsync(logs, backend);
            var keyA = AddKey(a, LogKey);
            var keyB = AddKey(b, LogKey);

            var before = new[] { a, b, c }.Select(p => Composed(hosts, p)).ToList();
            Assert.Equal(before[0].Version, hosts.DirectiveFor(keyA, HostPlatform.Linux));

            var changed = HostConfigurationComposerTests.GatewayType("secret") with { Name = gateway };
            Assert.True(logs.SetTypeRules(gateway, RulesOf(changed), null, Admin).Success);

            var after = new[] { a, b, c }.Select(p => Composed(hosts, p)).ToList();

            Assert.NotEqual(before[0].Version, after[0].Version);
            Assert.NotEqual(before[1].Version, after[1].Version);
            Assert.Equal(before[2].Version, after[2].Version);

            // Only the shared pipeline changed: the source files are the same.
            Assert.NotEqual(PipelineOf(before[0]).Version, PipelineOf(after[0]).Version);
            Assert.Equal(before[0].Files.Where(f => f.Name != HostConfigurationComposer.PipelineFile).Select(f => f.Version),
                         after[0].Files.Where(f => f.Name != HostConfigurationComposer.PipelineFile).Select(f => f.Version));

            Assert.Equal(after[0].Version, hosts.DirectiveFor(keyA, HostPlatform.Linux));
            Assert.Equal(after[1].Version, hosts.DirectiveFor(keyB, HostPlatform.Linux));
        }

        [Fact]
        public async Task ASourceChange_GivesTheProductANewVersion_AtOnce()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var before = Composed(hosts, a);

            var source = new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/var/log/gateway", Include = ["*.log"], Module = "api", LogKind = "main" };
            var result = logs.SetProductSources(a.Id, [source], null, Admin);
            Assert.True(result.Success, result.Message);

            var after = Composed(hosts, a);

            Assert.NotEqual(before.Version, after.Version);
            Assert.Contains(after.Files, f => f.Name == "source-srv.json");
        }

        [Fact]
        public async Task ALoginRotation_ReachesTheAgents_WithinTheMaxAge_AndChangesNoFile()
        {
            var (logs, hosts) = CreateServices();
            var folder = Guid.NewGuid();
            Assert.True(logs.SetFolderTenant(folder, HostConfigurationComposerTests.Tenant, Admin).Success);
            var a = await AddProductAsync(logs, CreateType(logs), folder);
            var before = Composed(hosts, a);

            _secrets.Values["short-write-7"] = "rotated-short-password-0123";

            Assert.Equal(before.Version, Composed(hosts, a).Version);

            _time.Advance(HostLogConfigurationService.MaxAge);
            var after = Composed(hosts, a);

            Assert.NotEqual(before.Version, after.Version);
            Assert.Equal(before.Files.Select(f => f.Version), after.Files.Select(f => f.Version));
            Assert.Equal("rotated-short-password-0123", after.Secrets[HostConfigurationComposer.SecretPasswordKey("short")]);
        }

        [Fact]
        public async Task TheComposition_IsDeterministic()
        {
            var (logs, first) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var (_, second) = CreateServices();

            Assert.Equal(Composed(first, a).ToJson(), Composed(second, a).ToJson());
        }


        // === Who gets it ===

        [Fact]
        public async Task AKeyWithoutCanSendLogs_GetsNone_AndNoConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var plain = AddKey(a, AccessKeyModel.FullPermissions);
            var blocked = AddKey(a, LogKey, KeyState.Blocked);

            foreach (var key in new[] { plain, blocked })
            {
                Assert.Equal(HostLogConfigurationService.NoConfiguration, hosts.DirectiveFor(key, HostPlatform.Linux));

                var answer = hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux);

                Assert.Equal(HostConfigurationAnswerStatus.Forbidden, answer.Status);
                Assert.Null(answer.Configuration);
            }

            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        [Fact]
        public async Task AKeyWithCanSendLogs_GetsTheVersion_AndTheConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var answer = hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux);

            Assert.Equal(HostConfigurationAnswerStatus.Ok, answer.Status);
            Assert.Equal(hosts.DirectiveFor(key, HostPlatform.Linux), answer.Configuration.Version);
            Assert.Null(HostConfigurationSchema.Check(answer.Configuration));

            var delivery = Assert.Single(hosts.GetStates(a.Id).Deliveries);
            Assert.Equal((key.Id, answer.Configuration.Version, "10.0.0.1"), (delivery.KeyId, delivery.Version, delivery.From));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not-a-key")]
        [InlineData("6f0f8c34-3f5e-4bcb-9a52-6d1d00002038")]
        public void AnUnknownKey_IsUnauthorized(string header)
        {
            var (_, hosts) = CreateServices();

            var answer = hosts.Serve(header, null, HostPlatform.Linux);

            Assert.Equal(HostConfigurationAnswerStatus.Unauthorized, answer.Status);
            Assert.Null(answer.Configuration);
        }

        // === The check of a key for another product (#2118 part 6a) ===

        [Fact]
        public async Task AKeyCheck_NamesTheProduct_AndWhetherTheKeyMaySendLogs()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var logKey = AddKey(a, LogKey);
            var plainKey = AddKey(a, AccessKeyModel.FullPermissions);

            var withLogs = hosts.CheckKey(logKey.Id.ToString());
            var without = hosts.CheckKey(plainKey.Id.ToString());

            Assert.Equal((ProductKeyCheckStatus.Ok, a.DisplayName, true), (withLogs.Status, withLogs.Product, withLogs.CanSendLogs));
            Assert.Equal((ProductKeyCheckStatus.Ok, a.DisplayName, false), (without.Status, without.Product, without.CanSendLogs));
            // A check is not a delivery.
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        [Fact]
        public async Task AKeyCheck_OfABlockedOrExpiredKey_IsForbidden_AndNamesNoProduct()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var blocked = AddKey(a, LogKey, KeyState.Blocked);
            var expired = AddKey(a, LogKey, expiration: DateTime.UtcNow.AddDays(-1));

            foreach (var key in new[] { blocked, expired })
            {
                var check = hosts.CheckKey(key.Id.ToString());

                Assert.Equal(ProductKeyCheckStatus.Forbidden, check.Status);
                Assert.Null(check.Product);
                Assert.False(string.IsNullOrEmpty(check.Message));
                Assert.DoesNotContain(key.Id.ToString(), check.Message, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Through the server's own pipeline: the telemetry middleware (which registers every request with a Key header as
        // that key's use, and answers 406 to a key it cannot resolve) runs before the action. The check is exempt: the
        // action answers every key, and nothing records the check as the key's use.
        [Fact]
        public async Task AKeyCheck_ThroughThePipeline_IsAnsweredByTheAction_AndRecordsNoUse()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var valid = AddKey(a, LogKey);
            var blocked = AddKey(a, LogKey, KeyState.Blocked);
            var telemetry = new Mock<ISensorApiTelemetry>();

            using var host = await StartKeyCheckHostAsync(hosts, telemetry.Object);
            using var client = host.GetTestClient();

            async Task<(HttpStatusCode Status, string Body)> Check(string key)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agent/key");
                request.Headers.TryAddWithoutValidation("Key", key);
                using var response = await client.SendAsync(request);

                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }

            Assert.Equal(HttpStatusCode.Unauthorized, (await Check(Guid.NewGuid().ToString())).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Check("not-a-key")).Status);

            var refused = await Check(blocked.Id.ToString());
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
            Assert.DoesNotContain(a.DisplayName, refused.Body);

            var lastUse = (valid.LastUseTime, valid.LastIP);
            var answer = await Check(valid.Id.ToString());
            Assert.Equal(HttpStatusCode.OK, answer.Status);
            using (var json = System.Text.Json.JsonDocument.Parse(answer.Body))
            {
                Assert.Equal(a.DisplayName, json.RootElement.GetProperty("product").GetString());
                Assert.True(json.RootElement.GetProperty("canSendLogs").GetBoolean());
            }

            Assert.True(_valuesCache.TryGetKey(valid.Id, out var stored, out _));
            Assert.Equal(lastUse, (stored.LastUseTime, stored.LastIP));
            telemetry.Verify(t => t.AddRequest(It.IsAny<PublicApiRequestInfo>(), It.IsAny<long?>()), Times.Never);
            telemetry.Verify(t => t.AddResponse(It.IsAny<PublicApiRequestInfo>(), It.IsAny<long?>()), Times.Never);
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        // The pipeline pieces the check passes through in the app: routing, the telemetry middleware, authorization
        // (the controller requires it, the action allows anonymous), the agent controller.
        private async Task<IHost> StartKeyCheckHostAsync(HostLogConfigurationService hosts, ISensorApiTelemetry telemetry)
        {
            var config = new Mock<IServerConfig>();
            var host = Host.CreateDefaultBuilder()
                .UseEnvironment(Environments.Development)
                .ConfigureWebHost(web =>
                {
                    web.UseTestServer();
                    web.ConfigureServices(services =>
                    {
                        services.AddRouting();
                        services.AddControllers().AddApplicationPart(typeof(AgentController).Assembly);
                        services.AddAuthentication();
                        services.AddAuthorization();

                        services.AddSingleton<ITreeValuesCache>(_valuesCache);
                        services.AddSingleton(telemetry);
                        services.AddSingleton(hosts);
                        services.AddSingleton(new Mock<IUserManager>().Object);
                        services.AddSingleton(config.Object);
                    });
                    web.Configure(app =>
                    {
                        app.UseRouting();
                        app.UseAuthentication();
                        app.UseAuthorization();
                        app.UseMiddleware<TelemetryMiddleware>();
                        app.UseEndpoints(endpoints => endpoints.MapControllers());
                    });
                })
                .Build();

            _disposables.Add(host);
            await host.StartAsync();

            return host;
        }

        [Theory]
        [InlineData("")]
        [InlineData("not-a-key")]
        [InlineData("6f0f8c34-3f5e-4bcb-9a52-6d1d00002038")]
        public void AKeyCheck_OfAnUnknownKey_IsUnauthorized(string header)
        {
            var (_, hosts) = CreateServices();

            var check = hosts.CheckKey(header);

            Assert.Equal(ProductKeyCheckStatus.Unauthorized, check.Status);
            Assert.Null(check.Product);
        }

        [Fact]
        public async Task TheAccessKey_NeverAppearsInTheConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var json = hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Configuration.ToJson();

            foreach (var format in new[] { "D", "N", "B" })
                Assert.DoesNotContain(key.Id.ToString(format), json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task AnAgent_GetsOnlyTheLoginsOfItsFoldersTenant()
        {
            var (logs, hosts) = CreateServices();
            var folder = Guid.NewGuid();
            Assert.True(logs.SetFolderTenant(folder, HostConfigurationComposerTests.Tenant, Admin).Success);
            var type = CreateType(logs);
            var inFolder = await AddProductAsync(logs, type, folder);
            var outside = await AddProductAsync(logs, type);

            var seven = Composed(hosts, inFolder).Secrets.Values.ToList();
            var zero = Composed(hosts, outside).Secrets.Values.ToList();

            Assert.Contains(HostConfigurationComposerTests.ShortPassword, seven);
            Assert.Contains(HostConfigurationComposerTests.LongPassword, seven);
            Assert.DoesNotContain(seven, v => v.StartsWith("other-tenant", StringComparison.Ordinal));
            Assert.Contains("other-tenant-short", zero);
            Assert.DoesNotContain(HostConfigurationComposerTests.ShortPassword, zero);
        }

        [Fact]
        public async Task AProductWhoseLogsAreNotInUse_GetsNone()
        {
            var (_, hosts) = CreateServices();
            var a = await _valuesCache.AddProductAsync(Unique("product"), Guid.Empty);
            var key = AddKey(a, LogKey);

            Assert.Equal(HostCompositionOutcome.NothingToSend, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
            Assert.Equal(HostLogConfigurationService.NoConfiguration, hosts.DirectiveFor(key, HostPlatform.Linux));
            Assert.Equal(HostConfigurationAnswerStatus.NotFound, hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Status);
        }

        [Fact]
        public async Task WithTheStoreOff_ThereIsNoDirective_AndNothingToFetch()
        {
            var (logs, hosts) = CreateServices(LogStoreOptions.Off);
            var a = await AddProductAsync(logs, null);
            var key = AddKey(a, LogKey);

            Assert.Null(hosts.DirectiveFor(key, HostPlatform.Linux));
            Assert.Equal(HostConfigurationAnswerStatus.NotFound, hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Status);
            Assert.DoesNotContain(Directives(hosts, a, key), d => d.StartsWith(HostLogConfigurationService.Directive, StringComparison.Ordinal));
        }


        // === The cache ===

        // The secrets are read while composing, after the log model's lock: a source change made then is not in the
        // composition, which is not cached, so the next request has the change.
        [Fact]
        public async Task AChangeWhileComposing_IsNotLostToTheCache()
        {
            ProductLogsService logs = null;
            ProductModel a = null;
            var secrets = new CallbackSecrets(_secrets);
            (logs, var hosts) = CreateServices(secrets: secrets);
            a = await AddProductAsync(logs, CreateType(logs));

            secrets.OnRead = () =>
            {
                secrets.OnRead = null;
                var source = new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/var/log/gateway", Include = ["*.log"], Module = "api", LogKind = "main" };
                Assert.True(logs.SetProductSources(a.Id, [source], null, Admin).Success);
            };

            Assert.DoesNotContain(Composed(hosts, a).Files, f => f.Name == "source-srv.json");
            Assert.Contains(Composed(hosts, a).Files, f => f.Name == "source-srv.json");
        }

        // A composition that throws is a refusal, cached like any answer: the directive and the data answer carrying it never fail.
        [Fact]
        public async Task ACompositionThatThrows_IsARefusal_CachedForTheMaxAge()
        {
            var secrets = new CallbackSecrets(_secrets);
            var (logs, hosts) = CreateServices(secrets: secrets);
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            secrets.OnRead = () => throw new InvalidOperationException("broken");

            var composition = hosts.Get(a.Id, HostPlatform.Linux);
            var reads = secrets.Reads;

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.Equal(HostLogConfigurationService.CompositionFailed, composition.Reason);
            Assert.Null(hosts.DirectiveFor(key, HostPlatform.Linux));
            Assert.Equal(HostConfigurationAnswerStatus.Unavailable, hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Status);
            Assert.DoesNotContain(Directives(hosts, a, key), d => d.StartsWith(HostLogConfigurationService.Directive, StringComparison.Ordinal));
            Assert.Equal(reads, secrets.Reads);

            secrets.OnRead = null;
            _time.Advance(HostLogConfigurationService.MaxAge);

            Assert.Equal(HostCompositionOutcome.Composed, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
        }

        [Fact]
        public async Task ADeletedKey_LeavesNoDelivery()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            Assert.Equal(HostConfigurationAnswerStatus.Ok, hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Status);
            Assert.Single(hosts.GetStates(a.Id).Deliveries);

            Assert.NotNull(_valuesCache.RemoveAccessKey(key.Id));

            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        // The version is keyed by the server: the same key gives the same version (after a restart too, the key being kept
        // in the secret folder), another key another one.
        [Fact]
        public async Task TheVersion_DependsOnTheServersKey_KeptInTheSecretFolder()
        {
            var (logs, first) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var (_, other) = CreateServices(versionKey: [.. Enumerable.Repeat((byte)9, 32)]);

            Assert.NotEqual(Composed(first, a).Version, Composed(other, a).Version);

            var folder = Path.Combine(Path.GetTempPath(), "hsm-version-key-" + Guid.NewGuid().ToString("N"));

            try
            {
                var key = HostLogConfigurationService.ReadOrCreateVersionKey(new LogStoreSecretFolder(folder));

                Assert.NotNull(key);
                Assert.True(key.Length >= 16);
                Assert.True(File.Exists(Path.Combine(folder, HostLogConfigurationService.VersionKeySecret)));
                Assert.Equal(key, HostLogConfigurationService.ReadOrCreateVersionKey(new LogStoreSecretFolder(folder)));
                Assert.Empty(HSMServer.LogStore.LogStoreStartup.FindStaleWriteLogins(folder, _store));
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }


        // === Refused while something cannot be read ===

        [Fact]
        public async Task AnUnreadableFolderTenant_RefusesTheConfiguration_AndSendsNoDirective()
        {
            var (logs, _) = CreateServices();
            var folder = Guid.NewGuid();
            Assert.True(logs.SetFolderTenant(folder, HostConfigurationComposerTests.Tenant, Admin).Success);
            var a = await AddProductAsync(logs, CreateType(logs), folder);
            var key = AddKey(a, LogKey);

            var tenantRow = "FolderLogTenant_" + folder;
            _database.UnreadableProductLogsKeys.Add(tenantRow);
            var (_, hosts) = CreateServices();

            var composition = hosts.Get(a.Id, HostPlatform.Linux);
            var answer = hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux);

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.Contains(tenantRow, composition.Reason);
            Assert.Null(hosts.DirectiveFor(key, HostPlatform.Linux));
            Assert.Equal(HostConfigurationAnswerStatus.Unavailable, answer.Status);
            Assert.Null(answer.Configuration);
            Assert.DoesNotContain(Directives(hosts, a, key), d => d.StartsWith(HostLogConfigurationService.Directive, StringComparison.Ordinal));
        }

        [Fact]
        public async Task AnUnreadableWriteLogin_RefusesTheConfiguration_AndSendsNoDirective()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);
            var before = hosts.DirectiveFor(key, HostPlatform.Linux);
            Assert.NotNull(before);

            _secrets.Values.Remove("long-write-0");
            _time.Advance(HostLogConfigurationService.MaxAge);

            var composition = hosts.Get(a.Id, HostPlatform.Linux);

            Assert.Equal(HostCompositionOutcome.Refused, composition.Outcome);
            Assert.Contains("long-write-0", composition.Reason);
            Assert.Null(hosts.DirectiveFor(key, HostPlatform.Linux));
            Assert.Equal(HostConfigurationAnswerStatus.Unavailable, hosts.Serve(key.Id.ToString(), null, HostPlatform.Linux).Status);
        }

        // A refusal is logged when it starts and when its reason changes, not on every refill of the cache, and the line
        // names the product and the reason, never a password.
        [Fact]
        public async Task ARefusal_IsLoggedOnce_AndAgainWhenItsReasonChanges()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var id = a.Id.ToString();

            using var warns = new WarnCapture(line => line.Contains(id), NLog.LogLevel.Warn, typeof(HostLogConfigurationService).FullName);

            Assert.Equal(HostCompositionOutcome.Composed, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
            Assert.Empty(warns.Lines);

            _secrets.Values.Remove("long-write-0");

            for (var i = 0; i < 3; i++)
            {
                _time.Advance(HostLogConfigurationService.MaxAge);
                Assert.Equal(HostCompositionOutcome.Refused, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
            }

            var first = Assert.Single(warns.Lines);
            Assert.Contains(a.DisplayName, first);
            Assert.Contains("long-write-0", first);

            // The product's folder has no tenant of its own: its logins are tenant 0's ("other-tenant-...").
            _secrets.Values["long-write-0"] = "other-tenant-long";
            _secrets.Values.Remove("short-write-0");

            for (var i = 0; i < 3; i++)
            {
                _time.Advance(HostLogConfigurationService.MaxAge);
                Assert.Equal(HostCompositionOutcome.Refused, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
            }

            Assert.Equal(2, warns.Lines.Count);
            Assert.Contains("short-write-0", warns.Lines[1]);

            Assert.All(warns.Lines, line => Assert.DoesNotContain("other-tenant", line));
        }

        [Fact]
        public async Task AnUnreadableTypeRow_RefusesTheConfiguration()
        {
            var (logs, _) = CreateServices();
            var type = CreateType(logs);
            var a = await AddProductAsync(logs, type);
            _database.UnreadableProductLogsKeys.Add("LogProductType_" + type);
            var (_, hosts) = CreateServices();

            Assert.Equal(HostCompositionOutcome.Refused, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
        }

        [Fact]
        public async Task UnreadableGlobalMasking_RefusesTheConfiguration()
        {
            var (logs, _) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            _database.ShouldFailProductLogsOp = op => op == nameof(FailingDatabaseCore.GetLogSettings);
            var (_, hosts) = CreateServices();

            Assert.Equal(HostCompositionOutcome.Refused, hosts.Get(a.Id, HostPlatform.Linux).Outcome);
        }


        // === The directive ===

        [Fact]
        public async Task TheDirective_IsTheLastOne_AndNamesTheVersionOrNone()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var logKey = AddKey(a, LogKey);
            var plainKey = AddKey(a, AccessKeyModel.FullPermissions);

            Assert.Equal($"log-configuration:{Composed(hosts, a).Version}", Directives(hosts, a, logKey).Last());
            Assert.Equal("log-configuration:none", Directives(hosts, a, plainKey).Last());

            // Without a key (a caller the server does not know) and without an agent version, none.
            Assert.DoesNotContain(Directives(hosts, a, null), d => d.StartsWith(HostLogConfigurationService.Directive, StringComparison.Ordinal));
            Assert.Empty(new AgentDirectives(hosts).For(null, a, logKey));
        }


        // === One configuration per platform (#2040, part W2) ===

        // The directive an agent gets names the configuration of the platform it states in X-Agent-Platform; a missing or
        // empty header is linux (every agent that predates it), and a platform the server does not know gets no log directive.
        [Theory]
        [InlineData(null, HostPlatform.Linux)]
        [InlineData("", HostPlatform.Linux)]
        [InlineData("linux", HostPlatform.Linux)]
        [InlineData("windows", HostPlatform.Windows)]
        [InlineData("Windows", HostPlatform.Windows)]
        [InlineData(" WINDOWS ", HostPlatform.Windows)]
        public async Task TheDirective_NamesTheConfigurationOfThePlatformTheAgentStates(string header, HostPlatform platform)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var directive = Directives(hosts, a, key, header).Last();

            // The version of the body this agent would be served (#2102: with knownSources from Windows 0.9.3, Linux 0.18.3).
            Assert.Equal($"log-configuration:{hosts.Get(a.Id, platform).Configuration.VersionFor(HostConfiguration.TakesKnownSources(platform, AgentVersion))}", directive);
        }

        [Fact]
        public async Task AWindowsAgent_GetsTheWindowsConfiguration_NotTheLinuxOne()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var linux = Composed(hosts, a, HostPlatform.Linux);
            var windows = Composed(hosts, a, HostPlatform.Windows);

            Assert.NotEqual(linux.Version, windows.Version);
            Assert.Equal($"log-configuration:{windows.VersionFor(HostConfiguration.TakesKnownSources(HostPlatform.Windows, AgentVersion))}", Directives(hosts, a, key, "windows").Last());

            var answer = hosts.Serve(key.Id.ToString(), "10.0.0.9", HostPlatform.Windows);

            Assert.Equal(HostConfigurationAnswerStatus.Ok, answer.Status);
            Assert.Equal(windows.ToJson(), answer.Configuration.ToJson());
            Assert.Null(HostConfigurationSchema.Check(answer.Configuration, HostPlatform.Windows));

            // The conventional root as a Windows agent resolves it, and no Linux-only source.
            var root = answer.Configuration.Files.Single(f => f.Name == "source-root.json").Spec["sources"]!["src-root"]!;
            Assert.Equal(HostConfigurationComposer.ConventionRootReference, (string)root["root"]);
            Assert.DoesNotContain(answer.Configuration.Files, f => f.Name == "source-containers.json");
        }

        [Fact]
        public async Task AnUnknownPlatform_GetsNoLogDirective_AndTheOthersStay()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var directives = Directives(hosts, a, key, "macos");

            Assert.DoesNotContain(directives, d => d.StartsWith(HostLogConfigurationService.Directive, StringComparison.Ordinal));
            Assert.Contains("sensor-enable:computer", directives);
        }

        [Fact]
        public async Task OneKey_FetchingForBothPlatforms_HasADeliveryPerPlatform()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var linux = hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux);
            var windows = hosts.Serve(key.Id.ToString(), "10.0.0.2", HostPlatform.Windows);

            var deliveries = hosts.GetStates(a.Id).Deliveries;

            Assert.Equal(2, deliveries.Count);
            Assert.Equal((HostPlatform.Linux, linux.Configuration.Version, "10.0.0.1"), (deliveries[0].Platform, deliveries[0].Version, deliveries[0].From));
            Assert.Equal((HostPlatform.Windows, windows.Configuration.Version, "10.0.0.2"), (deliveries[1].Platform, deliveries[1].Version, deliveries[1].From));

            // A deleted key's deliveries go on every platform.
            Assert.NotNull(_valuesCache.RemoveAccessKey(key.Id));
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        [Fact]
        public async Task ASourceChange_RecomposesEveryPlatform()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var linux = Composed(hosts, a, HostPlatform.Linux);
            var windows = Composed(hosts, a, HostPlatform.Windows);

            var source = new LogSource { Id = "events", Kind = LogSourceKind.WindowsEventLog, Channels = ["Application"], Module = "windows", LogKind = "application" };
            Assert.True(logs.SetProductSources(a.Id, [source], null, Admin).Success);

            // A Windows source: a new Windows version at once, and the Linux files stay the same; a Linux host only learns
            // of it as a known source (#2102), one it never reads.
            Assert.NotEqual(windows.Version, Composed(hosts, a, HostPlatform.Windows).Version);
            Assert.Contains(Composed(hosts, a, HostPlatform.Windows).Files, f => f.Name == "source-events.json");
            var after = Composed(hosts, a, HostPlatform.Linux);
            Assert.Equal(linux.Files.Select(f => (f.Name, f.Version)), after.Files.Select(f => (f.Name, f.Version)));
            Assert.Equal(["src-events"], after.KnownSources.Except(linux.KnownSources));
        }

        [Fact]
        public async Task TheReportedState_NamesThePlatformWhoseVersionTheHostApplied()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            await AddValueAsync(key, a, "lin-1/.module/Product logs/Configuration", $"{Composed(hosts, a, HostPlatform.Linux).Version} applied");
            await AddValueAsync(key, a, "win-1/.module/Product logs/Configuration", $"{Composed(hosts, a, HostPlatform.Windows).Version} applied");
            await AddValueAsync(key, a, "old-1/.module/Product logs/Configuration", "0123456789abcdef applied");

            var hostsByName = hosts.GetStates(a.Id).Hosts.ToDictionary(h => h.Host);

            Assert.Equal(HostPlatform.Linux, hostsByName["lin-1/.module"].Platform);
            Assert.Equal(HostPlatform.Windows, hostsByName["win-1/.module"].Platform);
            Assert.Null(hostsByName["old-1/.module"].Platform);
        }


        // === GET /api/agent/log-configuration?platform= ===

        [Theory]
        [InlineData(null, HostPlatform.Linux)]
        [InlineData("linux", HostPlatform.Linux)]
        [InlineData("windows", HostPlatform.Windows)]
        public async Task TheEndpoint_AnswersTheConfigurationOfThePlatformAsked(string platform, HostPlatform expected)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var result = AgentController(key).GetLogConfiguration(hosts, platform);

            var content = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(result);
            Assert.Equal(Composed(hosts, a, expected).ToJson(knownSources: false), content.Content);
            Assert.Equal(expected, Assert.Single(hosts.GetStates(a.Id).Deliveries).Platform);
        }

        // knownSources (#2102) goes only to an agent that parses it: an older one refuses a field it does not know.
        [Theory]
        [InlineData("linux", "0.18.3", true)]
        [InlineData("linux", "0.18.2", false)]
        [InlineData("windows", "0.9.3", true)]
        [InlineData("windows", "0.9.2", false)]
        [InlineData("linux", null, false)]
        public async Task TheEndpoint_NamesTheKnownSources_OnlyToAnAgentThatTakesThem(string platform, string agentVersion, bool expected)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var result = AgentController(key, agentVersion).GetLogConfiguration(hosts, platform);

            var content = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(result);
            var json = System.Text.Json.Nodes.JsonNode.Parse(content.Content)!.AsObject();
            Assert.Equal(expected, json.ContainsKey("knownSources"));

            // The body is the version the directive names to that agent.
            Assert.Equal(hosts.DirectiveFor(key, HostPlatforms.TryParse(platform, out var parsed) ? parsed : HostPlatform.Linux, agentVersion), (string)json["version"]);
        }

        // #2102, the upgrade path: the version a directive names depends on the body the agent would be served. An agent
        // that fetched a configuration without knownSources and is then upgraded is named another version, fetches it again
        // and gets the field; downgraded, it is named the older version again and gets a body it parses.
        [Theory]
        [InlineData(HostPlatform.Linux, "0.18.2", "0.18.3")]
        [InlineData(HostPlatform.Windows, "0.9.2", "0.9.3")]
        public async Task AnUpgradedAgent_IsNamedTheVersionWithKnownSources_AndADowngradedOneTheOneWithout(HostPlatform platform, string older, string newer)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            string VersionIn(HostConfigurationAnswer answer) =>
                (string)System.Text.Json.Nodes.JsonNode.Parse(answer.Configuration.ToJson(answer.KnownSources))!["version"];

            var before = hosts.DirectiveFor(key, platform, older);
            var first = hosts.Serve(key.Id.ToString(), null, platform, older);
            Assert.False(first.KnownSources);
            Assert.Equal(before, VersionIn(first));

            var after = hosts.DirectiveFor(key, platform, newer);
            Assert.NotEqual(before, after);

            var second = hosts.Serve(key.Id.ToString(), null, platform, newer);
            Assert.True(second.KnownSources);
            Assert.Equal(after, VersionIn(second));
            Assert.Equal(after, Assert.Single(hosts.GetStates(a.Id).Deliveries).Version);

            Assert.Equal(before, hosts.DirectiveFor(key, platform, older));
            Assert.Equal(before, hosts.DirectiveFor(key, platform));
        }

        // A host is on the platform and current with either version of the configuration it applied.
        [Fact]
        public async Task AHostThatAppliedTheVersionWithKnownSources_IsOnItsPlatform()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);
            var linux = Composed(hosts, a, HostPlatform.Linux);
            var windows = Composed(hosts, a, HostPlatform.Windows);

            await AddValueAsync(key, a, "lin-new/.module/Product logs/Configuration", $"{linux.VersionFor(knownSources: true)} applied");
            await AddValueAsync(key, a, "lin-old/.module/Product logs/Configuration", $"{linux.Version} applied");
            await AddValueAsync(key, a, "win-new/.module/Product logs/Configuration", $"{windows.VersionFor(knownSources: true)} applied");

            var states = hosts.GetStates(a.Id);
            var hostsByName = states.Hosts.ToDictionary(h => h.Host);

            Assert.Equal(HostPlatform.Linux, hostsByName["lin-new/.module"].Platform);
            Assert.Equal(HostPlatform.Linux, hostsByName["lin-old/.module"].Platform);
            Assert.Equal(HostPlatform.Windows, hostsByName["win-new/.module"].Platform);
            Assert.All(states.Hosts, h => Assert.True(states.IsCurrent(h), h.Host));
        }

        [Theory]
        [InlineData("macos")]
        [InlineData("win")]
        public async Task TheEndpoint_RefusesAPlatformItDoesNotKnow(string platform)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var result = AgentController(key).GetLogConfiguration(hosts, platform);

            Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(result).StatusCode);
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }


        // === ?as=additional: another product's agent runs the configuration beside its own (#2118 part 6b) ===

        [Fact]
        public async Task TheAdditionalAnswer_IsCachedApartFromTheOwnOne_AndItsDeliveryIsRecordedAsAdditional()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            ListRoot(logs, a);
            var key = AddKey(a, LogKey);
            var tag = HostNaming.TagOf(a.Id);

            var own = Composed(hosts, a);
            var additional = Composed(hosts, a, variant: HostConfigurationVariant.Additional);

            Assert.All(own.Files, f => Assert.False(f.Name.StartsWith(tag, StringComparison.Ordinal), f.Name));
            Assert.All(additional.Files, f => Assert.StartsWith($"{tag}-", f.Name));
            Assert.NotEqual(own.Version, additional.Version);

            // Each answer from its own slot of the cache, in either order.
            Assert.Same(own, Composed(hosts, a));
            Assert.Same(additional, Composed(hosts, a, variant: HostConfigurationVariant.Additional));

            // The directive names the own answer's version only.
            Assert.Equal(own.Version, hosts.DirectiveFor(key, HostPlatform.Linux));

            var served = hosts.Serve(key.Id.ToString(), "10.0.0.7", HostPlatform.Linux, null, HostConfigurationVariant.Additional);
            Assert.Equal(HostConfigurationAnswerStatus.Ok, served.Status);
            Assert.Same(additional, served.Configuration);
            Assert.Same(own, hosts.Serve(key.Id.ToString(), "10.0.0.1", HostPlatform.Linux).Configuration);

            // One delivery per answer: the key fetched its own product's configuration on one host and ran it as an
            // additional product on another.
            var deliveries = hosts.GetStates(a.Id).Deliveries;
            Assert.Equal(new[] { (HostConfigurationVariant.Own, own.Version, "10.0.0.1"), (HostConfigurationVariant.Additional, additional.Version, "10.0.0.7") },
                deliveries.Select(d => (d.Variant, d.Version, d.From)));
            Assert.Equal(new[] { "own", "additional" }, ProductLogsDtoMapper.ToDto(hosts.GetStates(a.Id)).Deliveries.Select(d => d.As));

            // A source change composes both again.
            var source = new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/var/log/gateway", Include = ["*.log"], Module = "api", LogKind = "main" };
            Assert.True(logs.SetProductSources(a.Id, [source], null, Admin).Success);

            Assert.Contains(Composed(hosts, a).Files, f => f.Name == "source-srv.json");
            Assert.Contains(Composed(hosts, a, variant: HostConfigurationVariant.Additional).Files, f => f.Name == $"{tag}-source-srv.json");

            // A deleted key's deliveries go for both answers.
            Assert.NotNull(_valuesCache.RemoveAccessKey(key.Id));
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }

        [Theory]
        [InlineData(null, HostConfigurationVariant.Own)]
        [InlineData("own", HostConfigurationVariant.Own)]
        [InlineData("additional", HostConfigurationVariant.Additional)]
        public async Task TheEndpoint_AnswersTheAnswerAskedFor(string variant, HostConfigurationVariant expected)
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            ListRoot(logs, a);
            var key = AddKey(a, LogKey);

            var result = AgentController(key, "0.18.13").GetLogConfiguration(hosts, "linux", variant);

            var content = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(result);
            Assert.Equal(Composed(hosts, a, variant: expected).ToJson(knownSources: true), content.Content);
            Assert.Equal(expected, Assert.Single(hosts.GetStates(a.Id).Deliveries).Variant);
        }

        [Fact]
        public async Task TheEndpoint_RefusesAnAnswerItDoesNotKnow()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);

            var result = AgentController(key).GetLogConfiguration(hosts, "linux", "extra");

            Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(result).StatusCode);
            Assert.Empty(hosts.GetStates(a.Id).Deliveries);
        }


        // === What the agents report ===

        [Fact]
        public async Task TheReportedState_IsReadFromTheAgentsSensors()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);
            var version = Composed(hosts, a).Version;

            await AddValueAsync(key, a, "web-1/.module/Product logs/Configuration", $"{version} applied");
            await AddValueAsync(key, a, "web-1/.module/Product logs/Sources/src-root", "ok", "all files read");
            await AddValueAsync(key, a, "web-2/.module/Product logs/Configuration", $"{version} not fully applied: source-root.json refused");
            await AddValueAsync(key, a, "web-2/.module/Product logs/Sources/src-containers", "not applied");

            var states = hosts.GetStates(a.Id);

            Assert.Equal(new[] { "web-1/.module", "web-2/.module" }, states.Hosts.Select(h => h.Host));

            var web1 = states.Hosts[0];
            Assert.Equal((version, true, (string)null), (web1.Version, web1.Applied, web1.Problem));
            var source = Assert.Single(web1.Sources);
            Assert.Equal(("src-root", LogSource.ConventionRootId, "ok", "all files read"), (source.ComponentId, source.SourceId, source.State, source.Detail));

            var web2 = states.Hosts[1];
            Assert.Equal((version, false, "source-root.json refused"), (web2.Version, web2.Applied, web2.Problem));
            Assert.Equal("not applied", Assert.Single(web2.Sources).State);
        }

        // #2118, found on a field host: a host listed 19 sources, all ok, while it read 11. A source sensor stays in the tree
        // after its source is gone, and an agent may still name a source it no longer runs (one whose read positions are left
        // on the host): only what the host's last report says it reads, among the configuration's sources, is shown.
        [Fact]
        public async Task AHostsSources_AreThoseOfItsLastReport_AndOfTheConfiguration()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);
            var version = Composed(hosts, a).Version;
            var components = hosts.GetStates(a.Id).Compositions[HostPlatform.Linux].Sources.Select(s => s.ComponentId).Where(c => c is not null).Distinct().ToList();
            Assert.True(components.Count >= 2, string.Join(", ", components));

            // An earlier report named two sources of the configuration.
            var earlier = DateTime.UtcNow - TimeSpan.FromHours(1);
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Configuration", $"{version} applied", time: earlier);
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Sources/{components[0]}", "ok", time: earlier);
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Sources/{components[1]}", "ok", time: earlier);

            // The last report names one of them, and a source the configuration no longer has.
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Configuration", $"{version} applied");
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Sources/{components[0]}", "ok");
            await AddValueAsync(key, a, "web-1/.module/Product logs/Sources/src-0123456789abcdef0123456789abcdef", "ok");

            var states = hosts.GetStates(a.Id);
            var host = Assert.Single(states.Hosts);
            Assert.Equal([components[0]], host.Sources.Select(s => s.ComponentId));

            // The product's hosts answer (the host details on the page, REST and MCP) carries the same list.
            Assert.Equal([components[0]], Assert.Single(ProductLogsDtoMapper.ToDto(states).Hosts).Sources.Select(s => s.ComponentId));
        }

        // #2118, review: a host still on an older configuration (its new one refused, or not fetched yet) reads what that one
        // says; its fresh sources are shown even when the current configuration no longer has them.
        [Fact]
        public async Task AHostOnAnOlderConfiguration_KeepsTheFreshSourcesItReports()
        {
            var (logs, hosts) = CreateServices();
            var a = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(a, LogKey);
            var component = hosts.GetStates(a.Id).Compositions[HostPlatform.Linux].Sources.Select(s => s.ComponentId).First(c => c is not null);
            const string gone = "src-0123456789abcdef0123456789abcdef";

            await AddValueAsync(key, a, "web-1/.module/Product logs/Configuration", "fedcba9876543210 not fully applied: pipeline.json refused");
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Sources/{component}", "ok");
            await AddValueAsync(key, a, $"web-1/.module/Product logs/Sources/{gone}", "ok");

            var host = Assert.Single(hosts.GetStates(a.Id).Hosts);
            Assert.Equal(new[] { component, gone }.OrderBy(c => c, StringComparer.Ordinal), host.Sources.Select(s => s.ComponentId));
        }

        // #2118, found on a field host: the Hosts tab and the Products tab showed a host by its agent's path (.probe) where
        // "Logs of a product" showed its name. Every view names it by its name, by the path only when the name is not known.
        [Fact]
        public async Task AHost_IsShownByItsName_EverywhereItIsShown_AndByItsPathWithoutOne()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "event", Mask = "*.log" }] }], [], null, Admin).Success);
            var billing = await AddProductAsync(logs, type);
            var key = AddKey(billing, LogKey);
            Assert.True(logs.SetModuleFolders(billing.Id, ApiFolder, Admin).Success);
            var states = hosts.GetStates(billing.Id);
            var component = states.Compositions[HostPlatform.Linux].Sources.Single(s => s.ModuleFolder).ComponentId;
            var version = Composed(hosts, billing).Version;

            await AddValueAsync(key, billing, $".probe/{Configuration}", $"{version} applied");
            await AddValueAsync(key, billing, $".probe/Product logs/Sources/{component}", "ok");
            await AddValueAsync(key, billing, $"db-1/.module/{Configuration}", $"{version} applied");
            await AddValueAsync(key, billing, $"db-1/.module/Product logs/Sources/{component}", "ok");

            // Without a name the path is all the server knows.
            states = hosts.GetStates(billing.Id);
            Assert.Equal([".probe", "db-1"], ProductLogsDtoMapper.ToDto(states).Hosts.Select(h => h.Name));

            await AddValueAsync(key, billing, $".probe/{HostName}", "garage-server");
            states = hosts.GetStates(billing.Id);

            Assert.Equal([".probe", "db-1/.module"], ProductLogsDtoMapper.ToDto(states).Hosts.Select(h => h.Host));
            Assert.Equal(["garage-server", "db-1"], ProductLogsDtoMapper.ToDto(states).Hosts.Select(h => h.Name));

            var row = ModuleLogStates.Of(logs.GetProduct(billing.Id).Value.Model, logs.GetProductType(type).Value, states, hosts.GetProductHosts(states, ApiFolder)).Single();
            Assert.Equal(["garage-server", "db-1"], row.Kinds.Single().Hosts.Select(h => h.Host));
        }

        [Theory]
        [InlineData("0123456789abcdef applied", "0123456789abcdef", true, null)]
        [InlineData("0123456789abcdef not fully applied: pipeline.json refused", "0123456789abcdef", false, "pipeline.json refused")]
        [InlineData("0123456789abcdef", "0123456789abcdef", false, "")]
        [InlineData("", null, false, null)]
        public void AReport_IsParsed(string text, string version, bool applied, string problem)
        {
            Assert.Equal((version, applied, problem), HostLogConfigurationService.ParseReport(text));
        }


        // === The hosts that ship a product's logs, in plain words (#2118 part 6d) ===

        private const string OtherProducts = "Product logs/Other products";
        private const string Configuration = "Product logs/Configuration";
        private const string HostName = "Product logs/Host";

        private static readonly LogModuleFolder[] ApiFolder = [new() { Module = "Api", Folder = "/var/log/billing/api" }];

        private static IReadOnlyList<(string Host, ProductLogHostState State, string Text)> Rows(HostLogConfigurationService hosts, ProductModel product) =>
            [.. hosts.GetProductHosts(hosts.GetStates(product.Id), ApiFolder).Select(h => (h.Host, h.State, h.Text))];

        [Fact]
        public async Task TheProductsHosts_AreItsOwnAgentsAndThoseOfOtherProducts_OneRowPerHost()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            var idle = await AddProductAsync(logs, type);
            ListRoot(logs, billing);
            var (own, other) = (AddKey(billing, LogKey), AddKey(infra, LogKey));
            var current = Composed(hosts, billing).Version;
            var additional = Composed(hosts, billing, HostPlatform.Linux, HostConfigurationVariant.Additional).Version;
            var windows = Composed(hosts, billing, HostPlatform.Windows, HostConfigurationVariant.Additional).Version;
            string Serves(string state) => $"serves also: {billing.DisplayName}; {billing.DisplayName}: {state}";

            Assert.Empty(Rows(hosts, billing));

            // Its own agents: one in effect, one with a refused folder, one that names no computer.
            await AddValueAsync(own, billing, $"app-1/.probe/{Configuration}", $"{current} applied");
            await AddValueAsync(own, billing, $"app-2/.probe/{Configuration}", $"{current} not fully applied: source-x.json 00000000000000aa refused: source 'src-x': '/var/log/billing/api' is not under readRoots of /etc/p.json; {current} is partly in effect");
            await AddValueAsync(own, billing, $".probe/{Configuration}", $"{current} applied");
            // Agents of another product.
            await AddValueAsync(other, infra, $"shared-1/.probe/{OtherProducts}", Serves($"applied {additional}"));
            await AddValueAsync(other, infra, $"WIN-1/HSM Agent/{OtherProducts}", Serves($"{windows} handed over to the helper"));
            await AddValueAsync(other, infra, $"shared-2/.probe/{OtherProducts}", Serves("applied 00000000000000a1"));
            // Both on one host: the worse state is shown, whatever the case of the name.
            await AddValueAsync(other, infra, $"APP-1/.probe/{OtherProducts}", Serves("the server refuses the key (401); not shipped"));

            Assert.Equal(
            [
                ("APP-1", ProductLogHostState.Refused, "The server does not know this product's key on the host. Nothing is shipped."),
                ("app-2", ProductLogHostState.Refused, "The folder /var/log/billing/api is not allowed on this host. The host keeps what worked before."),
                ("shared-1", ProductLogHostState.Applied, "The host runs the current configuration."),
                ("shared-2", ProductLogHostState.Waiting, "The host still runs the previous configuration."),
                ("WIN-1", ProductLogHostState.Waiting, "The agent has the configuration and has not reported the result yet."),
                (null, ProductLogHostState.Applied, "The host runs the current configuration."),
            ], Rows(hosts, billing));

            var rows = hosts.GetProductHosts(hosts.GetStates(billing.Id), ApiFolder);
            Assert.Equal([HostPlatform.Linux, HostPlatform.Windows], new[] { "shared-1", "WIN-1" }.Select(n => rows.Single(r => r.Host == n).Platform.Value));
            Assert.Equal(["/var/log/billing/api"], rows.Single(r => r.Host == "app-2").RefusedFolders);

            // A product none of them ships has no host, and the agents' own product has no row of its shared text.
            Assert.Empty(Rows(hosts, idle));
            Assert.Empty(Rows(hosts, infra));
        }

        // The conventional root is not read for a product through another product's agent unless listed (#2118): the rows of
        // such agents say so, with and without another source; the product's own agents read it and say nothing.
        [Fact]
        public async Task ASharedHost_SaysThatTheConventionalFolderIsNotReadForTheProduct()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            var (own, other) = (AddKey(billing, LogKey), AddKey(infra, LogKey));
            string Serves(string state) => $"serves also: {billing.DisplayName}; {billing.DisplayName}: {state}";

            await AddValueAsync(other, infra, $"shared-1/.probe/{OtherProducts}", Serves("nothing to send"));
            Assert.Equal([("shared-1", ProductLogHostState.Waiting,
                $"There is nothing to send: No log source of the product can be read by a Linux agent. {HostConfigurationComposer.ConventionalRootIsShared}")], Rows(hosts, billing));
            Assert.Equal(HostConfigurationAnswerStatus.NotFound,
                hosts.Serve(own.Id.ToString(), "10.0.0.7", HostPlatform.Linux, "0.18.13", HostConfigurationVariant.Additional).Status);

            var source = new LogSource { Id = "srv", Kind = LogSourceKind.Folder, Path = "/var/log/billing", Include = ["*.log"], Module = "api", LogKind = "main" };
            Assert.True(logs.SetProductSources(billing.Id, [source], null, Admin).Success);

            var additional = Composed(hosts, billing, variant: HostConfigurationVariant.Additional);
            Assert.Contains($"{HostNaming.TagOf(billing.Id)}-src-root", additional.KnownSources);

            await AddValueAsync(own, billing, $"app-1/.probe/{Configuration}", $"{Composed(hosts, billing).Version} applied");
            await AddValueAsync(other, infra, $"shared-1/.probe/{OtherProducts}", Serves($"applied {additional.Version}"));
            Assert.Equal(
            [
                ("app-1", ProductLogHostState.Applied, "The host runs the current configuration."),
                ("shared-1", ProductLogHostState.Applied, $"The host runs the current configuration. {HostConfigurationComposer.ConventionalRootIsShared}"),
            ], Rows(hosts, billing));
        }

        // A Linux agent has no computer name in its path by default and says its host's name in its report folder.
        [Theory]
        [InlineData(".probe", "app-1.example.com", "app-1.example.com")]
        [InlineData(".probe", null, null)]
        [InlineData(".probe", "", null)]
        [InlineData(".probe", "Payroll: applied", null)]
        [InlineData(".probe", "app 1", null)]
        [InlineData(".probe", "db-1/.probe", null)]
        // The computer name of the path wins.
        [InlineData("db-1/.probe", "app-1.example.com", "db-1")]
        public async Task AHostIsNamed_ByItsPath_ElseByWhatItsAgentSaysOfIt(string agent, string said, string expected)
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            var other = await AddProductAsync(logs, type);
            var (own, shared, foreign) = (AddKey(billing, LogKey), AddKey(infra, LogKey), AddKey(other, LogKey));

            // Names elsewhere: at the agent's module, below its report folder, and of an agent that does not ship this product.
            foreach (var (key, product) in new[] { (own, billing), (shared, infra), (foreign, other) })
            {
                await AddValueAsync(key, product, $"{agent}/Host", "elsewhere-1");
                await AddValueAsync(key, product, "Host", "elsewhere-2");
                await AddValueAsync(key, product, $"{agent}/Product logs/Sources/Host", "elsewhere-3");
                await AddValueAsync(key, product, $"other-agent/{HostName}", "elsewhere-4");
            }

            async Task ReportAsync(AccessKeyModel key, ProductModel product, string path, string text)
            {
                await AddValueAsync(key, product, $"{agent}/{path}", text);
                if (said is not null)
                    await AddValueAsync(key, product, $"{agent}/{HostName}", said);
            }

            // Through another product's agent, then through its own.
            await ReportAsync(shared, infra, OtherProducts, $"serves also: {billing.DisplayName}; {billing.DisplayName}: nothing to send");
            Assert.Equal([expected], Rows(hosts, billing).Select(r => r.Host));

            await ReportAsync(own, billing, Configuration, $"{Composed(hosts, billing).Version} applied");
            Assert.Equal(expected, Assert.Single(hosts.GetStates(billing.Id).Hosts).Name);
            Assert.Equal(expected is null ? [null, null] : [expected], Rows(hosts, billing).Select(r => r.Host));
        }

        [Fact]
        public async Task AHostNameLongerThanAHostName_IsNotTaken()
        {
            var (logs, hosts) = CreateServices();
            var billing = await AddProductAsync(logs, CreateType(logs));
            var key = AddKey(billing, LogKey);
            await AddValueAsync(key, billing, $".probe/{Configuration}", "00000000000000a1 applied");

            foreach (var length in new[] { 253, 254 })
            {
                var name = new string('a', length);
                await AddValueAsync(key, billing, $".probe/{HostName}", name);
                Assert.Equal([length == 253 ? name : null], Rows(hosts, billing).Select(r => r.Host));
            }
        }

        [Fact]
        public async Task ASharedHost_IsFoundAfterARename_AndGoesSilentWithItsAgent()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            ListRoot(logs, billing);
            var key = AddKey(infra, LogKey);
            var additional = Composed(hosts, billing, variant: HostConfigurationVariant.Additional).Version;

            await AddValueAsync(key, infra, $"shared-1/.probe/{OtherProducts}", $"serves also: Old name; Old name: applied {additional}");
            Assert.Equal([("shared-1", ProductLogHostState.Applied, "The host runs the current configuration.")], Rows(hosts, billing));

            ProductLogHost Row() => hosts.GetProductHosts(hosts.GetStates(billing.Id), ApiFolder).Single();
            var first = Row();
            Assert.False(first.Silent);

            // The text is posted on a change only; the agent's own configuration says that it still runs.
            await Task.Delay(20);
            await AddValueAsync(key, infra, $"shared-1/.probe/{Configuration}", "00000000000000b1 applied");
            Assert.True(Row().LastReport > first.LastReport);

            _time.Advance(TimeSpan.FromMinutes(9));
            Assert.False(Row().Silent);
            _time.Advance(TimeSpan.FromMinutes(2));
            Assert.True(Row().Silent);
        }

        [Fact]
        public async Task AModuleRow_IsSpokenForByTheSharedAgentOfItsHost()
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "event", Mask = "*.log" }] }], [], null, Admin).Success);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            var key = AddKey(infra, LogKey);
            Assert.True(logs.SetModuleFolders(billing.Id, ApiFolder, Admin).Success);
            var version = Composed(hosts, billing, variant: HostConfigurationVariant.Additional).Version;

            ModuleFolderState State()
            {
                var states = hosts.GetStates(billing.Id);

                return ModuleLogStates.Of(logs.GetProduct(billing.Id).Value.Model, logs.GetProductType(type).Value, states, hosts.GetProductHosts(states, ApiFolder)).Single();
            }

            Task Says(string state) => AddValueAsync(key, infra, $"shared-1/.probe/{OtherProducts}", $"serves also: {billing.DisplayName}; {billing.DisplayName}: {state}");

            Assert.Equal(ModuleLogState.Waiting, State().State);

            await Says($"{version} handed over to the helper");
            Assert.Equal(ModuleLogState.Waiting, State().State);

            await Says($"applied {version}");
            Assert.Equal((ModuleLogState.Read, "shared-1", "ok"), State() is var read ? (read.State, read.Kinds[0].Hosts.Single().Host, read.Kinds[0].Hosts[0].State) : default);

            await Says($"{version} not fully applied: rolled back: p0000000a-src-secret failed");
            Assert.Equal((ModuleLogState.Problem, "shared-1: event: Vector did not run with the configuration. The host keeps what worked before."), (State().State, State().Detail));

            await Says($"{version} not fully applied: p0000000a-source-x.json 00000000000000aa refused: source 'p0000000a-src-x': '/var/log/billing/api' is not under readRoots of /etc/p.json");
            Assert.Equal(ModuleLogState.NotAllowed, State().State);
            Assert.StartsWith("shared-1: event: The folder /var/log/billing/api is not allowed on this host. To allow the folder, run this", State().Detail);
            Assert.EndsWith(ModuleLogStates.AllowFolderCommand(HostPlatform.Linux, "/var/log/billing/api"), State().Detail);

            // A refusal of another row's folder is not this row's problem.
            var rows = hosts.GetProductHosts(hosts.GetStates(billing.Id), ApiFolder).Select(h => h with { RefusedFolders = ["/var/log/billing/worker"] }).ToList();
            var other = ModuleLogStates.Of(logs.GetProduct(billing.Id).Value.Model, logs.GetProductType(type).Value, hosts.GetStates(billing.Id), rows).Single();
            Assert.Equal((ModuleLogState.Waiting, "shared-1: event: another folder of this product is not allowed there; this one is not confirmed yet."), (other.State, other.Detail));
        }

        // A module reported from one host (#2118 part 4) is spoken for by the Linux agent that says it runs there: by its full
        // name or that name's first label, what a .NET collector on that host reports.
        [Theory]
        [InlineData("app-1.example.com", "app-1.example.com", true)]
        [InlineData("APP-1", "app-1.example.com", true)]
        [InlineData("app-1", "app-1", true)]
        [InlineData("app-1.example", "app-1.example.com", false)]
        [InlineData("app-2", "app-1.example.com", false)]
        [InlineData("app-1", null, false)]
        public async Task AReportedRow_AgreesWithTheSharedLinuxAgentThatSaysItsHost(string reportedFrom, string said, bool isRead)
        {
            var (logs, hosts) = CreateServices();
            var type = CreateType(logs);
            Assert.True(logs.SetTypeModules(type, [new LogTypeModule { Name = "Api", Kinds = [new LogTypeKind { Name = "event", Mask = "*.log" }] }], [], null, Admin).Success);
            var billing = await AddProductAsync(logs, type);
            var infra = await AddProductAsync(logs, type);
            var key = AddKey(infra, LogKey);
            Assert.Null(logs.ReportModuleFolder(billing.Id, reportedFrom, "Api", "/var/log/billing/api", InitiatorInfo.AsCollector("api-key", false)));

            await AddValueAsync(key, infra, $".probe/{OtherProducts}",
                $"serves also: {billing.DisplayName}; {billing.DisplayName}: applied {Composed(hosts, billing, variant: HostConfigurationVariant.Additional).Version}");
            if (said is not null)
                await AddValueAsync(key, infra, $".probe/{HostName}", said);

            var model = logs.GetProduct(billing.Id).Value.Model;
            var states = hosts.GetStates(billing.Id);
            var row = ModuleLogStates.Of(model, logs.GetProductType(type).Value, states, hosts.GetProductHosts(states, model.ModuleFolders)).Single();

            Assert.Equal(isRead ? ModuleLogState.Read : ModuleLogState.Waiting, row.State);
            Assert.Equal(isRead ? [said] : [], row.Kinds.Single().Hosts.Select(h => h.Host));
        }


        private (ProductLogsService Logs, HostLogConfigurationService Hosts) CreateServices(LogStoreOptions store = null, ILogStoreSecrets secrets = null,
            byte[] versionKey = null)
        {
            store ??= _store;

            var settings = store.IsOn ? (ILogStoreSettings)new ConfiguredLogStore(store, new Mock<ILogStoreClient>().Object) : new UnconfiguredLogStore();
            var logs = new ProductLogsService(_database, _valuesCache, _journal.Object, settings);
            var hosts = new HostLogConfigurationService(logs, _valuesCache, store, secrets ?? _secrets, _time, versionKey ?? HostConfigurationComposerTests.VersionKey);

            _disposables.Add(logs);
            _disposables.Add(hosts);

            return (logs, hosts);
        }

        private List<string> Directives(HostLogConfigurationService hosts, ProductModel product, AccessKeyModel key, string platformHeader = null) =>
            new AgentDirectives(hosts).For(AgentVersion, product, key, platformHeader);

        // The agent's endpoint, asked with the key in its Key header.
        private HSMServer.Controllers.AgentController AgentController(AccessKeyModel key, string agentVersion = null)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Headers["Key"] = key.Id.ToString();

            if (agentVersion is not null)
                context.Request.Headers["X-Agent-Version"] = agentVersion;

            return new HSMServer.Controllers.AgentController(new Mock<HSMServer.Authentication.IUserManager>().Object, _valuesCache,
                new Mock<HSMServer.ServerConfiguration.IServerConfig>().Object, new Mock<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>().Object)
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = context },
            };
        }

        private static HostConfiguration Composed(HostLogConfigurationService hosts, ProductModel product, HostPlatform platform = HostPlatform.Linux,
            HostConfigurationVariant variant = HostConfigurationVariant.Own)
        {
            var composition = hosts.Get(product.Id, platform, variant);

            Assert.True(composition.Outcome == HostCompositionOutcome.Composed, composition.Reason);

            return composition.Configuration;
        }

        private static HostConfigurationFile PipelineOf(HostConfiguration configuration) =>
            configuration.Files.Single(f => f.Name == HostConfigurationComposer.PipelineFile);

        private static LogTypeRules RulesOf(LogProductType type) => new()
        {
            MaskingRules = type.MaskingRules,
            ParsingRules = type.ParsingRules,
            ClassRoutes = type.ClassRoutes,
            DefaultClass = type.DefaultClass,
        };

        private static string CreateType(ProductLogsService logs)
        {
            var name = Unique("type").ToLowerInvariant();

            var created = logs.CreateType(name, null, Admin);
            Assert.True(created.Success, created.Message);

            var rules = logs.SetTypeRules(name, RulesOf(HostConfigurationComposerTests.GatewayType()), null, Admin);
            Assert.True(rules.Success, rules.Message + string.Join("; ", rules.Errors?.Select(e => $"{e.Key}: {e.Value}") ?? []));

            return name;
        }

        // Logs in use: the type set on the product (none: a log name of its own).
        private async Task<ProductModel> AddProductAsync(ProductLogsService logs, string type, Guid? folder = null)
        {
            var product = await _valuesCache.AddProductAsync(Unique("product"), Guid.Empty);

            if (folder is not null)
            {
                var moved = await _valuesCache.UpdateProductAsync(new ProductUpdate { Id = product.Id, FolderId = folder, Initiator = Admin }, default);
                Assert.True(moved.IsOk, moved.Error);
            }

            var result = type is null ? logs.AddLogName(product.Id, Unique("logs"), null, Admin) : logs.SetProductType(product.Id, type, Admin);
            Assert.True(result.Success, result.Message);

            return _valuesCache.GetProduct(product.Id);
        }

        // The conventional root as an administrator lists it: an additional answer reads it only then (#2118).
        internal static LogSource ListedRoot => new() { Id = LogSource.ConventionRootId, Kind = LogSourceKind.Folder, Origin = LogSourceOrigin.Convention };

        private static void ListRoot(ProductLogsService logs, ProductModel product) =>
            Assert.True(logs.SetProductSources(product.Id, [ListedRoot], null, Admin).Success);

        private AccessKeyModel AddKey(ProductModel product, KeyPermissions permissions, KeyState state = KeyState.Active, DateTime? expiration = null)
        {
            var key = new AccessKeyModel(Guid.NewGuid(), product.Id) { ExpirationTime = expiration ?? DateTime.MaxValue }
                .Update(new AccessKeyUpdate(Guid.Empty, state) { Permissions = permissions, DisplayName = Unique("key") });

            Assert.NotNull(_valuesCache.AddAccessKey(key));

            return key;
        }

        private async Task AddValueAsync(AccessKeyModel key, ProductModel product, string path, string value, string comment = null, DateTime? time = null)
        {
            var result = await _valuesCache.AddSensorValueAsync(key.Id, product.Id,
                new StringSensorValue { Path = path, Value = value, Comment = comment, Time = time ?? DateTime.UtcNow });

            Assert.True(result.IsOk, result.Error);
        }

        private static string Unique(string prefix) => $"{prefix}_{Guid.NewGuid():N}";


        // The test logins, with a hook run on every read (while composing).
        private sealed class CallbackSecrets(ILogStoreSecrets inner) : ILogStoreSecrets
        {
            public Action OnRead { get; set; }

            public int Reads { get; private set; }

            public bool TryRead(string name, out string value)
            {
                Reads++;
                OnRead?.Invoke();
                return inner.TryRead(name, out value);
            }
        }
    }
}
